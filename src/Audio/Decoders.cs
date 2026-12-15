using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Xilonen
{
    /// Produces interleaved stereo float frames at the engine's sample rate.
    interface IAudioDecoder : IDisposable
    {
        double Duration { get; }     // seconds, 0 = unknown
        double Position { get; }     // source time of the next frame Read() returns
        bool CanSeek { get; }
        string Info { get; }         // "FLAC 44.1 kHz" etc.
        /// Blocks until frames are available. Returns frames read; 0 = end of stream; -1 = interrupted (call again).
        int Read(float[] dst, int frames);
        void Seek(double seconds);
        /// Unblocks a pending Read (network stalls) so the engine can process a command. Thread-safe.
        void Interrupt();
    }

    static class Decoders
    {
        /// Opens a local file or URL. Media Foundation first (in-process, cheapest), ffmpeg as fallback / for formats MF lacks.
        public static IAudioDecoder Open(string location, int rate, Dictionary<string, string> headers, double durationHint, bool isUrl, CancellationToken ct = default(CancellationToken))
        {
            string ffmpeg = Tools.Current?.Ffmpeg;
            string ext = "";
            try { ext = isUrl ? Fs.Ext(new Uri(location).AbsolutePath) : Fs.Ext(location); } catch { }
            bool hls = ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) || location.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0 || location.Contains("/manifest/hls");

            // URLs: ffmpeg handles every container/protocol (HLS, DASH, Opus/WebM, reconnects); MF is the fallback.
            bool ffFirst = ffmpeg != null && (isUrl || Media.PreferFfmpeg(ext));
            Exception first = null;
            if (ffFirst)
            {
                try { return new FfmpegDecoder(ffmpeg, location, headers, rate, durationHint, isUrl, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { first = ex; }
            }
            ct.ThrowIfCancellationRequested();
            if (!hls)
            {
                try { return new MfDecoder(location, rate, durationHint); }
                catch (Exception ex) { if (first == null) first = ex; }
            }
            ct.ThrowIfCancellationRequested();
            if (!ffFirst && ffmpeg != null)
            {
                try { return new FfmpegDecoder(ffmpeg, location, headers, rate, durationHint, isUrl, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { first = ex; }
            }
            if (ffmpeg == null && (Media.PreferFfmpeg(ext) || hls || first != null))
                throw new NotSupportedException("Can't decode this " + (ext.Length > 0 ? ext.TrimStart('.').ToUpperInvariant() + " " : "") +
                                                "stream with Windows codecs - install ffmpeg (Menu › Tools)." + (first != null ? " [" + first.Message + "]" : ""));
            throw first ?? new IOException("Can't open " + location);
        }
    }

    /// Streaming cubic (Hermite) resampler for interleaved stereo; used only when Media Foundation can't resample for us.
    sealed class Resampler
    {
        readonly double step;               // input frames per output frame
        float[] buf = new float[8192];      // interleaved stereo input backlog
        int frames;                          // frames in buf
        double pos = 1;                      // read position in buf (frames); needs pos-1 .. pos+2

        public Resampler(int inRate, int outRate) { step = inRate / (double)outRate; }

        public void Reset() { frames = 0; pos = 1; }

        public void Push(float[] src, int srcOffsetFrames, int n)
        {
            if ((frames + n) * 2 > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, (frames + n) * 2 + 1024));
            Array.Copy(src, srcOffsetFrames * 2, buf, frames * 2, n * 2);
            frames += n;
        }

        /// Produces up to maxOut frames into dst at dstOffset (frames). Returns frames produced.
        public int Pull(float[] dst, int dstOffset, int maxOut)
        {
            int made = 0;
            while (made < maxOut)
            {
                int i = (int)pos;
                if (i + 2 >= frames) break;
                float t = (float)(pos - i);
                int a = (i - 1) * 2, b = i * 2, c = (i + 1) * 2, d = (i + 2) * 2;
                int o = (dstOffset + made) * 2;
                dst[o] = H(buf[a], buf[b], buf[c], buf[d], t);
                dst[o + 1] = H(buf[a + 1], buf[b + 1], buf[c + 1], buf[d + 1], t);
                made++;
                pos += step;
            }
            // drop consumed input, keep one frame of history before pos
            int drop = (int)pos - 1;
            if (drop > 0)
            {
                Array.Copy(buf, drop * 2, buf, 0, (frames - drop) * 2);
                frames -= drop;
                pos -= drop;
            }
            return made;
        }

        static float H(float y0, float y1, float y2, float y3, float t)
        {
            float c1 = 0.5f * (y2 - y0);
            float c2 = y0 - 2.5f * y1 + 2f * y2 - 0.5f * y3;
            float c3 = 0.5f * (y3 - y0) + 1.5f * (y1 - y2);
            return ((c3 * t + c2) * t + c1) * t + y1;
        }
    }

    /// In-process decoding through the Media Foundation Source Reader (MP3, AAC/M4A, WMA, FLAC, ALAC, WAV, MP4/MKV audio...).
    sealed class MfDecoder : IAudioDecoder
    {
        IMFSourceReader reader;
        readonly int outRate;
        int srcRate, srcCh;
        bool directCopy;                 // decoder already delivers stereo float at outRate
        Resampler resampler;
        float[] pend = new float[0];     // converted frames waiting to be read
        int pendPos, pendFrames;
        float[] tmp = new float[0];
        bool eof;
        volatile bool interrupted;
        double position, skipTo = -1;
        readonly double duration;
        readonly bool canSeek = true;
        string info = "";
        int typeChanges;

        public double Duration { get { return duration; } }
        public double Position { get { return position; } }
        public bool CanSeek { get { return canSeek; } }
        public string Info { get { return info; } }

        public MfDecoder(string url, int rate, double durationHint)
        {
            if (!MF.Startup()) throw new IOException("Media Foundation is not available");
            outRate = rate;
            IMFSourceReader r;
            int hr = MF.MFCreateSourceReaderFromURL(url, null, out r);
            if (hr < 0 || r == null) throw new IOException("Windows can't open this file (0x" + hr.ToString("X8") + ")");
            reader = r;
            try
            {
                reader.SetStreamSelection(MF.ALL_STREAMS, 0);
                if (reader.SetStreamSelection(MF.FIRST_AUDIO_STREAM, 1) < 0) throw new IOException("No audio stream");

                IMFMediaType native;
                string codec = "audio";
                if (reader.GetNativeMediaType(MF.FIRST_AUDIO_STREAM, 0, out native) >= 0 && native != null)
                {
                    Guid sub;
                    if (native.GetGUID(ref MF.MT_SUBTYPE, out sub) >= 0) codec = MF.CodecName(sub);
                    int nr, nc;
                    native.GetUINT32(ref MF.MT_AUDIO_SAMPLES_PER_SECOND, out nr);
                    native.GetUINT32(ref MF.MT_AUDIO_NUM_CHANNELS, out nc);
                    int br;
                    string brs = native.GetUINT32(ref MF.MT_AVG_BITRATE, out br) >= 0 && br > 0 ? " " + (br / 1000) + " kbps" : "";
                    info = codec + " " + (nr / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kHz" + (nc > 2 ? " " + nc + "ch" : "") + brs;
                    MF.Release(native);
                }

                // Ask for stereo float at the engine rate (the reader resamples since Windows 8); fall back to native float.
                if (!TrySetType(2, outRate) && !TrySetType(0, outRate) && !TrySetType(0, 0))
                    throw new IOException("No decoder for " + codec + " on this system");
                ReadCurrentType();

                duration = durationHint;
                IntPtr pv = Marshal.AllocHGlobal(32);
                try
                {
                    Zero(pv);
                    if (reader.GetPresentationAttribute(MF.MEDIASOURCE, ref MF.PD_DURATION, pv) >= 0)
                    {
                        long d = Marshal.ReadInt64(pv, 8);
                        if (d > 0) duration = d / 1e7;
                        MF.PropVariantClear(pv);
                    }
                    Zero(pv);
                    if (reader.GetPresentationAttribute(MF.MEDIASOURCE, ref MF.READER_MEDIASOURCE_CHARACTERISTICS, pv) >= 0)
                    {
                        int ch = Marshal.ReadInt32(pv, 8);
                        canSeek = (ch & 0x2) != 0; // MFMEDIASOURCE_CAN_SEEK
                        MF.PropVariantClear(pv);
                    }
                }
                finally { Marshal.FreeHGlobal(pv); }
            }
            catch
            {
                MF.Release(reader);
                reader = null;
                throw;
            }
        }

        static void Zero(IntPtr pv) { for (int i = 0; i < 32; i += 8) Marshal.WriteInt64(pv, i, 0); }

        bool TrySetType(int channels, int rate)
        {
            IMFMediaType t;
            if (MF.MFCreateMediaType(out t) < 0) return false;
            try
            {
                t.SetGUID(ref MF.MT_MAJOR_TYPE, ref MF.MediaType_Audio);
                t.SetGUID(ref MF.MT_SUBTYPE, ref MF.AudioFormat_Float);
                if (channels > 0) t.SetUINT32(ref MF.MT_AUDIO_NUM_CHANNELS, channels);
                if (rate > 0) t.SetUINT32(ref MF.MT_AUDIO_SAMPLES_PER_SECOND, rate);
                if (channels > 0 && rate > 0)
                {
                    t.SetUINT32(ref MF.MT_AUDIO_BITS_PER_SAMPLE, 32);
                    t.SetUINT32(ref MF.MT_AUDIO_BLOCK_ALIGNMENT, 4 * channels);
                    t.SetUINT32(ref MF.MT_AUDIO_AVG_BYTES_PER_SECOND, 4 * channels * rate);
                    t.SetUINT32(ref MF.MT_ALL_SAMPLES_INDEPENDENT, 1);
                }
                return reader.SetCurrentMediaType(MF.FIRST_AUDIO_STREAM, IntPtr.Zero, t) >= 0;
            }
            finally { MF.Release(t); }
        }

        void ReadCurrentType()
        {
            IMFMediaType cur;
            if (reader.GetCurrentMediaType(MF.FIRST_AUDIO_STREAM, out cur) < 0 || cur == null) throw new IOException("No output type");
            try
            {
                cur.GetUINT32(ref MF.MT_AUDIO_SAMPLES_PER_SECOND, out srcRate);
                cur.GetUINT32(ref MF.MT_AUDIO_NUM_CHANNELS, out srcCh);
            }
            finally { MF.Release(cur); }
            if (srcCh <= 0 || srcRate <= 0) throw new IOException("Bad audio format");
            directCopy = srcCh == 2 && srcRate == outRate;
            resampler = srcRate != outRate ? new Resampler(srcRate, outRate) : null;
        }

        public int Read(float[] dst, int frames)
        {
            int done = 0;
            int emptyReads = 0;
            while (done < frames)
            {
                if (interrupted) { interrupted = false; return -1; }
                if (pendFrames > 0)
                {
                    emptyReads = 0;
                    int n = Math.Min(pendFrames, frames - done);
                    Array.Copy(pend, pendPos * 2, dst, done * 2, n * 2);
                    pendPos += n; pendFrames -= n; done += n;
                    continue;
                }
                if (eof) break;
                bool skipping = skipTo >= 0;
                Fetch();
                if (pendFrames == 0 && !eof && !skipping && skipTo < 0)
                {
                    if (++emptyReads >= 200) break;
                }
                else emptyReads = 0;
            }
            position += done / (double)outRate;
            return done;
        }

        void Fetch()
        {
            int actual, flags; long ts;
            IMFSample sample;
            int hr = reader.ReadSample(MF.FIRST_AUDIO_STREAM, 0, out actual, out flags, out ts, out sample);
            if (hr < 0) { MF.Release(sample); throw new IOException("Decoding error 0x" + hr.ToString("X8")); }
            if ((flags & MF.READERF_ERROR) != 0) { MF.Release(sample); throw new IOException("Decoder stopped with an error"); }
            if ((flags & MF.READERF_ENDOFSTREAM) != 0) eof = true;
            if ((flags & MF.READERF_CURRENTMEDIATYPECHANGED) != 0 && ++typeChanges < 50) ReadCurrentType();
            if (sample == null) return;
            IMFMediaBuffer buf = null;
            try
            {
                if (sample.ConvertToContiguousBuffer(out buf) < 0 || buf == null) return;
                IntPtr p; int max, len;
                if (buf.Lock(out p, out max, out len) < 0) return;
                try
                {
                    int inFrames = len / (4 * srcCh);
                    int skip = 0;
                    if (skipTo >= 0)
                    {
                        // sample-accurate seek: drop what precedes the target inside this block
                        double t0 = ts / 1e7;
                        double t1 = t0 + inFrames / (double)srcRate;
                        if (t1 <= skipTo) return;
                        if (t0 < skipTo) skip = Math.Min(inFrames, (int)Math.Round((skipTo - t0) * srcRate));
                        skipTo = -1;
                    }
                    int n = inFrames - skip;
                    if (n <= 0) return;
                    Convert(p, skip, n);
                }
                finally { buf.Unlock(); }
            }
            finally
            {
                MF.Release(buf);
                MF.Release(sample);
            }
        }

        unsafe void Convert(IntPtr p, int skip, int n)
        {
            float* src = (float*)p + skip * srcCh;
            if (directCopy)
            {
                Ensure(ref pend, n * 2);
                Marshal.Copy((IntPtr)src, pend, 0, n * 2);
                pendPos = 0; pendFrames = n;
                return;
            }
            // to stereo
            Ensure(ref tmp, n * 2);
            if (srcCh == 1) for (int i = 0; i < n; i++) { float v = src[i]; tmp[2 * i] = v; tmp[2 * i + 1] = v; }
            else if (srcCh == 2) Marshal.Copy((IntPtr)src, tmp, 0, n * 2);
            else
            {
                // simple surround fold-down: FL/FR + centre + surrounds at -3 dB, LFE dropped
                for (int i = 0; i < n; i++)
                {
                    float* f = src + i * srcCh;
                    float l = f[0], r = f[1];
                    if (srcCh >= 3) { l += 0.707f * f[2]; r += 0.707f * f[2]; }
                    if (srcCh >= 6) { l += 0.707f * f[4]; r += 0.707f * f[5]; }
                    else if (srcCh >= 5) { l += 0.707f * f[3]; r += 0.707f * f[4]; }
                    tmp[2 * i] = l * 0.6f; tmp[2 * i + 1] = r * 0.6f;
                }
            }
            if (resampler == null)
            {
                Ensure(ref pend, n * 2);
                Array.Copy(tmp, pend, n * 2);
                pendPos = 0; pendFrames = n;
                return;
            }
            resampler.Push(tmp, 0, n);
            int maxOut = (int)(n * (double)outRate / srcRate) + 8;
            Ensure(ref pend, maxOut * 2);
            pendPos = 0;
            pendFrames = resampler.Pull(pend, 0, maxOut);
        }

        static void Ensure(ref float[] a, int n) { if (a.Length < n) a = new float[Math.Max(n, a.Length * 2)]; }

        public void Seek(double seconds)
        {
            if (!canSeek) return;
            seconds = Math.Max(0, seconds);
            IntPtr pv = Marshal.AllocHGlobal(32);
            try
            {
                Zero(pv);
                Marshal.WriteInt16(pv, 0, 20); // VT_I8
                Marshal.WriteInt64(pv, 8, (long)(seconds * 1e7));
                Guid fmt = Guid.Empty;
                int hr = reader.SetCurrentPosition(ref fmt, pv);
                if (hr < 0) throw new IOException("Seek failed 0x" + hr.ToString("X8"));
            }
            finally { Marshal.FreeHGlobal(pv); }
            pendFrames = 0; pendPos = 0;
            eof = false;
            resampler?.Reset();
            skipTo = seconds;
            position = seconds;
            interrupted = false;
        }

        public void Interrupt() { interrupted = true; }

        public void Dispose()
        {
            var r = reader;
            reader = null;
            MF.Release(r);
        }
    }

    /// Decodes anything ffmpeg can read (incl. HLS/DASH/WebM/Opus and every container) via a pipe of raw f32le stereo.
    sealed class FfmpegDecoder : IAudioDecoder
    {
        readonly string exe, input;
        readonly Dictionary<string, string> headers;
        readonly int rate;
        readonly bool isUrl;
        Process proc;
        Stream pipe;
        byte[] bytes = new byte[65536];
        int carry;                       // bytes of a partial frame kept from the previous read
        double start;
        long framesOut;
        double duration;
        volatile bool interrupted, disposed;
        volatile string lastError = "";
        string info = "";
        readonly object procLock = new object();

        static readonly Regex DurRx = new Regex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);
        static readonly Regex AudioRx = new Regex(@"Audio:\s*([^,\s]+)[^,]*,\s*(\d+)\s*Hz,\s*([^,]+)(?:,[^,]*)?(?:,\s*(\d+)\s*kb/s)?", RegexOptions.Compiled);

        public double Duration { get { return duration; } }
        public double Position { get { return start + framesOut / (double)rate; } }
        public bool CanSeek { get { return true; } }
        public string Info { get { return info; } }

        public FfmpegDecoder(string ffmpeg, string location, Dictionary<string, string> hdrs, int outRate, double durationHint, bool url, CancellationToken ct = default(CancellationToken))
        {
            exe = ffmpeg; input = location; headers = hdrs; rate = outRate; duration = durationHint; isUrl = url;
            Launch(0);
            // fail fast on unreadable input: wait for the first bytes (or exit)
            int waited = 0;
            while (waited < (isUrl ? 20000 : 6000))
            {
                if (ct.IsCancellationRequested) { Dispose(); ct.ThrowIfCancellationRequested(); }
                Process p = proc;
                if (p == null) break;
                if (p.HasExited)
                {
                    // the pipe may still hold data (very short files)
                    if (p.ExitCode != 0) throw new IOException("ffmpeg: " + (lastError.Length > 0 ? lastError : "can't decode (exit " + p.ExitCode + ")"));
                    break;
                }
                if (info.Length > 0 || duration > 0 && waited > 300) break;
                Thread.Sleep(15);
                waited += 15;
            }
        }

        void Launch(double at)
        {
            lock (procLock)
            {
                KillLocked();
                start = Math.Max(0, at);
                framesOut = 0;
                carry = 0;
                var a = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info" };
                if (isUrl)
                {
                    a.AddRange(new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "5", "-rw_timeout", "20000000" });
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
                if (start > 0) { a.Add("-ss"); a.Add(start.ToString("0.###", CultureInfo.InvariantCulture)); }
                a.AddRange(new[] { "-i", input, "-vn", "-sn", "-dn", "-ac", "2", "-ar", rate.ToString(CultureInfo.InvariantCulture), "-f", "f32le", "pipe:1" });
                var psi = Proc.Info(exe, a);
                psi.StandardOutputEncoding = null;
                var p = new Process { StartInfo = psi, EnableRaisingEvents = false };
                p.ErrorDataReceived += (s, e) => OnStderr(e.Data);
                p.Start();
                ChildProcesses.Adopt(p);
                try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
                p.BeginErrorReadLine();
                proc = p;
                pipe = p.StandardOutput.BaseStream;
                interrupted = false;
            }
        }

        void OnStderr(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (duration <= 0)
            {
                var m = DurRx.Match(line);
                if (m.Success)
                    duration = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            if (info.Length == 0 && line.Contains("Stream #") && line.Contains("Audio:"))
            {
                var m = AudioRx.Match(line);
                if (m.Success)
                {
                    string codec = m.Groups[1].Value.ToUpperInvariant();
                    double hz;
                    double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out hz);
                    info = codec + " " + (hz / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " kHz" + (m.Groups[4].Success ? " " + m.Groups[4].Value + " kbps" : "") + " (ffmpeg)";
                }
            }
            string low = line.ToLowerInvariant();
            if (low.Contains("error") || low.Contains("invalid") || low.Contains("forbidden") || low.Contains("not found") || low.Contains("denied") || low.Contains("failed"))
                lastError = line.Trim();
        }

        public int Read(float[] dst, int frames)
        {
            if (disposed) return 0;
            if (interrupted) { interrupted = false; return -1; }
            int need = frames * 8;
            if (bytes.Length < need) bytes = new byte[need];
            int got = carry;
            Stream s = pipe;
            while (got < need)
            {
                int n;
                try { n = s.Read(bytes, got, need - got); }
                catch (Exception) { n = 0; }
                if (n <= 0) break;
                got += n;
                if (got >= 8 && got % 8 == 0 && got >= need / 4) break; // deliver what we have; keeps latency low on slow streams
            }
            if (interrupted) { interrupted = false; carry = 0; return -1; }
            int whole = got / 8 * 8;
            int fr = whole / 8;
            if (fr > 0) Buffer.BlockCopy(bytes, 0, dst, 0, whole);
            carry = got - whole;
            if (carry > 0) Buffer.BlockCopy(bytes, whole, bytes, 0, carry);
            framesOut += fr;
            if (fr == 0)
            {
                var p = proc;
                try { p?.WaitForExit(2000); } catch { }
                bool failed = false;
                try { failed = p != null && p.HasExited && p.ExitCode != 0; } catch { }
                if (failed && framesOut == 0 && !disposed) throw new IOException("ffmpeg: " + (lastError.Length > 0 ? lastError : "decoding failed"));
            }
            return fr;
        }

        public void Seek(double seconds) { Launch(seconds); }

        public void Interrupt()
        {
            interrupted = true;
            lock (procLock) KillLocked();
        }

        void KillLocked()
        {
            var p = proc;
            proc = null;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
        }

        public void Dispose()
        {
            disposed = true;
            lock (procLock) KillLocked();
        }
    }
}
