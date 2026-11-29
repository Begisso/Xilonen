using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Xilonen
{
    enum SourceKind { Local = 0, YouTube, YouTubeMusic, SoundCloud, Bandcamp, Audius, Archive, Niconico, Bilibili, Web, Stream }

    /// A named A-B region of a track that can be looped.
    sealed class Section
    {
        public string Name = "";
        public double A, B;     // seconds

        public Section Clone() { return (Section)MemberwiseClone(); }
        public override string ToString() { return Name + "@" + Fmt.Time(A, true) + "-" + Fmt.Time(B, true); }

        /// "Intro@0:00.00-0:15.50; Drop@1:02.5-1:30"
        public static string Join(List<Section> list)
        {
            if (list == null || list.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var s in list)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append((s.Name ?? "").Replace(";", ",").Replace("@", " ")).Append('@').Append(Fmt.Time(s.A, true)).Append('-').Append(Fmt.Time(s.B, true));
            }
            return sb.ToString();
        }

        public static List<Section> Split(string text)
        {
            var list = new List<Section>();
            if (string.IsNullOrWhiteSpace(text)) return list;
            foreach (var part in text.Split(';'))
            {
                string p = part.Trim();
                if (p.Length == 0) continue;
                string name = "";
                int at = p.LastIndexOf('@');
                if (at >= 0) { name = p.Substring(0, at).Trim(); p = p.Substring(at + 1).Trim(); }
                // split on the dash between the two times (times never contain '-')
                int dash = p.IndexOf('-');
                if (dash <= 0) continue;
                double a = Fmt.ParseTime(p.Substring(0, dash)), b = Fmt.ParseTime(p.Substring(dash + 1));
                if (double.IsNaN(a) || double.IsNaN(b) || b <= a) continue;
                list.Add(new Section { Name = name.Length > 0 ? name : "Section " + (list.Count + 1), A = a, B = b });
            }
            return list;
        }
    }

    sealed class Track
    {
        public string Location = "";      // file path or URL (page URL for online sources)
        public SourceKind Source;
        public string Title = "", Artist = "", Album = "";
        public double Duration;           // seconds, 0 = unknown
        public bool IsVideo;              // has (or probably has) a picture track
        public string Thumb = "";         // artwork URL for online items
        public string Origin = "";        // the online link a downloaded file came from

        // runtime only
        public bool MetaLoaded;
        public string Error;
        public bool Sel;                  // selected in its list
        public bool Played;               // shuffle bag
        public double DlProgress = -1;    // download: -1 none, 0..1 running
        public bool DlQueued;

        public bool IsLocal { get { return Source == SourceKind.Local; } }

        public string DisplayTitle
        {
            get
            {
                if (!string.IsNullOrEmpty(Title)) return Title;
                if (IsLocal) return Fs.Stem(Location);
                return Location;
            }
        }

        public string Line
        {
            get { return string.IsNullOrEmpty(Artist) ? DisplayTitle : Artist + " — " + DisplayTitle; }
        }

        public Track Clone()
        {
            var t = (Track)MemberwiseClone();
            t.Sel = false; t.Played = false; t.DlProgress = -1; t.DlQueued = false;
            return t;
        }

        public bool Downloading { get { return DlQueued || DlProgress >= 0; } }

        public static Track FromPath(string path)
        {
            var t = new Track { Location = path, Source = SourceKind.Local };
            t.IsVideo = Media.IsVideoExt(Fs.Ext(path));
            return t;
        }

        public static Track FromUrl(string url)
        {
            var t = new Track { Location = url.Trim(), Source = Sources.Detect(url) };
            t.IsVideo = Sources.IsVideoPlatform(t.Source);
            return t;
        }
    }

    sealed class Playlist
    {
        public string Name = "Playlist";
        public readonly List<Track> Items = new List<Track>();
        public string Id = "";          // autosave file stem
        public bool Dirty;
        public int TopRow, Focus = -1;  // view state

        public int IndexOf(Track t) { return Items.IndexOf(t); }
        public double TotalDuration
        {
            get { double s = 0; foreach (var t in Items) s += t.Duration; return s; }
        }
    }

    /// Path helpers that never throw. .NET Framework's Path.* reject '|', '"', '<', '>' and control characters
    /// ("Illegal characters in path"), but names from the web, yt-dlp templates and imported sheets can contain them.
    static class Fs
    {
        public static string Name(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            int i = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        public static string Ext(string p)
        {
            string n = Name(p);
            int d = n.LastIndexOf('.');
            return d >= 0 && d < n.Length - 1 ? n.Substring(d) : "";
        }

        public static string Stem(string p)
        {
            string n = Name(p);
            int d = n.LastIndexOf('.');
            return d > 0 ? n.Substring(0, d) : n;
        }

        /// "C:\...", "C:/...", "\\server\..." or "\..." (Path.IsPathRooted throws on the same characters).
        public static bool IsRooted(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            return p[0] == '\\' || p[0] == '/' || (p.Length >= 2 && p[1] == ':' && char.IsLetter(p[0]));
        }
    }

    static class Media
    {
        public static readonly string[] AudioExts = {
            ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".wav", ".wma", ".aif", ".aiff", ".alac", ".ape", ".wv",
            ".mka", ".mpc", ".tta", ".ac3", ".dts", ".dsf", ".dff", ".mp2", ".m4b", ".spx", ".caf", ".amr", ".tak", ".weba"
        };
        public static readonly string[] VideoExts = {
            ".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".m4v", ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp", ".ogv"
        };
        static readonly HashSet<string> audio = new HashSet<string>(AudioExts, StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> video = new HashSet<string>(VideoExts, StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> lists = new HashSet<string>(new[] { ".m3u", ".m3u8", ".pls", ".xlsx", ".xpl" }, StringComparer.OrdinalIgnoreCase);

        /// Formats Media Foundation does not decode on a stock Windows (esp. LTSC/N without Store codecs): go straight to ffmpeg.
        static readonly HashSet<string> ffOnly = new HashSet<string>(new[] {
            ".ogg", ".oga", ".opus", ".ape", ".wv", ".mka", ".mpc", ".tta", ".dsf", ".dff", ".spx", ".tak", ".weba", ".webm", ".mkv", ".flv", ".ogv", ".dts", ".caf", ".amr"
        }, StringComparer.OrdinalIgnoreCase);

        public static bool IsAudioExt(string ext) { return ext != null && audio.Contains(ext); }
        public static bool IsVideoExt(string ext) { return ext != null && video.Contains(ext); }
        public static bool IsMediaExt(string ext) { return IsAudioExt(ext) || IsVideoExt(ext); }
        public static bool IsPlaylistExt(string ext) { return ext != null && lists.Contains(ext); }
        public static bool PreferFfmpeg(string ext) { return ext != null && ffOnly.Contains(ext); }

        public static string EverythingExtFilter(bool withVideo)
        {
            var sb = new StringBuilder("ext:");
            foreach (var e in AudioExts) sb.Append(e.Substring(1)).Append(';');
            if (withVideo) foreach (var e in VideoExts) sb.Append(e.Substring(1)).Append(';');
            sb.Length--;
            return sb.ToString();
        }
    }

    static class Sources
    {
        public static readonly string[] Names = { "Local", "YouTube", "YouTube Music", "SoundCloud", "Bandcamp", "Audius", "Internet Archive", "Niconico", "Bilibili", "Web", "Stream" };
        public static readonly string[] Short = { "FILE", "YT", "YTM", "SC", "BC", "AUD", "IA", "NICO", "BILI", "WEB", "URL" };

        public static string Name(SourceKind k) { return Names[(int)k]; }
        public static string Badge(SourceKind k) { return Short[(int)k]; }

        public static bool IsVideoPlatform(SourceKind k)
        {
            return k == SourceKind.YouTube || k == SourceKind.Niconico || k == SourceKind.Bilibili || k == SourceKind.Web;
        }

        public static bool IsUrl(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            return s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        public static SourceKind Detect(string url)
        {
            if (!IsUrl(url)) return SourceKind.Local;
            string host;
            try { host = new Uri(url.Trim()).Host.ToLowerInvariant(); } catch { return SourceKind.Web; }
            if (host == "music.youtube.com") return SourceKind.YouTubeMusic;
            if (host.EndsWith("youtube.com") || host == "youtu.be" || host.EndsWith("youtube-nocookie.com")) return SourceKind.YouTube;
            if (host.EndsWith("soundcloud.com") || host == "snd.sc") return SourceKind.SoundCloud;
            if (host.EndsWith("bandcamp.com") || host.EndsWith("bcbits.com")) return SourceKind.Bandcamp;
            if (host.EndsWith("audius.co")) return SourceKind.Audius;
            if (host.EndsWith("archive.org")) return SourceKind.Archive;
            if (host.EndsWith("nicovideo.jp") || host == "nico.ms") return SourceKind.Niconico;
            if (host.EndsWith("bilibili.com") || host == "b23.tv") return SourceKind.Bilibili;
            if (LooksLikeDirectMedia(url)) return SourceKind.Stream;
            return SourceKind.Web;
        }

        public static bool LooksLikeDirectMedia(string url)
        {
            try
            {
                string path = new Uri(url.Trim()).AbsolutePath;
                string ext = Fs.Ext(path);
                return Media.IsMediaExt(ext) || string.Equals(ext, ".m3u8", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".pls", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    static class Fmt
    {
        /// 3:07, 1:02:03; with fraction: 1:02.50
        public static string Time(double s, bool fraction = false)
        {
            if (double.IsNaN(s) || double.IsInfinity(s) || s < 0) s = 0;
            if (fraction)
            {
                int m = (int)(s / 60);
                double r = s - m * 60;
                return m.ToString(CultureInfo.InvariantCulture) + ":" + r.ToString("00.00", CultureInfo.InvariantCulture);
            }
            long t = (long)Math.Floor(s);
            long h = t / 3600, mm = t / 60 % 60, ss = t % 60;
            return h > 0 ? h + ":" + mm.ToString("00") + ":" + ss.ToString("00") : mm + ":" + ss.ToString("00");
        }

        /// Accepts "75", "1:15", "1:15.25", "01:02:03.5" (also with ',' as decimal separator). NaN on failure.
        public static double ParseTime(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return double.NaN;
            s = s.Trim().Replace(',', '.');
            var parts = s.Split(':');
            double total = 0;
            foreach (var p in parts)
            {
                double v;
                if (!double.TryParse(p.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return double.NaN;
                total = total * 60 + v;
            }
            return total;
        }

        public static string Size(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1073741824.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        }

        public static string Trunc(string s, int n) { return s == null || s.Length <= n ? s : s.Substring(0, n - 1) + "…"; }
    }
}
