using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Aurelia;

namespace Xilonen
{
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStoreRaw
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, IntPtr pv);
        [PreserveSig] int SetValue(ref PropertyKey key, IntPtr pv);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeSize { public int cx, cy; }

    /// Tag / duration reading. Windows property handlers cover MP3, M4A, WMA, WAV, FLAC; Ogg Vorbis/Opus
    /// (no handler on LTSC/N editions) and FLAC fall back to a small Vorbis-comment parser.
    static class Tags
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr pbc, int flags, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStoreRaw store);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);
        [DllImport("ole32.dll")] static extern int PropVariantClear(IntPtr pv);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

        static Guid IID_IPropertyStore = new Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
        static Guid IID_IShellItemImageFactory = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
        static readonly Guid FMTID_Summary = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9");
        static readonly Guid FMTID_Music = new Guid("56A3372E-CE9C-11D2-9F0E-006097C686F6");
        static readonly Guid FMTID_Media = new Guid("64440490-4C8B-11D1-8B70-080036B11A03");
        static readonly Guid FMTID_Video = new Guid("64440491-4C8B-11D1-8B70-080036B11A03");

        static PropertyKey PK_Title = new PropertyKey(FMTID_Summary, 2);
        static PropertyKey PK_Artist = new PropertyKey(FMTID_Music, 2);
        static PropertyKey PK_Album = new PropertyKey(FMTID_Music, 4);
        static PropertyKey PK_AlbumArtist = new PropertyKey(FMTID_Music, 13);
        static PropertyKey PK_Duration = new PropertyKey(FMTID_Media, 3);
        static PropertyKey PK_FrameWidth = new PropertyKey(FMTID_Video, 3);

        public static void Read(Track t)
        {
            t.MetaLoaded = true;
            if (!t.IsLocal) return;
            string ext = Fs.Ext(t.Location).ToLowerInvariant(); // never throws (this runs on the background tag thread)
            try
            {
                if (ext == ".ogg" || ext == ".opus" || ext == ".oga" || ext == ".spx") { ReadOgg(t); return; }
                ReadShell(t);
                if (ext == ".flac" && (t.Duration <= 0 || string.IsNullOrEmpty(t.Title))) ReadFlac(t);
            }
            catch { }
        }

        static void ReadShell(Track t)
        {
            IPropertyStoreRaw ps;
            if (SHGetPropertyStoreFromParsingName(t.Location, IntPtr.Zero, 0x40 /* GPS_BESTEFFORT */, ref IID_IPropertyStore, out ps) != 0 || ps == null) return;
            IntPtr pv = Marshal.AllocHGlobal(32);
            try
            {
                string title = GetString(ps, ref PK_Title, pv);
                string artist = GetString(ps, ref PK_Artist, pv);
                if (string.IsNullOrEmpty(artist)) artist = GetString(ps, ref PK_AlbumArtist, pv);
                string album = GetString(ps, ref PK_Album, pv);
                if (!string.IsNullOrEmpty(title)) t.Title = title.Trim();
                if (!string.IsNullOrEmpty(artist)) t.Artist = artist.Trim();
                if (!string.IsNullOrEmpty(album)) t.Album = album.Trim();
                long dur = GetUInt64(ps, ref PK_Duration, pv);
                if (dur > 0) t.Duration = dur / 1e7;
                if (GetUInt64(ps, ref PK_FrameWidth, pv) > 0) t.IsVideo = true;
            }
            finally
            {
                Marshal.FreeHGlobal(pv);
                Marshal.ReleaseComObject(ps);
            }
        }

        static void Zero(IntPtr pv) { for (int i = 0; i < 32; i += 8) Marshal.WriteInt64(pv, i, 0); }

        static string GetString(IPropertyStoreRaw ps, ref PropertyKey key, IntPtr pv)
        {
            Zero(pv);
            if (ps.GetValue(ref key, pv) != 0) return null;
            try
            {
                int vt = (ushort)Marshal.ReadInt16(pv);
                if (vt == 31) // VT_LPWSTR
                {
                    IntPtr s = Marshal.ReadIntPtr(pv, 8);
                    return s != IntPtr.Zero ? Marshal.PtrToStringUni(s) : null;
                }
                if (vt == (0x1000 | 31)) // VT_VECTOR | VT_LPWSTR
                {
                    int n = Marshal.ReadInt32(pv, 8);
                    IntPtr arr = Marshal.ReadIntPtr(pv, 8 + IntPtr.Size);
                    var parts = new List<string>();
                    for (int i = 0; i < n && arr != IntPtr.Zero; i++)
                    {
                        IntPtr s = Marshal.ReadIntPtr(arr, i * IntPtr.Size);
                        if (s != IntPtr.Zero) parts.Add(Marshal.PtrToStringUni(s));
                    }
                    return string.Join("; ", parts);
                }
                return null;
            }
            finally { PropVariantClear(pv); }
        }

        static long GetUInt64(IPropertyStoreRaw ps, ref PropertyKey key, IntPtr pv)
        {
            Zero(pv);
            if (ps.GetValue(ref key, pv) != 0) return 0;
            try
            {
                int vt = (ushort)Marshal.ReadInt16(pv);
                if (vt == 21 || vt == 20) return Marshal.ReadInt64(pv, 8);   // VT_UI8 / VT_I8
                if (vt == 19 || vt == 3) return (uint)Marshal.ReadInt32(pv, 8); // VT_UI4 / VT_I4
                return 0;
            }
            finally { PropVariantClear(pv); }
        }

        // ---------------------------------------------------------------- Vorbis comments

        static void ApplyComments(Track t, byte[] d, int pos, int end)
        {
            try
            {
                int vlen = BitConverter.ToInt32(d, pos); pos += 4 + vlen;
                int count = BitConverter.ToInt32(d, pos); pos += 4;
                string album = null, albumArtist = null;
                for (int i = 0; i < count && pos + 4 <= end; i++)
                {
                    int len = BitConverter.ToInt32(d, pos); pos += 4;
                    if (len < 0 || pos + len > end) break;
                    if (len < 4096)
                    {
                        string c = Encoding.UTF8.GetString(d, pos, len);
                        int eq = c.IndexOf('=');
                        if (eq > 0)
                        {
                            string k = c.Substring(0, eq).ToUpperInvariant(), v = c.Substring(eq + 1).Trim();
                            if (k == "TITLE" && v.Length > 0) t.Title = v;
                            else if (k == "ARTIST" && v.Length > 0) t.Artist = string.IsNullOrEmpty(t.Artist) || t.Artist == v ? v : t.Artist + "; " + v;
                            else if (k == "ALBUM") album = v;
                            else if (k == "ALBUMARTIST") albumArtist = v;
                        }
                    }
                    pos += len;
                }
                if (!string.IsNullOrEmpty(album)) t.Album = album;
                if (string.IsNullOrEmpty(t.Artist) && !string.IsNullOrEmpty(albumArtist)) t.Artist = albumArtist;
            }
            catch { }
        }

        static void ReadFlac(Track t)
        {
            using (var fs = new FileStream(t.Location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096))
            {
                var h = new byte[10];
                if (fs.Read(h, 0, 4) != 4) return;
                if (h[0] == 'I' && h[1] == 'D' && h[2] == '3')
                {
                    fs.Read(h, 4, 6);
                    int sz = (h[6] << 21) | (h[7] << 14) | (h[8] << 7) | h[9];
                    fs.Position = 10 + sz;
                    if (fs.Read(h, 0, 4) != 4) return;
                }
                if (h[0] != 'f' || h[1] != 'L' || h[2] != 'a' || h[3] != 'C') return;
                while (true)
                {
                    if (fs.Read(h, 0, 4) != 4) return;
                    bool last = (h[0] & 0x80) != 0;
                    int type = h[0] & 0x7F, len = (h[1] << 16) | (h[2] << 8) | h[3];
                    if (type == 0 && len >= 18)
                    {
                        var b = new byte[len]; fs.Read(b, 0, len);
                        int sr = (b[10] << 12) | (b[11] << 4) | (b[12] >> 4);
                        long total = ((long)(b[13] & 0x0F) << 32) | ((long)b[14] << 24) | ((long)b[15] << 16) | ((long)b[16] << 8) | b[17];
                        if (sr > 0 && total > 0) t.Duration = total / (double)sr;
                    }
                    else if (type == 4 && len < (1 << 22))
                    {
                        var b = new byte[len]; fs.Read(b, 0, len);
                        ApplyComments(t, b, 0, len);
                    }
                    else fs.Seek(len, SeekOrigin.Current);
                    if (last) return;
                }
            }
        }

        static void ReadOgg(Track t)
        {
            using (var fs = new FileStream(t.Location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
            {
                // reassemble the first two packets (identification + comments) of the first logical stream
                var packets = new List<byte[]>();
                var cur = new MemoryStream();
                var hdr = new byte[27];
                var lace = new byte[255];
                int serial = 0;
                bool first = true;
                while (packets.Count < 2 && fs.Position < fs.Length && cur.Length < (1 << 20))
                {
                    if (fs.Read(hdr, 0, 27) != 27 || hdr[0] != 'O' || hdr[1] != 'g' || hdr[2] != 'g' || hdr[3] != 'S') break;
                    int ser = BitConverter.ToInt32(hdr, 14);
                    if (first) { serial = ser; first = false; }
                    int nseg = hdr[26];
                    fs.Read(lace, 0, nseg);
                    for (int i = 0; i < nseg; i++)
                    {
                        var seg = new byte[lace[i]];
                        fs.Read(seg, 0, seg.Length);
                        if (ser != serial) continue;
                        cur.Write(seg, 0, seg.Length);
                        if (lace[i] < 255) { packets.Add(cur.ToArray()); cur = new MemoryStream(); if (packets.Count >= 2) break; }
                    }
                }
                if (packets.Count == 0) return;
                var id = packets[0];
                double rate = 0, preskip = 0;
                bool opus = false;
                if (id.Length >= 16 && id[0] == 1 && Encoding.ASCII.GetString(id, 1, 6) == "vorbis") rate = BitConverter.ToUInt32(id, 12);
                else if (id.Length >= 19 && Encoding.ASCII.GetString(id, 0, 8) == "OpusHead") { opus = true; rate = 48000; preskip = BitConverter.ToUInt16(id, 10); }
                if (packets.Count > 1)
                {
                    var c = packets[1];
                    if (opus && c.Length > 8 && Encoding.ASCII.GetString(c, 0, 8) == "OpusTags") ApplyComments(t, c, 8, c.Length);
                    else if (!opus && c.Length > 7 && c[0] == 3) ApplyComments(t, c, 7, c.Length);
                }
                // duration = last granule position of this stream
                if (rate > 0)
                {
                    long tail = Math.Min(fs.Length, 65536 * 2);
                    fs.Position = fs.Length - tail;
                    var buf = new byte[tail];
                    int got = fs.Read(buf, 0, (int)tail);
                    for (int i = got - 27; i >= 0; i--)
                    {
                        if (buf[i] == 'O' && buf[i + 1] == 'g' && buf[i + 2] == 'g' && buf[i + 3] == 'S' && BitConverter.ToInt32(buf, i + 14) == serial)
                        {
                            long gran = BitConverter.ToInt64(buf, i + 6);
                            if (gran > 0) t.Duration = Math.Max(0, (gran - preskip) / rate);
                            break;
                        }
                    }
                }
            }
        }

        // ---------------------------------------------------------------- cover art

        static readonly string[] CoverNames = { "cover", "folder", "front", "albumart", "album", "albumartsmall", "artwork" };

        /// Embedded art (via the shell thumbnail cache) or a cover image in the same folder. Call on an STA thread.
        public static Bitmap LocalCover(string path, int size)
        {
            try
            {
                IShellItemImageFactory f;
                if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref IID_IShellItemImageFactory, out f) == 0 && f != null)
                {
                    try
                    {
                        IntPtr hbm;
                        if (f.GetImage(new NativeSize { cx = size, cy = size }, 0x8 /* THUMBNAILONLY */ | 0x1 /* BIGGERSIZEOK */, out hbm) == 0 && hbm != IntPtr.Zero)
                        {
                            try
                            {
                                using (var b = Image.FromHbitmap(hbm)) return new Bitmap(b);
                            }
                            finally { DeleteObject(hbm); }
                        }
                    }
                    finally { Marshal.ReleaseComObject(f); }
                }
            }
            catch { }
            try
            {
                string dir = Path.GetDirectoryName(path);
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext != ".jpg" && ext != ".jpeg" && ext != ".png" && ext != ".bmp") continue;
                    string stem = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                    foreach (var n in CoverNames)
                        if (stem == n || stem.StartsWith(n + "_") || stem.StartsWith("albumart_"))
                            return LoadImageFile(file);
                }
            }
            catch { }
            return null;
        }

        public static Bitmap LoadImageFile(string file)
        {
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var img = Image.FromStream(fs)) return new Bitmap(img);
        }

        public static Bitmap FromBytes(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var img = Image.FromStream(ms)) return new Bitmap(img);
        }
    }

    /// Reads tags for local tracks on a low-priority background thread.
    sealed class MetaLoader
    {
        readonly ConcurrentQueue<Track> queue = new ConcurrentQueue<Track>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile int loaded;
        public int LoadedCount { get { return loaded; } }   // UI polls this to repaint when it changes

        public MetaLoader()
        {
            var th = new Thread(Run) { IsBackground = true, Name = "Xilonen tags", Priority = ThreadPriority.BelowNormal };
            th.SetApartmentState(ApartmentState.MTA);
            th.Start();
        }

        public void Enqueue(IEnumerable<Track> tracks)
        {
            bool any = false;
            foreach (var t in tracks) if (t.IsLocal && !t.MetaLoaded) { queue.Enqueue(t); any = true; }
            if (any) wake.Set();
        }

        void Run()
        {
            while (true)
            {
                wake.WaitOne();
                Track t;
                while (queue.TryDequeue(out t))
                {
                    if (t.MetaLoaded) continue;
                    Tags.Read(t);
                    loaded++;
                }
            }
        }
    }
}
