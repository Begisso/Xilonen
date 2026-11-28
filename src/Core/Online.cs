using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Xilonen
{
    // SoundCloud and Bandcamp are not search sources (their links still play when pasted).
    enum Provider { Everything = 0, YouTube, YouTubeMusic, Audius, Archive, Niconico, Bilibili, AllOnline }

    sealed class SearchResult
    {
        public Track Track;
        public bool IsCollection;   // album / archive item / playlist: expands into several tracks when added
        public string Info = "";    // second line: channel, album, folder...
        public long Size;           // local files
    }

    /// Stream addresses for one playback (yt-dlp output or a direct URL).
    sealed class ResolvedMedia
    {
        public string AudioUrl, VideoUrl;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public double Duration, Fps;
        public string Title, Artist, Thumb, Format = "";
        public DateTime Expires = DateTime.UtcNow.AddMinutes(30);
        public bool HasVideo { get { return VideoUrl != null; } }
    }

    static class Online
    {
        public static readonly string[] ProviderNames = {
            "Everything (local files)", "YouTube", "YouTube Music", "Audius", "Internet Archive", "Niconico", "Bilibili", "All online"
        };

        public static Settings Cfg;
        static Tools T { get { return Tools.Current; } }

        public static bool NeedsYtDlp(Provider p)
        {
            return p == Provider.YouTube || p == Provider.YouTubeMusic || p == Provider.Niconico || p == Provider.Bilibili;
        }

        static readonly Provider[] AllOnline = { Provider.YouTube, Provider.YouTubeMusic, Provider.Audius, Provider.Archive };

        // ---------------------------------------------------------------- search

        public static List<SearchResult> Search(Provider p, string q, int n, CancellationToken ct, Action<string> warn)
        {
            switch (p)
            {
                case Provider.YouTube: return YtSearch("ytsearch" + n + ":" + q, SourceKind.YouTube, n, ct);
                case Provider.YouTubeMusic: return YtSearch("https://music.youtube.com/search?q=" + Net.UrlEncode(q) + "#songs", SourceKind.YouTubeMusic, n, ct);
                case Provider.Niconico: return YtSearch("nicosearch" + n + ":" + q, SourceKind.Niconico, n, ct);
                case Provider.Bilibili: return YtSearch("bilisearch" + n + ":" + q, SourceKind.Bilibili, n, ct);
                case Provider.Audius: return Audius(q, n, ct);
                case Provider.Archive: return Archive(q, n, ct);
                case Provider.AllOnline: return All(q, n, ct, warn);
            }
            return new List<SearchResult>();
        }

        /// The same video found on YouTube and YouTube Music counts once.
        static string DedupeKey(Track t)
        {
            var m = YtId.Match(t.Location ?? "");
            return m.Success ? "yt:" + m.Groups[1].Value : (t.Location ?? "").ToLowerInvariant();
        }

        static readonly Regex YtId = new Regex(@"(?:[?&]v=|youtu\.be/|/shorts/)([A-Za-z0-9_-]{11})", RegexOptions.Compiled);

        /// Queries several services in parallel and interleaves their results (first hit of each, second of each, ...).
        static List<SearchResult> All(string q, int n, CancellationToken ct, Action<string> warn)
        {
            int per = Math.Max(10, n);
            var lists = new List<SearchResult>[AllOnline.Length];
            var errors = new string[AllOnline.Length];
            var threads = new List<Thread>();
            for (int i = 0; i < AllOnline.Length; i++)
            {
                int k = i;
                var prov = AllOnline[i];
                if (NeedsYtDlp(prov) && (T == null || !T.HasYtDlp)) { lists[k] = new List<SearchResult>(); errors[k] = ProviderNames[(int)prov] + ": needs yt-dlp"; continue; }
                var th = new Thread(() =>
                {
                    try { lists[k] = Search(prov, q, per, ct, null); }
                    catch (Exception ex) { lists[k] = new List<SearchResult>(); errors[k] = ProviderNames[(int)prov] + ": " + Short(ex); }
                }) { IsBackground = true };
                th.Start();
                threads.Add(th);
            }
            foreach (var th in threads) th.Join();
            ct.ThrowIfCancellationRequested();
            var merged = new List<SearchResult>();
            var seen = new HashSet<string>();
            for (int row = 0; ; row++)
            {
                bool any = false;
                foreach (var l in lists)
                    if (l != null && row < l.Count)
                    {
                        any = true;
                        if (seen.Add(DedupeKey(l[row].Track))) merged.Add(l[row]);
                    }
                if (!any) break;
            }
            var errs = new List<string>();
            foreach (var e in errors) if (e != null) errs.Add(e);
            if (errs.Count > 0) warn?.Invoke(string.Join("  ·  ", errs));
            return merged;
        }

        public static string Short(Exception ex)
        {
            var e = ex;
            while (e is AggregateException && e.InnerException != null) e = e.InnerException;
            string m = e.Message ?? "error";
            return m.Length > 160 ? m.Substring(0, 157) + "..." : m;
        }

        internal static List<string> YtArgs()
        {
            var a = new List<string> { "--no-warnings", "--no-progress", "--ignore-config", "--socket-timeout", "15" };
            string proxy = Cfg != null ? (Cfg.Proxy ?? "").Trim() : "";
            if (proxy.Length > 0) { a.Add("--proxy"); a.Add(proxy); }
            return a;
        }

        static object RunYtJson(List<string> args, int timeoutMs, CancellationToken ct)
        {
            if (T == null || !T.HasYtDlp) throw new InvalidOperationException("yt-dlp is not installed (Menu › Tools)");
            var r = Proc.Run(T.YtDlp, args, timeoutMs, ct);
            string json = r.Out.Trim();
            if (json.Length == 0 || (json[0] != '{' && json[0] != '['))
            {
                string err = ExtractError(r.Err);
                throw new Exception(err.Length > 0 ? err : "yt-dlp returned nothing (exit " + r.Exit + ")");
            }
            // -J prints one JSON document; with multiple URLs it prints one per line, take the first
            int nl = json.IndexOf('\n');
            if (nl > 0 && json[0] == '{' && json.Substring(0, nl).TrimEnd().EndsWith("}")) json = json.Substring(0, nl);
            return Json.Parse(json);
        }

        internal static string ExtractError(string stderr)
        {
            if (string.IsNullOrEmpty(stderr)) return "";
            foreach (var line in stderr.Replace("\r", "").Split('\n'))
            {
                int i = line.IndexOf("ERROR:", StringComparison.Ordinal);
                if (i >= 0) return line.Substring(i + 6).Trim();
            }
            return Proc.LastLines(stderr, 2);
        }

        static List<SearchResult> YtSearch(string target, SourceKind kind, int n, CancellationToken ct)
        {
            var args = YtArgs();
            args.AddRange(new[] { "--flat-playlist", "-J", "--playlist-end", n.ToString(CultureInfo.InvariantCulture), target });
            var root = RunYtJson(args, 60000, ct);
            var results = new List<SearchResult>();
            var entries = Json.A(root, "entries");
            if (entries == null) return results;
            foreach (var e in entries)
            {
                var t = EntryToTrack(e, kind);
                if (t == null) continue;
                string info = Json.First(e, "channel", "uploader", "artist", "creator") ?? "";
                double views = Json.N(e, "view_count", -1);
                if (views >= 0) info += (info.Length > 0 ? "  ·  " : "") + Views(views);
                results.Add(new SearchResult { Track = t, Info = info });
                if (results.Count >= n) break;
            }
            return results;
        }

        static string Views(double v)
        {
            if (v >= 1e9) return (v / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + "B views";
            if (v >= 1e6) return (v / 1e6).ToString("0.#", CultureInfo.InvariantCulture) + "M views";
            if (v >= 1e3) return (v / 1e3).ToString("0.#", CultureInfo.InvariantCulture) + "K views";
            return ((long)v) + " views";
        }

        /// One yt-dlp (flat) entry -> Track. Returns null when the entry has no usable URL.
        static Track EntryToTrack(object e, SourceKind kind)
        {
            string url = Json.First(e, "webpage_url", "url", "original_url");
            string id = Json.S(e, "id");
            string ie = Json.S(e, "ie_key") ?? "";
            if (url != null && !Sources.IsUrl(url))
            {
                if (ie.StartsWith("Youtube", StringComparison.OrdinalIgnoreCase) || kind == SourceKind.YouTube) url = "https://www.youtube.com/watch?v=" + url;
                else url = null;
            }
            if (url == null && id != null && (kind == SourceKind.YouTube || kind == SourceKind.YouTubeMusic || ie.StartsWith("Youtube", StringComparison.OrdinalIgnoreCase)))
                url = (kind == SourceKind.YouTubeMusic ? "https://music.youtube.com/watch?v=" : "https://www.youtube.com/watch?v=") + id;
            if (url == null) return null;
            var t = Track.FromUrl(url);
            if (kind == SourceKind.YouTubeMusic && t.Source == SourceKind.YouTube) t.Source = SourceKind.YouTubeMusic;
            t.Title = Json.First(e, "track", "title") ?? "";
            t.Artist = Json.First(e, "artist", "creator", "channel", "uploader") ?? "";
            if (t.Artist.Length == 0)
            {
                var artists = Json.A(e, "artists");
                if (artists != null && artists.Count > 0) t.Artist = artists[0] as string ?? "";
            }
            t.Album = Json.S(e, "album") ?? "";
            t.Duration = Json.N(e, "duration", 0);
            t.Thumb = BestThumb(e) ?? "";
            if (t.Thumb.Length == 0 && id != null && (t.Source == SourceKind.YouTube || t.Source == SourceKind.YouTubeMusic))
                t.Thumb = "https://i.ytimg.com/vi/" + id + "/mqdefault.jpg";
            if (t.Title.Length == 0) TitleFromUrl(t);
            if (t.Source == SourceKind.YouTubeMusic) t.IsVideo = false;
            t.MetaLoaded = true;
            return t;
        }

        static string BestThumb(object e)
        {
            string th = Json.S(e, "thumbnail");
            if (!string.IsNullOrEmpty(th)) return th;
            var list = Json.A(e, "thumbnails");
            if (list == null || list.Count == 0) return null;
            // pick the smallest one that is at least 300px wide (cheap to download), else the last
            string best = null; double bw = 1e9;
            foreach (var x in list)
            {
                double w = Json.N(x, "width", 0);
                string u = Json.S(x, "url");
                if (u == null) continue;
                if (w >= 300 && w < bw) { bw = w; best = u; }
            }
            return best ?? Json.S(list[list.Count - 1], "url");
        }

        /// soundcloud.com/artist/some-track -> "some track" by "artist"
        static void TitleFromUrl(Track t)
        {
            try
            {
                var u = new Uri(t.Location);
                var seg = u.AbsolutePath.Trim('/').Split('/');
                if (seg.Length >= 2 && t.Source == SourceKind.SoundCloud)
                {
                    if (t.Artist.Length == 0) t.Artist = Uri.UnescapeDataString(seg[0]).Replace('-', ' ');
                    t.Title = Uri.UnescapeDataString(seg[1]).Replace('-', ' ');
                }
                else if (seg.Length >= 1 && seg[seg.Length - 1].Length > 0)
                    t.Title = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(seg[seg.Length - 1]));
                else t.Title = u.Host;
            }
            catch { t.Title = t.Location; }
        }

        // ---------------------------------------------------------------- Audius (open API)

        static List<SearchResult> Audius(string q, int n, CancellationToken ct)
        {
            string json = Net.GetString("https://api.audius.co/v1/tracks/search?query=" + Net.UrlEncode(q) + "&limit=" + Math.Min(100, n + 10) + "&app_name=Xilonen", ct);
            var results = new List<SearchResult>();
            var data = Json.A(Json.Parse(json), "data");
            if (data == null) return results;
            foreach (var d in data)
            {
                if (results.Count >= n) break;
                if (d is Dictionary<string, object> dd && dd.TryGetValue("is_streamable", out object s) && s is bool sb && !sb) continue;
                string id = Json.S(d, "id");
                if (string.IsNullOrEmpty(id)) continue;
                var t = new Track
                {
                    Location = "https://api.audius.co/v1/tracks/" + id + "/stream?app_name=Xilonen",
                    Source = SourceKind.Audius,
                    Title = Json.S(d, "title") ?? "",
                    Artist = Json.S(Json.O(d, "user"), "name") ?? "",
                    Duration = Json.N(d, "duration", 0),
                    Thumb = Json.S(Json.O(d, "artwork"), "480x480") ?? Json.S(Json.O(d, "artwork"), "150x150") ?? "",
                    MetaLoaded = true
                };
                string genre = Json.S(d, "genre") ?? "";
                double plays = Json.N(d, "play_count", -1);
                results.Add(new SearchResult { Track = t, Info = t.Artist + (genre.Length > 0 ? "  ·  " + genre : "") + (plays >= 0 ? "  ·  " + ((long)plays) + " plays" : "") });
            }
            return results;
        }

        // ---------------------------------------------------------------- Internet Archive

        static List<SearchResult> Archive(string q, int n, CancellationToken ct)
        {
            string url = "https://archive.org/advancedsearch.php?q=" + Net.UrlEncode("(" + q + ") AND mediatype:(audio OR etree)") +
                         "&fl%5B%5D=identifier&fl%5B%5D=title&fl%5B%5D=creator&fl%5B%5D=year&fl%5B%5D=downloads&sort%5B%5D=downloads+desc&rows=" + n + "&output=json";
            var root = Json.Parse(Net.GetString(url, ct));
            var docs = Json.A(Json.O(root, "response"), "docs");
            var results = new List<SearchResult>();
            if (docs == null) return results;
            foreach (var d in docs)
            {
                string id = Json.S(d, "identifier");
                if (string.IsNullOrEmpty(id)) continue;
                var t = new Track
                {
                    Location = "https://archive.org/details/" + id,
                    Source = SourceKind.Archive,
                    Title = StrOrFirst(d, "title") ?? id,
                    Artist = StrOrFirst(d, "creator") ?? "",
                    Thumb = "https://archive.org/services/img/" + id,
                    MetaLoaded = true
                };
                string year = StrOrFirst(d, "year") ?? "";
                results.Add(new SearchResult { Track = t, IsCollection = true, Info = "Item" + (t.Artist.Length > 0 ? "  ·  " + t.Artist : "") + (year.Length > 0 ? "  ·  " + year : "") });
            }
            return results;
        }

        static string StrOrFirst(object o, string key)
        {
            string s = Json.S(o, key);
            if (s != null) return s;
            var a = Json.A(o, key);
            return a != null && a.Count > 0 ? a[0] as string : null;
        }

        static readonly string[] ArchiveLossy = { "VBR MP3", "128Kbps MP3", "64Kbps MP3", "MP3", "Ogg Vorbis", "Flac", "Apple Lossless Audio", "24bit Flac", "WAVE" };
        static readonly string[] ArchiveLossless = { "Flac", "24bit Flac", "Apple Lossless Audio", "WAVE", "VBR MP3", "Ogg Vorbis", "128Kbps MP3", "MP3", "64Kbps MP3" };

        static List<Track> ExpandArchive(string id, CancellationToken ct)
        {
            var root = Json.Parse(Net.GetString("https://archive.org/metadata/" + Net.UrlEncode(id), ct));
            var meta = Json.O(root, "metadata");
            string album = StrOrFirst(meta, "title") ?? id, creator = StrOrFirst(meta, "creator") ?? "";
            var files = Json.A(root, "files") ?? new List<object>();
            var order = Cfg != null && Cfg.ArchiveLossless ? ArchiveLossless : ArchiveLossy;
            string fmt = null;
            foreach (var f in order)
            {
                foreach (var x in files) if (string.Equals(Json.S(x, "format"), f, StringComparison.OrdinalIgnoreCase)) { fmt = f; break; }
                if (fmt != null) break;
            }
            var tracks = new List<KeyValuePair<double, Track>>();
            if (fmt == null) return new List<Track>();
            bool isVideo = false;
            foreach (var x in files)
            {
                if (!string.Equals(Json.S(x, "format"), fmt, StringComparison.OrdinalIgnoreCase)) continue;
                string name = Json.S(x, "name");
                if (string.IsNullOrEmpty(name)) continue;
                var segs = name.Split('/');
                for (int i = 0; i < segs.Length; i++) segs[i] = Uri.EscapeDataString(segs[i]);
                var t = new Track
                {
                    Location = "https://archive.org/download/" + Uri.EscapeDataString(id) + "/" + string.Join("/", segs),
                    Source = SourceKind.Archive,
                    Title = Json.S(x, "title") ?? Path.GetFileNameWithoutExtension(name),
                    Artist = Json.S(x, "creator") ?? Json.S(x, "artist") ?? creator,
                    Album = Json.S(x, "album") ?? album,
                    Thumb = "https://archive.org/services/img/" + id,
                    IsVideo = isVideo,
                    MetaLoaded = true
                };
                string len = Json.S(x, "length");
                if (len != null) { double d = Fmt.ParseTime(len); if (!double.IsNaN(d)) t.Duration = d; }
                double trackNo = 1e6 + tracks.Count;
                string tn = Json.S(x, "track");
                if (tn != null)
                {
                    int slash = tn.IndexOf('/');
                    double v;
                    if (double.TryParse(slash > 0 ? tn.Substring(0, slash) : tn, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) trackNo = v;
                }
                tracks.Add(new KeyValuePair<double, Track>(trackNo, t));
            }
            tracks.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : string.CompareOrdinal(a.Value.Location, b.Value.Location));
            var list = new List<Track>();
            foreach (var kv in tracks) list.Add(kv.Value);
            return list;
        }

        static string ArchiveId(string url, out string file)
        {
            file = null;
            try
            {
                var u = new Uri(url);
                if (!u.Host.EndsWith("archive.org")) return null;
                var seg = u.AbsolutePath.Trim('/').Split('/');
                if (seg.Length >= 2 && (seg[0] == "details" || seg[0] == "download"))
                {
                    if (seg[0] == "download" && seg.Length >= 3) file = string.Join("/", seg, 2, seg.Length - 2);
                    return Uri.UnescapeDataString(seg[1]);
                }
            }
            catch { }
            return null;
        }

        // ---------------------------------------------------------------- expand (links, albums, playlists)

        /// Turns a pasted link or a collection result into playable tracks.
        public static List<Track> Expand(string url, CancellationToken ct)
        {
            url = url.Trim();
            var list = new List<Track>();
            string file;
            string archiveId = ArchiveId(url, out file);
            if (archiveId != null && file == null) return ExpandArchive(archiveId, ct);
            if (Sources.LooksLikeDirectMedia(url) || (archiveId != null && file != null))
            {
                var t = Track.FromUrl(url);
                if (archiveId != null) t.Source = SourceKind.Archive;
                else t.Source = SourceKind.Stream;
                TitleFromUrl(t);
                t.IsVideo = Media.IsVideoExt(SafeExt(url));
                t.MetaLoaded = true;
                list.Add(t);
                return list;
            }
            if (url.StartsWith("https://api.audius.co/", StringComparison.OrdinalIgnoreCase))
            {
                var t = Track.FromUrl(url); t.Source = SourceKind.Audius; t.Title = "Audius track"; list.Add(t); return list;
            }
            var args = YtArgs();
            args.AddRange(new[] { "--flat-playlist", "-J", url });
            var root = RunYtJson(args, 120000, ct);
            var kind = Sources.Detect(url);
            var entries = Json.A(root, "entries");
            if (entries != null)
            {
                string album = Json.S(root, "title") ?? "";
                foreach (var e in entries)
                {
                    var t = EntryToTrack(e, kind);
                    if (t == null) continue;
                    if (t.Album.Length == 0 && kind == SourceKind.Bandcamp) t.Album = album;
                    if (t.Thumb.Length == 0) t.Thumb = BestThumb(root) ?? "";
                    list.Add(t);
                }
            }
            else
            {
                var t = EntryToTrack(root, kind) ?? Track.FromUrl(url);
                string vcodec = Json.S(root, "vcodec");
                if (vcodec != null) t.IsVideo = vcodec != "none";
                list.Add(t);
            }
            return list;
        }

        static string SafeExt(string url) { try { return Path.GetExtension(new Uri(url).AbsolutePath); } catch { return ""; } }

        // ---------------------------------------------------------------- resolve (stream URLs at play time)

        static readonly Dictionary<string, ResolvedMedia> cache = new Dictionary<string, ResolvedMedia>();

        public static ResolvedMedia Resolve(Track t, bool wantVideo, bool haveFfmpeg, CancellationToken ct)
        {
            string key = t.Location + "|" + (wantVideo ? "v" : "a") + (haveFfmpeg ? "f" : "m");
            lock (cache)
            {
                ResolvedMedia hit;
                if (cache.TryGetValue(key, out hit) && hit.Expires > DateTime.UtcNow) return hit;
            }
            var res = ResolveUncached(t, wantVideo, haveFfmpeg, ct);
            lock (cache)
            {
                if (cache.Count > 300) cache.Clear();
                cache[key] = res;
            }
            return res;
        }

        public static void Forget(Track t)
        {
            lock (cache)
            {
                var dead = new List<string>();
                foreach (var k in cache.Keys) if (k.StartsWith(t.Location + "|", StringComparison.Ordinal)) dead.Add(k);
                foreach (var k in dead) cache.Remove(k);
            }
        }

        static bool IsDirect(Track t)
        {
            if (t.Source == SourceKind.Stream || t.Source == SourceKind.Audius) return true;
            string file;
            return ArchiveId(t.Location, out file) != null && file != null;
        }

        static ResolvedMedia ResolveUncached(Track t, bool wantVideo, bool haveFfmpeg, CancellationToken ct)
        {
            if (IsDirect(t))
            {
                var d = new ResolvedMedia { AudioUrl = t.Location, Duration = t.Duration, Title = t.Title, Artist = t.Artist, Thumb = t.Thumb, Expires = DateTime.UtcNow.AddHours(6) };
                if (wantVideo && Media.IsVideoExt(SafeExt(t.Location))) d.VideoUrl = t.Location;
                d.Format = "direct stream";
                return d;
            }
            if (T == null || !T.HasYtDlp) throw new InvalidOperationException("yt-dlp is needed to play " + Sources.Name(t.Source) + " links (Menu › Tools › Install yt-dlp)");

            int h = Cfg != null ? Cfg.VideoMaxHeight : 720;
            string fmt;
            if (wantVideo)
                fmt = "bv*[height<=?" + h + "][vcodec^=avc1]+ba/bv*[height<=?" + h + "][vcodec!^=av01]+ba/b[height<=?" + h + "]/bv*+ba/b";
            else if (haveFfmpeg)
                fmt = "ba/b";
            else // Media Foundation only: progressive AAC/MP3
                fmt = "ba[ext=m4a][protocol=https]/ba[ext=mp3][protocol=https]/ba[protocol=https][acodec!=opus]/b[ext=mp4][protocol=https]/ba/b";

            var args = YtArgs();
            args.AddRange(new[] { "-J", "--no-playlist", "-f", fmt, t.Location });
            var root = RunYtJson(args, 90000, ct);

            var r = new ResolvedMedia
            {
                Duration = Json.N(root, "duration", 0),
                Title = Json.First(root, "track", "title"),
                Artist = Json.First(root, "artist", "creator", "uploader", "channel"),
                Thumb = BestThumb(root),
            };
            var req = Json.A(root, "requested_formats");
            if (req != null && req.Count > 0)
            {
                foreach (var f in req)
                {
                    string url = Json.S(f, "url");
                    if (url == null) continue;
                    string v = Json.S(f, "vcodec") ?? "none", a = Json.S(f, "acodec") ?? "none";
                    if (v != "none" && r.VideoUrl == null) { r.VideoUrl = url; r.Fps = Json.N(f, "fps", 0); CopyHeaders(f, r); }
                    if (a != "none" && r.AudioUrl == null) { r.AudioUrl = url; CopyHeaders(f, r); }
                    r.Format += (r.Format.Length > 0 ? " + " : "") + (Json.S(f, "format_note") ?? Json.S(f, "format_id") ?? "") + " " + (v != "none" ? v : a);
                }
            }
            else
            {
                string url = Json.S(root, "url");
                string v = Json.S(root, "vcodec") ?? "none", a = Json.S(root, "acodec") ?? "";
                r.AudioUrl = url;
                if (wantVideo && v != "none" && v != "") { r.VideoUrl = url; r.Fps = Json.N(root, "fps", 0); }
                CopyHeaders(root, r);
                r.Format = (Json.S(root, "format") ?? "") + (a.Length > 0 && a != "none" ? " " + a : "");
            }
            if (r.AudioUrl == null) throw new Exception("No playable stream found");
            r.Expires = ExpiryOf(r.AudioUrl);
            return r;
        }

        static void CopyHeaders(object o, ResolvedMedia r)
        {
            var h = Json.O(o, "http_headers");
            if (h == null) return;
            foreach (var kv in h) if (kv.Value is string s) r.Headers[kv.Key] = s;
        }

        static readonly Regex ExpireRx = new Regex("[?&/]expire[=/](\\d{9,11})", RegexOptions.Compiled);

        static DateTime ExpiryOf(string url)
        {
            var m = ExpireRx.Match(url ?? "");
            long unix;
            if (m.Success && long.TryParse(m.Groups[1].Value, out unix))
            {
                var at = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unix).AddMinutes(-10);
                var cap = DateTime.UtcNow.AddHours(5);
                return at < cap ? at : cap;
            }
            return DateTime.UtcNow.AddMinutes(25);
        }
    }
}
