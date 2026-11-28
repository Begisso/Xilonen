using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Xilonen
{
    /// Paints BGRA frames with a plain GDI blit (no scaling when the frame matches the control).
    sealed class VideoSurface : Control
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("gdi32.dll")] static extern int SetDIBitsToDevice(IntPtr hdc, int x, int y, int w, int h, int sx, int sy, int startScan, int lines, byte[] bits, ref BITMAPINFOHEADER bmi, int usage);
        [DllImport("gdi32.dll")] static extern int StretchDIBits(IntPtr hdc, int x, int y, int w, int h, int sx, int sy, int sw, int sh, byte[] bits, ref BITMAPINFOHEADER bmi, int usage, int rop);
        [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr prev);

        readonly object frameLock = new object();
        byte[] ready, spare;
        int fw, fh;
        int invalidatePending;
        public string Placeholder = "";
        public Image Logo;
        public event Action FullscreenToggle;

        public VideoSurface()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            BackColor = Color.Black;
        }

        public bool HasFrame { get { lock (frameLock) return ready != null; } }

        /// Gets a buffer for the decoder to fill (reuses the previous frame's memory).
        public byte[] Rent(int size)
        {
            lock (frameLock)
            {
                var b = spare;
                spare = null;
                return b != null && b.Length == size ? b : new byte[size];
            }
        }

        public void Present(byte[] frame, int w, int h)
        {
            lock (frameLock)
            {
                spare = ready != null && ready.Length == frame.Length ? ready : null;
                ready = frame; fw = w; fh = h;
            }
            if (Interlocked.Exchange(ref invalidatePending, 1) == 0 && IsHandleCreated)
            {
                try { BeginInvoke((MethodInvoker)delegate { invalidatePending = 0; Invalidate(); }); }
                catch { invalidatePending = 0; }
            }
        }

        public void Clear()
        {
            lock (frameLock) { ready = null; spare = null; }
            if (IsHandleCreated) Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            lock (frameLock)
            {
                if (ready != null && fw > 0 && fh > 0)
                {
                    var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = fw, biHeight = -fh, biPlanes = 1, biBitCount = 32 };
                    int cw = ClientSize.Width, ch = ClientSize.Height;
                    // letterbox the frame into the control (frames are already padded to the aspect at decode time)
                    double s = Math.Min(cw / (double)fw, ch / (double)fh);
                    int w = (int)(fw * s), h = (int)(fh * s), x = (cw - w) / 2, y = (ch - h) / 2;
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        if (w == fw && h == fh) SetDIBitsToDevice(hdc, x, y, fw, fh, 0, 0, 0, fh, ready, ref bmi, 0);
                        else
                        {
                            SetStretchBltMode(hdc, 4 /* HALFTONE: smooth scaling until the decoder catches up with the new size */);
                            SetBrushOrgEx(hdc, 0, 0, IntPtr.Zero);
                            StretchDIBits(hdc, x, y, w, h, 0, 0, fw, fh, ready, ref bmi, 0, 0x00CC0020);
                        }
                    }
                    finally { g.ReleaseHdc(hdc); }
                    using (var b = new SolidBrush(Color.Black))
                    {
                        if (y > 0) { g.FillRectangle(b, 0, 0, cw, y); g.FillRectangle(b, 0, y + h, cw, ch - y - h); }
                        if (x > 0) { g.FillRectangle(b, 0, 0, x, ch); g.FillRectangle(b, x + w, 0, cw - x - w, ch); }
                    }
                    return;
                }
            }
            g.Clear(Color.FromArgb(12, 12, 14));
            if (Logo != null)
            {
                int s = Math.Min(Math.Min(ClientSize.Width, ClientSize.Height) / 3, Aurelia.Theme.S(96));
                if (s > 8)
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(Logo, (ClientSize.Width - s) / 2, (ClientSize.Height - s) / 2 - Aurelia.Theme.S(10), s, s);
                }
            }
            if (!string.IsNullOrEmpty(Placeholder))
                TextRenderer.DrawText(g, Placeholder, Aurelia.Theme.UISmall, new Rectangle(0, ClientSize.Height / 2 + Aurelia.Theme.S(48), ClientSize.Width, Aurelia.Theme.S(20)),
                                      Aurelia.Theme.TextFaint, TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

        protected override void OnDoubleClick(EventArgs e) { base.OnDoubleClick(e); FullscreenToggle?.Invoke(); }
    }

    /// Decodes the picture with ffmpeg into raw BGRA frames sized for the surface and shows each frame when the
    /// audio clock reaches it. Audio stays the master clock; big clock jumps (A-B loop, seek) restart the decoder.
    sealed class VideoDecoder : IDisposable
    {
        readonly string exe, input;
        readonly Dictionary<string, string> headers;
        readonly bool isUrl;
        readonly VideoSurface surface;
        readonly Func<double> clock;
        readonly double srcFps, fpsCap;
        readonly Size area;
        int w, h;
        double fps;
        double start;
        volatile bool stop;
        Process proc;
        readonly object procLock = new object();
        readonly Thread thread;
        public volatile string Error;
        public string Describe { get { return w + "x" + h + " @ " + fps.ToString("0.##", CultureInfo.InvariantCulture) + " fps"; } }

        /// sourceFps: the stream's frame rate if known (0 = probe it); fpsLimit: 0 = up to 60; area: surface size in pixels.
        public VideoDecoder(string ffmpeg, string url, Dictionary<string, string> hdrs, bool url_, VideoSurface target, Func<double> audioClock,
                            double startAt, double sourceFps, int fpsLimit, Size areaSize)
        {
            exe = ffmpeg; input = url; headers = hdrs; isUrl = url_; surface = target; clock = audioClock;
            srcFps = sourceFps;
            fpsCap = fpsLimit > 0 ? fpsLimit : 60;
            area = areaSize;
            start = Math.Max(0, startAt);
            thread = new Thread(Run) { IsBackground = true, Name = "Xilonen video", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        /// Native frame rate (no duplicated frames), decode size = the surface size (sharp in full screen),
        /// bounded so the raw BGRA pipe stays reasonable: up to 1440p at <= 30 fps, up to 1080p above that.
        void Plan()
        {
            double src = srcFps > 1 ? srcFps : (isUrl ? 0 : ProbeFps());
            fps = src > 1 ? Math.Min(src, fpsCap) : Math.Min(fpsCap, 30);
            double maxW = fps > 31 ? 1920 : 2560, maxH = fps > 31 ? 1080 : 1440;
            double s = Math.Min(1, Math.Min(maxW / Math.Max(1, area.Width), maxH / Math.Max(1, area.Height)));
            w = Math.Max(64, (int)(area.Width * s) & ~1);
            h = Math.Max(36, (int)(area.Height * s) & ~1);
        }

        double ProbeFps()
        {
            try
            {
                string probe = Path.Combine(Path.GetDirectoryName(exe), "ffprobe.exe");
                if (!File.Exists(probe)) return 0;
                var r = Proc.Run(probe, new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=avg_frame_rate,r_frame_rate", "-of", "default=nw=1:nk=1", input },
                                 6000, CancellationToken.None);
                foreach (var line in r.Out.Split('\n'))
                {
                    var parts = line.Trim().Split('/');
                    double a, b = 1;
                    if (parts.Length >= 1 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out a) &&
                        (parts.Length < 2 || double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out b)) && b > 0 && a / b > 1 && a / b < 300)
                        return a / b;
                }
            }
            catch { }
            return 0;
        }

        void Launch(double at)
        {
            lock (procLock)
            {
                Kill();
                if (stop) return;
                var a = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "error" };
                if (isUrl)
                {
                    a.AddRange(new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5", "-rw_timeout", "20000000" });
                    string ua = null;
                    var sb = new StringBuilder();
                    if (headers != null)
                        foreach (var kv in headers)
                        {
                            if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) ua = kv.Value;
                            else sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                        }
                    a.Add("-user_agent"); a.Add(ua ?? Net.BrowserUA);
                    if (sb.Length > 0) { a.Add("-headers"); a.Add(sb.ToString()); }
                    string proxy = (Net.Proxy ?? "").Trim();
                    if (proxy.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { a.Add("-http_proxy"); a.Add(proxy); }
                }
                a.AddRange(new[] { "-hwaccel", "auto" });
                if (at > 0) { a.Add("-ss"); a.Add(at.ToString("0.###", CultureInfo.InvariantCulture)); }
                string W = w.ToString(CultureInfo.InvariantCulture), H = h.ToString(CultureInfo.InvariantCulture);
                a.AddRange(new[] {
                    "-i", input, "-an", "-sn", "-dn",
                    "-vf", "fps=" + fps.ToString("0.######", CultureInfo.InvariantCulture) +
                           ",scale=" + W + ":" + H + ":force_original_aspect_ratio=decrease:flags=lanczos+accurate_rnd+full_chroma_int" +
                           ",pad=" + W + ":" + H + ":(ow-iw)/2:(oh-ih)/2:black,format=bgra",
                    "-f", "rawvideo", "pipe:1"
                });
                var psi = Proc.Info(exe, a);
                psi.StandardOutputEncoding = null;
                var p = new Process { StartInfo = psi };
                p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) Error = e.Data; };
                p.Start();
                ChildProcesses.Adopt(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                p.BeginErrorReadLine();
                proc = p;
                start = at;
            }
        }

        void Kill()
        {
            var p = proc;
            proc = null;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }

        void Run()
        {
            Plan();
            int size = w * h * 4;
            double restartAt = start;
            while (!stop)
            {
                try { Launch(restartAt); }
                catch (Exception ex) { Error = ex.Message; return; }
                Stream s;
                lock (procLock) s = proc != null ? proc.StandardOutput.BaseStream : null;
                if (s == null) return;
                long frame = 0;
                restartAt = -1;
                byte[] buf = null;
                while (!stop)
                {
                    if (buf == null) buf = surface.Rent(size); // dropped frames keep their buffer
                    int got = 0;
                    while (got < size)
                    {
                        int n;
                        try { n = s.Read(buf, got, size - got); } catch { n = 0; }
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got < size || stop) break; // end of stream or killed
                    double pts = start + frame / (double)fps;
                    frame++;
                    // wait for the audio clock
                    bool show = true;
                    int idle = 0;
                    while (!stop)
                    {
                        double c = clock();
                        if (double.IsNaN(c)) { Thread.Sleep(30); if (++idle > 400) { show = false; break; } continue; }
                        if (c < pts - 0.6 || c > pts + 2.0) { restartAt = Math.Max(0, c); break; } // loop jump / seek
                        if (c >= pts - 0.006) { show = c - pts < 0.15; break; }                 // late frames are dropped
                        Thread.Sleep(Math.Max(1, Math.Min(25, (int)((pts - c) * 1000) - 2)));
                    }
                    if (restartAt >= 0) break;
                    if (show && !stop) { surface.Present(buf, w, h); buf = null; }
                }
                if (restartAt < 0)
                {
                    // natural end of the video stream: hold the last frame
                    lock (procLock) Kill();
                    return;
                }
            }
        }

        public void Dispose()
        {
            stop = true;
            lock (procLock) Kill();
        }
    }
}
