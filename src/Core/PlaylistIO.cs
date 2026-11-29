using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Xilonen
{
    /// Playlist persistence: fast TSV autosave (.xpl), Excel (.xlsx) save/import, M3U/PLS import/export.
    static class PlaylistIO
    {
        // ---------------------------------------------------------------- autosave (.xpl, tab separated)

        public static void SaveXpl(Playlist pl, string path)
        {
            var sb = new StringBuilder(pl.Items.Count * 120 + 64);
            sb.Append("XILONEN\t1\t").Append(Esc(pl.Name)).Append('\n');
            foreach (var t in pl.Items)
            {
                sb.Append(Esc(t.Location)).Append('\t')
                  .Append(((int)t.Source).ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(Esc(t.Title)).Append('\t').Append(Esc(t.Artist)).Append('\t').Append(Esc(t.Album)).Append('\t')
                  .Append(t.Duration.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(t.IsVideo ? '1' : '0').Append('\t')
                  .Append(Esc(t.Thumb)).Append('\t')
                  .Append(t.MetaLoaded ? '1' : '0').Append('\t')
                  .Append(Esc(t.Origin)).Append('\n');
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        public static Playlist LoadXpl(string path)
        {
            var pl = new Playlist { Id = Path.GetFileNameWithoutExtension(path) };
            using (var r = new StreamReader(path, Encoding.UTF8))
            {
                string head = r.ReadLine();
                if (head == null || !head.StartsWith("XILONEN\t")) throw new InvalidDataException("Not a Xilonen playlist");
                var hp = head.Split('\t');
                if (hp.Length > 2) pl.Name = Unesc(hp[2]);
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    var p = line.Split('\t');
                    if (p.Length < 1 || p[0].Length == 0) continue;
                    var t = new Track { Location = Unesc(p[0]) };
                    int src;
                    t.Source = p.Length > 1 && int.TryParse(p[1], out src) && src >= 0 && src <= (int)SourceKind.Stream ? (SourceKind)src : Sources.Detect(t.Location);
                    if (p.Length > 2) t.Title = Unesc(p[2]);
                    if (p.Length > 3) t.Artist = Unesc(p[3]);
                    if (p.Length > 4) t.Album = Unesc(p[4]);
                    double d;
                    if (p.Length > 5 && double.TryParse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture, out d)) t.Duration = d;
                    if (p.Length > 6) t.IsVideo = p[6] == "1";
                    if (p.Length > 7) t.Thumb = Unesc(p[7]);
                    t.MetaLoaded = p.Length > 8 ? p[8] == "1" : !t.IsLocal;
                    if (p.Length > 9) t.Origin = Unesc(p[9]);
                    pl.Items.Add(t);
                }
            }
            return pl;
        }

        static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { '\\', '\t', '\n', '\r' }) < 0) return s;
            return s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");
        }

        static string Unesc(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    sb.Append(n == 't' ? '\t' : n == 'n' ? '\n' : n == 'r' ? '\r' : n);
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------- Excel

        static readonly string[] Columns = { "#", "Title", "Artist", "Album", "Duration", "Source", "Location", "Video", "Sections", "Origin" };

        public static Xlsx.Sheet ToSheet(Playlist pl, SectionStore sections)
        {
            var sh = new Xlsx.Sheet { Name = pl.Name };
            sh.Widths = new double[] { 5, 42, 28, 28, 9, 14, 70, 7, 40, 50 };
            sh.Rows.Add(Columns);
            int n = 1;
            foreach (var t in pl.Items)
            {
                sh.Rows.Add(new object[] {
                    (double)n++, t.DisplayTitle, t.Artist, t.Album, new Xlsx.Duration(t.Duration), Sources.Name(t.Source), t.Location,
                    t.IsVideo ? "yes" : "", Section.Join(sections.Get(t.Location)), t.Origin
                });
            }
            return sh;
        }

        public static void SaveXlsx(string path, IList<Playlist> lists, SectionStore sections)
        {
            var sheets = new List<Xlsx.Sheet>();
            foreach (var pl in lists) sheets.Add(ToSheet(pl, sections));
            Xlsx.Write(path, sheets);
        }

        /// Imports every sheet that contains playable locations. Sections found in the sheet are merged into the store.
        public static List<Playlist> LoadXlsx(string path, SectionStore sections)
        {
            var result = new List<Playlist>();
            string baseDir = Path.GetDirectoryName(Path.GetFullPath(path));
            foreach (var sheet in Xlsx.Read(path))
            {
                var pl = FromGrid(sheet.Key, sheet.Value, baseDir, sections);
                if (pl.Items.Count > 0) result.Add(pl);
            }
            return result;
        }

        static int FindCol(string[] header, params string[] names)
        {
            for (int c = 0; c < header.Length; c++)
            {
                string h = (header[c] ?? "").Trim().ToLowerInvariant();
                foreach (var n in names) if (h == n) return c;
            }
            for (int c = 0; c < header.Length; c++)
            {
                string h = (header[c] ?? "").Trim().ToLowerInvariant();
                foreach (var n in names) if (n.Length > 3 && h.Contains(n)) return c;
            }
            return -1;
        }

        static bool LooksLikeLocation(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (Sources.IsUrl(s)) return true;
            if (s.Length > 3 && s[1] == ':' && (s[2] == '\\' || s[2] == '/')) return true;
            if (s.StartsWith("\\\\")) return true;
            return Media.IsMediaExt(SafeExt(s));
        }

        static string SafeExt(string s) { return Fs.Ext(s); }

        static Playlist FromGrid(string name, List<string[]> rows, string baseDir, SectionStore sections)
        {
            var pl = new Playlist { Name = string.IsNullOrWhiteSpace(name) ? "Imported" : name };
            int headerRow = -1;
            int cLoc = -1, cTitle = -1, cArtist = -1, cAlbum = -1, cDur = -1, cSrc = -1, cVid = -1, cSec = -1, cOrigin = -1;
            for (int r = 0; r < Math.Min(rows.Count, 8); r++)
            {
                var h = rows[r];
                int loc = FindCol(h, "location", "path", "url", "file", "link", "filename", "source url", "ссылка", "путь");
                if (loc >= 0)
                {
                    headerRow = r; cLoc = loc;
                    cTitle = FindCol(h, "title", "name", "track", "название");
                    cArtist = FindCol(h, "artist", "author", "performer", "uploader", "исполнитель");
                    cAlbum = FindCol(h, "album", "альбом");
                    cDur = FindCol(h, "duration", "length", "time", "длительность");
                    cSrc = FindCol(h, "source", "service", "источник");
                    cVid = FindCol(h, "video");
                    cSec = FindCol(h, "sections", "loops", "секции");
                    cOrigin = FindCol(h, "origin");
                    if (cSrc == cLoc) cSrc = -1;
                    if (cOrigin == cLoc) cOrigin = -1;
                    break;
                }
            }
            if (headerRow < 0)
            {
                // no header: the first column that holds a path or URL
                for (int r = 0; r < Math.Min(rows.Count, 20) && cLoc < 0; r++)
                    for (int c = 0; c < rows[r].Length; c++)
                        if (LooksLikeLocation(rows[r][c])) { cLoc = c; break; }
                if (cLoc < 0) return pl;
            }

            for (int r = headerRow + 1; r < rows.Count; r++)
            {
                var row = rows[r];
                string loc = Cell(row, cLoc).Trim();
                if (!LooksLikeLocation(loc)) continue;
                if (!Sources.IsUrl(loc) && !Fs.IsRooted(loc))
                {
                    try { loc = Path.GetFullPath(Path.Combine(baseDir, loc)); } catch { loc = baseDir.TrimEnd('\\') + "\\" + loc; } // keep the row even with odd characters
                }
                var t = Sources.IsUrl(loc) ? Track.FromUrl(loc) : Track.FromPath(loc);
                t.Title = Cell(row, cTitle).Trim();
                t.Artist = Cell(row, cArtist).Trim();
                t.Album = Cell(row, cAlbum).Trim();
                t.Duration = ParseDuration(Cell(row, cDur));
                string src = Cell(row, cSrc).Trim();
                if (src.Length > 0 && Sources.IsUrl(loc))
                    for (int k = 0; k < Sources.Names.Length; k++)
                        if (string.Equals(Sources.Names[k], src, StringComparison.OrdinalIgnoreCase)) { t.Source = (SourceKind)k; break; }
                string vid = Cell(row, cVid).Trim().ToLowerInvariant();
                if (vid.Length > 0) t.IsVideo = vid == "yes" || vid == "1" || vid == "true" || vid == "да" || vid == "y";
                t.MetaLoaded = !t.IsLocal || t.Title.Length > 0;
                string origin = Cell(row, cOrigin).Trim();
                if (Sources.IsUrl(origin)) t.Origin = origin;
                var secs = Section.Split(Cell(row, cSec));
                if (secs.Count > 0) sections.Merge(t.Location, secs);
                pl.Items.Add(t);
            }
            return pl;
        }

        static string Cell(string[] row, int c) { return c >= 0 && c < row.Length ? row[c] ?? "" : ""; }

        static double ParseDuration(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0;
            s = s.Trim();
            if (s.IndexOf(':') >= 0) { double t = Fmt.ParseTime(s); return double.IsNaN(t) ? 0 : t; }
            double v;
            if (!double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v <= 0) return 0;
            return v < 1 ? v * 86400 : v; // Excel time value (fraction of a day) or plain seconds
        }

        // ---------------------------------------------------------------- M3U / PLS

        public static void SaveM3u(Playlist pl, string path)
        {
            var sb = new StringBuilder("#EXTM3U\r\n");
            foreach (var t in pl.Items)
            {
                string label = string.IsNullOrEmpty(t.Artist) ? t.DisplayTitle : t.Artist + " - " + t.DisplayTitle;
                label = label.Replace("\r", " ").Replace("\n", " ").Replace("\t", " "); // one line per entry
                sb.Append("#EXTINF:").Append(t.Duration > 0 ? ((int)Math.Round(t.Duration)).ToString(CultureInfo.InvariantCulture) : "-1").Append(',')
                  .Append(label).Append("\r\n");
                sb.Append(t.Location).Append("\r\n");
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        public static Playlist LoadM3u(string path)
        {
            var pl = new Playlist { Name = Path.GetFileNameWithoutExtension(path) };
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            bool pls = string.Equals(Path.GetExtension(path), ".pls", StringComparison.OrdinalIgnoreCase);
            Encoding enc = string.Equals(Path.GetExtension(path), ".m3u", StringComparison.OrdinalIgnoreCase) ? DetectM3uEncoding(path) : Encoding.UTF8;
            string pendingTitle = null; double pendingDur = 0;
            foreach (var raw in File.ReadAllLines(path, enc))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                string loc = null;
                if (pls)
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.StartsWith("File", StringComparison.OrdinalIgnoreCase)) loc = line.Substring(eq + 1).Trim();
                    else continue;
                }
                else if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = line.IndexOf(',');
                    double d;
                    if (comma > 8 && double.TryParse(line.Substring(8, comma - 8).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d > 0) pendingDur = d;
                    pendingTitle = comma > 0 ? line.Substring(comma + 1).Trim() : null;
                    continue;
                }
                else if (line[0] == '#') continue;
                else loc = line;

                if (loc.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) { try { loc = new Uri(loc).LocalPath; } catch { } }
                Track t;
                if (Sources.IsUrl(loc)) t = Track.FromUrl(loc);
                else
                {
                    if (!Fs.IsRooted(loc)) { try { loc = Path.GetFullPath(Path.Combine(dir, loc)); } catch { loc = dir.TrimEnd('\\') + "\\" + loc; } }
                    t = Track.FromPath(loc);
                }
                if (!string.IsNullOrEmpty(pendingTitle))
                {
                    int sep = pendingTitle.IndexOf(" - ", StringComparison.Ordinal);
                    if (sep > 0) { t.Artist = pendingTitle.Substring(0, sep); t.Title = pendingTitle.Substring(sep + 3); }
                    else t.Title = pendingTitle;
                }
                t.Duration = pendingDur;
                pendingTitle = null; pendingDur = 0;
                pl.Items.Add(t);
            }
            return pl;
        }

        static Encoding DetectM3uEncoding(string path)
        {
            var bytes = File.ReadAllBytes(path);
            try { new UTF8Encoding(false, true).GetString(bytes); return Encoding.UTF8; }
            catch { return Encoding.Default; }
        }
    }

    /// Saved A-B sections, keyed by track location, so they follow a song into every playlist.
    sealed class SectionStore
    {
        readonly Dictionary<string, List<Section>> map = new Dictionary<string, List<Section>>(StringComparer.OrdinalIgnoreCase);
        readonly string path;
        public bool Dirty;

        public SectionStore(string file)
        {
            path = file;
            try
            {
                if (!File.Exists(path)) return;
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    var list = Section.Split(line.Substring(tab + 1));
                    if (list.Count > 0) map[line.Substring(0, tab)] = list;
                }
            }
            catch { }
        }

        public List<Section> Get(string location)
        {
            List<Section> l;
            return location != null && map.TryGetValue(location, out l) ? l : null;
        }

        public List<Section> GetOrCreate(string location)
        {
            List<Section> l;
            if (!map.TryGetValue(location, out l)) { l = new List<Section>(); map[location] = l; }
            return l;
        }

        public void Merge(string location, List<Section> add)
        {
            var l = GetOrCreate(location);
            foreach (var s in add)
            {
                bool dup = l.Exists(x => Math.Abs(x.A - s.A) < 0.01 && Math.Abs(x.B - s.B) < 0.01);
                if (!dup) l.Add(s);
            }
            Dirty = true;
        }

        public void Save()
        {
            if (!Dirty) return;
            try
            {
                var sb = new StringBuilder();
                foreach (var kv in map)
                {
                    if (kv.Value.Count == 0 || kv.Key.IndexOf('\t') >= 0 || kv.Key.IndexOf('\n') >= 0) continue;
                    sb.Append(kv.Key).Append('\t').Append(Section.Join(kv.Value)).Append('\n');
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                Dirty = false;
            }
            catch { }
        }
    }
}
