using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Aurelia;

namespace Xilonen
{
    enum MinimizeMode { Taskbar = 0, Tray = 1, MiniPlayer = 2 }
    enum RepeatMode { Off = 0, All = 1, One = 2 }

    /// Portable settings: Xilonen.ini next to the exe (falls back to %APPDATA%\Xilonen when that folder is read-only).
    /// The EQ sections ([Current], [Preset:...]) use exactly Aurelia's format, so presets can be copied between the two.
    sealed class Settings
    {
        public string FilePath = "", Dir = "";
        public bool IsFirstRun;

        // playback
        public double Volume = 0.8;
        public bool Muted, Shuffle;
        public RepeatMode Repeat = RepeatMode.All;
        public bool Gapless = true, Resume = true, SkipErrors = true;
        public string OutputDevice = "";            // "" = Windows default

        // EQ (Aurelia)
        public bool EqPower = true;
        public bool EqVisible;
        public int EqHeight = 300;
        public int AnalyzerMode = 3;
        public int DisplayRange = 12;
        public string PresetName = "";
        public EqState Eq = new EqState();
        public readonly SortedDictionary<string, EqState> Presets = new SortedDictionary<string, EqState>(StringComparer.OrdinalIgnoreCase);
        public bool AureliaImportDone;

        // window
        public MinimizeMode MinimizeTo = MinimizeMode.MiniPlayer;
        public bool CloseToTray, TrayIcon = true, MediaKeys = true, AlwaysOnTop;
        public int ViewMode;                        // 0 full, 1 compact
        public int WinX = int.MinValue, WinY = int.MinValue, WinW, WinH;
        public bool WinMax;
        public int MiniX = int.MinValue, MiniY = int.MinValue;
        public bool MiniTopmost = true, MiniAutoHide = true;
        public int SideWidth = 430, SideTab;

        // video
        public bool VideoEnabled = true;
        public int VideoMaxHeight = 1080, VideoFps = 0;       // fps 0 = the source's own rate (capped at 60)

        // search / online
        public string Proxy = "";
        public int ResultsPerSearch = 50;
        public string DownloadDir = "";              // "" = Music\Xilonen
        public bool DownloadVideo;                    // video tracks: keep the picture when downloading
        public int SearchSource;                    // index into SearchPanel sources
        public bool EverythingVideo, ArchiveLossless;
        public List<string> LibraryFolders = new List<string>();

        // session
        public int ActivePlaylist;
        public string PlaylistOrder = "";
        public string ResumePlaylist = "";
        public int ResumeIndex = -1;
        public double ResumePos;

        public string PlaylistDir { get { return Path.Combine(Dir, "Playlists"); } }
        public string ToolsDir { get { return Path.Combine(Dir, "tools"); } }
        public string CacheDir { get { return Path.Combine(Dir, "cache"); } }

        public static Settings Load()
        {
            var s = new Settings();
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string local = Path.Combine(Path.GetDirectoryName(exe), "Xilonen.ini");
            string roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Xilonen", "Xilonen.ini");
            if (File.Exists(local)) s.FilePath = local;
            else if (File.Exists(roaming)) s.FilePath = roaming;
            else
            {
                s.FilePath = CanWrite(Path.GetDirectoryName(local)) ? local : roaming;
                s.IsFirstRun = true;
            }
            return s.Finish();
        }

        /// Settings in an explicit folder (--data <dir>: separate profiles, tests).
        public static Settings LoadFrom(string dir)
        {
            var s = new Settings();
            Directory.CreateDirectory(dir);
            s.FilePath = Path.Combine(Path.GetFullPath(dir), "Xilonen.ini");
            s.IsFirstRun = !File.Exists(s.FilePath);
            return s.Finish();
        }

        Settings Finish()
        {
            Dir = Path.GetDirectoryName(FilePath);
            if (!IsFirstRun)
            {
                try { Parse(File.ReadAllLines(FilePath, Encoding.UTF8)); } catch { }
            }
            if (LibraryFolders.Count == 0)
            {
                string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                if (!string.IsNullOrEmpty(music)) LibraryFolders.Add(music);
            }
            return this;
        }

        static bool CanWrite(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, ".xilonen_probe_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- ini

        public static List<KeyValuePair<string, Dictionary<string, string>>> ParseIni(string[] lines)
        {
            var sections = new List<KeyValuePair<string, Dictionary<string, string>>>();
            Dictionary<string, string> cur = null;
            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections.Add(new KeyValuePair<string, Dictionary<string, string>>(line.Substring(1, line.Length - 2), cur));
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0 || cur == null) continue;
                cur[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return sections;
        }

        void Parse(string[] lines)
        {
            foreach (var sec in ParseIni(lines))
            {
                if (sec.Key == "Xilonen") ReadMain(sec.Value);
                else if (sec.Key == "Current") Eq = EqState.ReadFrom(sec.Value);
                else if (sec.Key.StartsWith("Preset:", StringComparison.Ordinal))
                {
                    string name = CleanName(sec.Key.Substring(7));
                    if (name.Length > 0) Presets[name] = EqState.ReadFrom(sec.Value);
                }
            }
        }

        /// Reads Aurelia.ini (or any ini in the same format) and returns its presets plus its current curve.
        public static Dictionary<string, EqState> ReadAureliaPresets(string path, out EqState current)
        {
            current = null;
            var result = new Dictionary<string, EqState>(StringComparer.OrdinalIgnoreCase);
            foreach (var sec in ParseIni(File.ReadAllLines(path, Encoding.UTF8)))
            {
                if (sec.Key == "Current") current = EqState.ReadFrom(sec.Value);
                else if (sec.Key.StartsWith("Preset:", StringComparison.Ordinal))
                {
                    string name = CleanName(sec.Key.Substring(7));
                    if (name.Length > 0) result[name] = EqState.ReadFrom(sec.Value);
                }
            }
            return result;
        }

        static string Str(Dictionary<string, string> d, string k, string def) { string v; return d.TryGetValue(k, out v) ? v : def; }
        static int Int(Dictionary<string, string> d, string k, int def) { return (int)Num.P(Str(d, k, null), def); }
        static bool Bool(Dictionary<string, string> d, string k, bool def) { string v = Str(d, k, null); return v == null ? def : v != "0"; }

        void ReadMain(Dictionary<string, string> d)
        {
            Volume = Num.Clamp(Num.P(Str(d, "Volume", "0.8"), 0.8), 0, 1);
            Muted = Bool(d, "Muted", false);
            Shuffle = Bool(d, "Shuffle", false);
            Repeat = (RepeatMode)Num.Clamp(Int(d, "Repeat", 1), 0, 2);
            Gapless = Bool(d, "Gapless", true);
            Resume = Bool(d, "Resume", true);
            SkipErrors = Bool(d, "SkipErrors", true);
            OutputDevice = Str(d, "OutputDevice", "");

            EqPower = Bool(d, "EqPower", true);
            EqVisible = Bool(d, "EqVisible", false);
            EqHeight = (int)Num.Clamp(Int(d, "EqHeight", 300), 180, 900);
            AnalyzerMode = (int)Num.Clamp(Int(d, "Analyzer", 3), 0, 3);
            DisplayRange = Int(d, "Range", 12);
            if (DisplayRange != 3 && DisplayRange != 6 && DisplayRange != 12 && DisplayRange != 24 && DisplayRange != 30) DisplayRange = 12;
            PresetName = Str(d, "Preset", "");
            AureliaImportDone = Bool(d, "AureliaImportDone", false);

            MinimizeTo = (MinimizeMode)Num.Clamp(Int(d, "MinimizeTo", 2), 0, 2);
            CloseToTray = Bool(d, "CloseToTray", false);
            TrayIcon = Bool(d, "TrayIcon", true);
            MediaKeys = Bool(d, "MediaKeys", true);
            AlwaysOnTop = Bool(d, "AlwaysOnTop", false);
            ViewMode = (int)Num.Clamp(Int(d, "ViewMode", 0), 0, 1);
            WinX = Int(d, "WindowX", int.MinValue); WinY = Int(d, "WindowY", int.MinValue);
            WinW = Int(d, "WindowW", 0); WinH = Int(d, "WindowH", 0);
            WinMax = Bool(d, "WindowMax", false);
            MiniX = Int(d, "MiniX", int.MinValue); MiniY = Int(d, "MiniY", int.MinValue);
            MiniTopmost = Bool(d, "MiniTopmost", true);
            MiniAutoHide = Bool(d, "MiniAutoHide", true);
            SideWidth = (int)Num.Clamp(Int(d, "SideWidth", 430), 260, 1400);
            SideTab = (int)Num.Clamp(Int(d, "SideTab", 0), 0, 2);

            VideoEnabled = Bool(d, "VideoEnabled", true);
            VideoMaxHeight = (int)Num.Clamp(Int(d, "VideoMaxHeight", 1080), 240, 2160);
            int fps = Int(d, "VideoFps", 0); VideoFps = fps <= 0 ? 0 : fps >= 50 ? 60 : 30;

            Proxy = Str(d, "Proxy", "");
            ResultsPerSearch = (int)Num.Clamp(Int(d, "ResultsPerSearch", 50), 5, 300);
            DownloadDir = Str(d, "DownloadDir", "");
            DownloadVideo = Bool(d, "DownloadVideo", false);
            SearchSource = Int(d, "SearchSource", 0);
            EverythingVideo = Bool(d, "EverythingVideo", false);
            ArchiveLossless = Bool(d, "ArchiveLossless", false);
            LibraryFolders = new List<string>();
            foreach (var p in Str(d, "LibraryFolders", "").Split('|')) if (p.Trim().Length > 0) LibraryFolders.Add(p.Trim());

            ActivePlaylist = Int(d, "ActivePlaylist", 0);
            PlaylistOrder = Str(d, "PlaylistOrder", "");
            ResumePlaylist = Str(d, "ResumePlaylist", "");
            ResumeIndex = Int(d, "ResumeIndex", -1);
            ResumePos = Num.P(Str(d, "ResumePos", "0"), 0);
        }

        public static string CleanName(string n)
        {
            if (n == null) return "";
            var sb = new StringBuilder();
            foreach (char c in n) if (c != '[' && c != ']' && c != '\r' && c != '\n' && c != '=') sb.Append(c);
            string r = sb.ToString().Trim();
            return r.Length > 60 ? r.Substring(0, 60) : r;
        }

        public void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("; Xilonen settings - portable. Delete this file to start fresh.");
            sb.AppendLine("[Xilonen]");
            Kv(sb, "Volume", Num.F(Volume));
            Kv(sb, "Muted", Muted);
            Kv(sb, "Shuffle", Shuffle);
            Kv(sb, "Repeat", ((int)Repeat).ToString(CultureInfo.InvariantCulture));
            Kv(sb, "Gapless", Gapless);
            Kv(sb, "Resume", Resume);
            Kv(sb, "SkipErrors", SkipErrors);
            Kv(sb, "OutputDevice", OutputDevice);
            Kv(sb, "EqPower", EqPower);
            Kv(sb, "EqVisible", EqVisible);
            Kv(sb, "EqHeight", EqHeight.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "Analyzer", AnalyzerMode.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "Range", DisplayRange.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "Preset", PresetName);
            Kv(sb, "AureliaImportDone", AureliaImportDone);
            Kv(sb, "MinimizeTo", ((int)MinimizeTo).ToString(CultureInfo.InvariantCulture));
            Kv(sb, "CloseToTray", CloseToTray);
            Kv(sb, "TrayIcon", TrayIcon);
            Kv(sb, "MediaKeys", MediaKeys);
            Kv(sb, "AlwaysOnTop", AlwaysOnTop);
            Kv(sb, "ViewMode", ViewMode.ToString(CultureInfo.InvariantCulture));
            if (WinX != int.MinValue)
            {
                Kv(sb, "WindowX", WinX.ToString(CultureInfo.InvariantCulture));
                Kv(sb, "WindowY", WinY.ToString(CultureInfo.InvariantCulture));
                Kv(sb, "WindowW", WinW.ToString(CultureInfo.InvariantCulture));
                Kv(sb, "WindowH", WinH.ToString(CultureInfo.InvariantCulture));
            }
            Kv(sb, "WindowMax", WinMax);
            if (MiniX != int.MinValue)
            {
                Kv(sb, "MiniX", MiniX.ToString(CultureInfo.InvariantCulture));
                Kv(sb, "MiniY", MiniY.ToString(CultureInfo.InvariantCulture));
            }
            Kv(sb, "MiniTopmost", MiniTopmost);
            Kv(sb, "MiniAutoHide", MiniAutoHide);
            Kv(sb, "SideWidth", SideWidth.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "SideTab", SideTab.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "VideoEnabled", VideoEnabled);
            Kv(sb, "VideoMaxHeight", VideoMaxHeight.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "VideoFps", VideoFps.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "Proxy", Proxy);
            Kv(sb, "ResultsPerSearch", ResultsPerSearch.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "DownloadDir", DownloadDir);
            Kv(sb, "DownloadVideo", DownloadVideo);
            Kv(sb, "SearchSource", SearchSource.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "EverythingVideo", EverythingVideo);
            Kv(sb, "ArchiveLossless", ArchiveLossless);
            Kv(sb, "LibraryFolders", string.Join("|", LibraryFolders));
            Kv(sb, "ActivePlaylist", ActivePlaylist.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "PlaylistOrder", PlaylistOrder);
            Kv(sb, "ResumePlaylist", ResumePlaylist);
            Kv(sb, "ResumeIndex", ResumeIndex.ToString(CultureInfo.InvariantCulture));
            Kv(sb, "ResumePos", Num.F(ResumePos));
            sb.AppendLine();
            WriteState(sb, "Current", Eq);
            foreach (var p in Presets) WriteState(sb, "Preset:" + p.Key, p.Value);

            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
                IsFirstRun = false;
            }
            catch { }
        }

        static void WriteState(StringBuilder sb, string section, EqState st)
        {
            sb.AppendLine("[" + section + "]");
            var d = new Dictionary<string, string>();
            st.WriteTo(d);
            Kv(sb, "OutputGain", d["OutputGain"]);
            Kv(sb, "Bands", d["Bands"]);
            for (int i = 0; i < st.Bands.Count; i++) Kv(sb, "Band" + (i + 1), d["Band" + (i + 1)]);
            sb.AppendLine();
        }

        static void Kv(StringBuilder sb, string k, bool v) { Kv(sb, k, v ? "1" : "0"); }
        static void Kv(StringBuilder sb, string k, string v)
        {
            sb.Append(k).Append('=').Append((v ?? "").Replace("\r", "").Replace("\n", "")).AppendLine();
        }
    }
}
