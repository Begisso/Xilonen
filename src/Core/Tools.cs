using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Xilonen
{
    /// HTTP helpers (TLS 1.2/1.3, optional proxy, gzip).
    static class Net
    {
        public static string Proxy = "";   // http://host:port (also handed to yt-dlp / ffmpeg)
        public const string BrowserUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/138.0 Safari/537.36";

        static Net()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;
        }

        public static void Init() { /* runs the static constructor */ }

        public static HttpWebRequest Request(string url, int timeoutMs = 20000)
        {
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.UserAgent = BrowserUA;
            r.Timeout = timeoutMs;
            r.ReadWriteTimeout = timeoutMs;
            r.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            r.Accept = "*/*";
            r.Headers["Accept-Language"] = "en-US,en;q=0.9";
            var p = HttpProxy();
            if (p != null) r.Proxy = p;
            return r;
        }

        static IWebProxy HttpProxy()
        {
            string p = (Proxy ?? "").Trim();
            if (p.Length == 0) return null;
            if (p.StartsWith("socks", StringComparison.OrdinalIgnoreCase)) return null; // not supported by .NET Framework; yt-dlp still gets it
            try { return new WebProxy(p.Contains("://") ? p : "http://" + p); } catch { return null; }
        }

        public static string GetString(string url, CancellationToken ct, string method = "GET", string body = null, string contentType = null,
                                       Dictionary<string, string> headers = null, int timeoutMs = 20000)
        {
            var r = Request(url, timeoutMs);
            r.Method = method;
            if (headers != null) foreach (var kv in headers) SetHeader(r, kv.Key, kv.Value);
            using (ct.Register(() => { try { r.Abort(); } catch { } }))
            {
                try
                {
                    if (body != null)
                    {
                        var bytes = Encoding.UTF8.GetBytes(body);
                        r.ContentType = contentType ?? "application/json";
                        r.ContentLength = bytes.Length;
                        using (var s = r.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                    }
                    using (var resp = (HttpWebResponse)r.GetResponse())
                    using (var s = resp.GetResponseStream())
                    using (var sr = new StreamReader(s, Encoding.UTF8))
                        return sr.ReadToEnd();
                }
                catch (WebException ex)
                {
                    ct.ThrowIfCancellationRequested();
                    var resp = ex.Response as HttpWebResponse;
                    if (resp != null) throw new WebException("HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription + " (" + new Uri(url).Host + ")", ex);
                    throw;
                }
            }
        }

        public static byte[] GetBytes(string url, int maxBytes, CancellationToken ct)
        {
            var r = Request(url, 15000);
            using (ct.Register(() => { try { r.Abort(); } catch { } }))
            using (var resp = r.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                var buf = new byte[32768];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > maxBytes) throw new InvalidDataException("Response too large");
                }
                return ms.ToArray();
            }
        }

        public static void Download(string url, string file, Action<long, long> progress, CancellationToken ct)
        {
            var r = Request(url, 30000);
            r.ReadWriteTimeout = 60000;
            using (ct.Register(() => { try { r.Abort(); } catch { } }))
            using (var resp = r.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write))
            {
                long total = resp.ContentLength, done = 0;
                var buf = new byte[1 << 16];
                int n, lastTick = 0;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    fs.Write(buf, 0, n);
                    done += n;
                    if (progress != null && Environment.TickCount - lastTick > 100) { lastTick = Environment.TickCount; progress(done, total); }
                }
                progress?.Invoke(done, total);
            }
        }

        static void SetHeader(HttpWebRequest r, string k, string v)
        {
            switch (k.ToLowerInvariant())
            {
                case "user-agent": r.UserAgent = v; break;
                case "accept": r.Accept = v; break;
                case "referer": r.Referer = v; break;
                case "content-type": r.ContentType = v; break;
                default: try { r.Headers[k] = v; } catch { } break;
            }
        }

        public static string UrlEncode(string s) { return Uri.EscapeDataString(s ?? ""); }
    }

    /// Child processes are put in a kill-on-close job, so ffmpeg / yt-dlp never outlive Xilonen (even after a crash).
    static class ChildProcesses
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct IoCounters { public ulong a, b, c, d, e, f; }

        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtendedLimits info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static IntPtr job;
        static readonly object gate = new object();

        public static void Adopt(Process p)
        {
            try
            {
                lock (gate)
                {
                    if (job == IntPtr.Zero)
                    {
                        job = CreateJobObject(IntPtr.Zero, null);
                        var info = new ExtendedLimits();
                        info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(typeof(ExtendedLimits)));
                    }
                }
                AssignProcessToJobObject(job, p.Handle);
            }
            catch { }
        }
    }

    static class Proc
    {
        /// Quotes one argument the way CommandLineToArgvW / the MSVC runtime parse it.
        public static string Quote(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            if (arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', backslashes); sb.Append(c); }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        public static string Join(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (var a in args) { if (sb.Length > 0) sb.Append(' '); sb.Append(Quote(a)); }
            return sb.ToString();
        }

        public static ProcessStartInfo Info(string exe, IEnumerable<string> args)
        {
            var psi = new ProcessStartInfo(exe, Join(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            string extra = Tools.Current?.SearchPathPrefix;
            if (!string.IsNullOrEmpty(extra)) psi.EnvironmentVariables["PATH"] = extra + ";" + (psi.EnvironmentVariables["PATH"] ?? "");
            return psi;
        }

        public sealed class Result { public int Exit; public string Out = "", Err = ""; }

        /// Runs a tool to completion (stdout/stderr read concurrently; killed on cancel or timeout).
        public static Result Run(string exe, IEnumerable<string> args, int timeoutMs, CancellationToken ct)
        {
            var psi = Info(exe, args);
            using (var p = new Process { StartInfo = psi })
            {
                p.Start();
                ChildProcesses.Adopt(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                using (ct.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
                {
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        throw new TimeoutException(Path.GetFileNameWithoutExtension(exe) + " timed out");
                    }
                    ct.ThrowIfCancellationRequested();
                    p.WaitForExit();
                    return new Result { Exit = p.ExitCode, Out = outTask.Result, Err = errTask.Result };
                }
            }
        }

        public static string LastLines(string s, int n = 3)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var lines = s.Replace("\r", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var keep = new List<string>();
            for (int i = lines.Length - 1; i >= 0 && keep.Count < n; i--)
                if (!lines[i].StartsWith("WARNING", StringComparison.Ordinal) || keep.Count == 0) keep.Insert(0, lines[i].Trim());
            return string.Join(" ", keep);
        }
    }

    /// Locates (and on request installs) the external helpers: yt-dlp for online sources,
    /// ffmpeg for formats Media Foundation can't decode + video, Deno for yt-dlp's YouTube JS challenges,
    /// and a portable Everything (voidtools) for drive search when no installed Everything is found.
    sealed class Tools
    {
        public static Tools Current;

        public readonly string Dir;
        public string YtDlp, Ffmpeg, Deno, Everything;
        public string SearchPathPrefix = "";

        public const string YtDlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_win.zip";
        public const string FfmpegUrl = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl-shared.zip";
        public const string DenoUrl = "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip";
        // voidtools has no "latest" link: the newest portable zip is read from the downloads page, else this known build is used.
        public const string EverythingPage = "https://www.voidtools.com/downloads/";
        public const string EverythingFallbackUrl = "https://www.voidtools.com/Everything-1.4.1.1032.x64.zip";

        public event Action Changed;

        public Tools(string dir) { Dir = dir; Current = this; Refresh(); }

        public bool HasYtDlp { get { return YtDlp != null; } }
        public bool HasFfmpeg { get { return Ffmpeg != null; } }

        public void Refresh()
        {
            YtDlp = FirstExisting(Path.Combine(Dir, "yt-dlp", "yt-dlp.exe"), Path.Combine(Dir, "yt-dlp.exe")) ?? OnPath("yt-dlp.exe");
            Ffmpeg = FirstExisting(Path.Combine(Dir, "ffmpeg", "ffmpeg.exe"), Path.Combine(Dir, "ffmpeg.exe")) ?? OnPath("ffmpeg.exe");
            Deno = FirstExisting(Path.Combine(Dir, "deno", "deno.exe"), Path.Combine(Dir, "deno.exe")) ?? OnPath("deno.exe");
            Everything = EverythingClient.FindInstall(); // an installed Everything first, then the portable one in tools\everything
            var dirs = new List<string>();
            if (Ffmpeg != null) dirs.Add(Path.GetDirectoryName(Ffmpeg));
            if (Deno != null && !dirs.Contains(Path.GetDirectoryName(Deno))) dirs.Add(Path.GetDirectoryName(Deno));
            SearchPathPrefix = string.Join(";", dirs);
            Changed?.Invoke();
        }

        static string FirstExisting(params string[] paths)
        {
            foreach (var p in paths) if (File.Exists(p)) return p;
            return null;
        }

        static string OnPath(string exe)
        {
            try
            {
                foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    if (d.Trim().Length == 0) continue;
                    string p = Path.Combine(d.Trim().Trim('"'), exe);
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            return null;
        }

        public enum Kind { YtDlp, Ffmpeg, Deno, Everything }
        public static readonly Kind[] All = { Kind.YtDlp, Kind.Ffmpeg, Kind.Deno, Kind.Everything };

        public static string Name(Kind k)
        {
            switch (k)
            {
                case Kind.YtDlp: return "yt-dlp";
                case Kind.Ffmpeg: return "ffmpeg";
                case Kind.Deno: return "Deno";
                default: return "Everything";
            }
        }

        public static string Describe(Kind k)
        {
            switch (k)
            {
                case Kind.YtDlp: return "yt-dlp (online search & streaming, ~24 MB)";
                case Kind.Ffmpeg: return "ffmpeg (Opus/Ogg/APE/... decoding and video, ~90 MB)";
                case Kind.Deno: return "Deno (lets yt-dlp solve YouTube's JavaScript checks, ~43 MB)";
                default: return "Everything (instant search of all your drives, ~2 MB)";
            }
        }

        public static string Source(Kind k) { return k == Kind.Everything ? "voidtools.com" : "GitHub"; }

        /// "yt-dlp, ffmpeg and Deno"
        public static string Names(IList<Kind> kinds)
        {
            var n = new List<string>();
            foreach (var k in kinds) n.Add(Name(k));
            return n.Count <= 1 ? string.Join("", n) : string.Join(", ", n.GetRange(0, n.Count - 1)) + " and " + n[n.Count - 1];
        }

        public string PathOf(Kind k)
        {
            switch (k)
            {
                case Kind.YtDlp: return YtDlp;
                case Kind.Ffmpeg: return Ffmpeg;
                case Kind.Deno: return Deno;
                default: return Everything;
            }
        }

        /// True when the copy in use lives in the tools folder, i.e. Xilonen installed it and may replace it.
        public bool IsOwn(Kind k)
        {
            string p = PathOf(k);
            return p != null && p.StartsWith(Path.GetFullPath(Dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// An installed Everything (setup.exe/msi, usually with its service) is the user's: Xilonen only uses it.
        public bool CanInstall(Kind k) { return k != Kind.Everything || Everything == null || IsOwn(k); }

        /// What "all tools" fetches: every missing tool, or, when none is missing, updates of the copies in the tools folder.
        public List<Kind> AllToInstall(out bool update)
        {
            var missing = new List<Kind>();
            foreach (var k in All) if (PathOf(k) == null) missing.Add(k);
            update = missing.Count == 0;
            if (!update) return missing;
            var own = new List<Kind>();
            foreach (var k in All) if (IsOwn(k)) own.Add(k);
            return own;
        }

        /// The newest stable portable x64 zip linked from voidtools' downloads page
        /// (not the Lite, language-specific, installer or alpha builds), or null.
        public static string ParseEverythingZip(string html)
        {
            Version best = null;
            string file = null;
            foreach (Match m in Regex.Matches(html ?? "", @"Everything-(\d+\.\d+\.\d+\.\d+)\.x64\.zip"))
            {
                Version v;
                if (Version.TryParse(m.Groups[1].Value, out v) && (best == null || v > best)) { best = v; file = m.Value; }
            }
            return file == null ? null : "https://www.voidtools.com/" + file;
        }

        static string EverythingUrl(CancellationToken ct)
        {
            try { return ParseEverythingZip(Net.GetString(EverythingPage, ct)) ?? EverythingFallbackUrl; }
            catch (OperationCanceledException) { throw; }
            catch { return EverythingFallbackUrl; }
        }

        /// Downloads and unpacks one tool into the tools folder. progress(text, fraction 0..1).
        public Task Install(Kind kind, Action<string, double> progress, CancellationToken ct)
        {
            return Task.Run(() => InstallNow(kind, progress, ct), ct);
        }

        /// Installs the tools one after another; progress gets the overall fraction.
        /// The result maps each tool that failed to the reason (empty = all ready).
        public Task<Dictionary<Kind, string>> InstallMany(IList<Kind> kinds, Action<string, double> progress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                var failed = new Dictionary<Kind, string>();
                for (int i = 0; i < kinds.Count; i++)
                {
                    int at = i;
                    string step = kinds.Count > 1 ? "(" + (i + 1) + "/" + kinds.Count + ")  " : "";
                    try { InstallNow(kinds[i], (text, frac) => progress?.Invoke(step + text, (at + frac) / kinds.Count), ct); }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested) throw;
                        failed[kinds[i]] = Online.Short(ex);
                    }
                }
                return failed;
            }, ct);
        }

        void InstallNow(Kind kind, Action<string, double> progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Dir);
            string name = Name(kind);
            string folder = kind == Kind.Everything ? "everything" : kind == Kind.Deno ? "deno" : name;
            string exeName = kind == Kind.Everything ? "Everything.exe" : folder + ".exe";
            string url;
            if (kind == Kind.Everything) { progress?.Invoke("Looking up the latest Everything...", 0); url = EverythingUrl(ct); }
            else url = kind == Kind.YtDlp ? YtDlpUrl : kind == Kind.Ffmpeg ? FfmpegUrl : DenoUrl;
            string zipPath = Path.Combine(Dir, folder + ".download.zip");
            try
            {
                Net.Download(url, zipPath, (done, total) =>
                    progress?.Invoke("Downloading " + name + "  " + Fmt.Size(done) + (total > 0 ? " / " + Fmt.Size(total) : ""), total > 0 ? done / (double)total : 0), ct);
                progress?.Invoke("Unpacking " + name + "...", 1);
                string target = Path.Combine(Dir, folder);
                string staging = target + ".new";
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    foreach (var e in zip.Entries)
                    {
                        if (e.FullName.EndsWith("/")) continue;
                        string rel;
                        if (kind == Kind.Ffmpeg)
                        {
                            int bin = e.FullName.IndexOf("/bin/", StringComparison.OrdinalIgnoreCase);
                            if (bin < 0) continue;
                            rel = e.FullName.Substring(bin + 5);
                            if (rel.Contains("/") || rel.Equals("ffplay.exe", StringComparison.OrdinalIgnoreCase)) continue;
                        }
                        else rel = e.FullName;
                        string dest = Path.GetFullPath(Path.Combine(staging, rel.Replace('/', '\\')));
                        if (!dest.StartsWith(Path.GetFullPath(staging) + "\\", StringComparison.OrdinalIgnoreCase)) continue; // zip-slip guard
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        e.ExtractToFile(dest, true);
                    }
                }
                if (!File.Exists(Path.Combine(staging, exeName))) throw new InvalidDataException(exeName + " not found in the download");
                if (kind == Kind.Everything && Directory.Exists(target))
                {
                    StopEverythingIn(target);
                    // keep its settings and index across updates
                    foreach (var keep in new[] { "Everything.ini", "Everything.db" })
                        try { if (File.Exists(Path.Combine(target, keep))) File.Copy(Path.Combine(target, keep), Path.Combine(staging, keep), true); } catch { }
                }
                if (Directory.Exists(target))
                {
                    string old = target + ".old";
                    if (Directory.Exists(old)) Directory.Delete(old, true);
                    try { MoveDir(target, old, ct); }
                    catch (Exception ex) when (kind == Kind.Everything && (ex is IOException || ex is UnauthorizedAccessException))
                    { throw new IOException("Everything in the tools folder is still running - exit it from its tray icon and try again"); }
                    try { Directory.Delete(old, true); } catch { }
                }
                MoveDir(staging, target, ct);
            }
            finally
            {
                try { File.Delete(zipPath); } catch { }
            }
            Refresh();
        }

        /// On-access antivirus scanners hold freshly unpacked exes open for a few seconds (ESET: ~5 s for yt-dlp's
        /// folder), and renaming the folder fails with "Access denied" meanwhile - so the swap retries for up to 30 s.
        static void MoveDir(string from, string to, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try { Directory.Move(from, to); return; }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && sw.ElapsedMilliseconds < 30000 && !ct.IsCancellationRequested)
                { Thread.Sleep(250); }
            }
        }

        /// A portable Everything keeps running after Xilonen exits (it is a search service, never a child process),
        /// so before its folder is replaced it is asked to exit through its own command line.
        static void StopEverythingIn(string folder)
        {
            string exe = Path.Combine(folder, "Everything.exe");
            if (!File.Exists(exe) || Process.GetProcessesByName("Everything").Length == 0) return;
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(exe, "-exit") { UseShellExecute = false, CreateNoWindow = true }))
                    p?.WaitForExit(5000);
            }
            catch { return; }
            for (int i = 0; i < 50 && EverythingClient.IsRunning; i++) Thread.Sleep(100);
            Thread.Sleep(300); // let it release Everything.db
        }

        public string YtDlpVersion()
        {
            if (YtDlp == null) return null;
            try
            {
                var r = Proc.Run(YtDlp, new[] { "--version" }, 30000, CancellationToken.None);
                return r.Out.Trim();
            }
            catch { return null; }
        }
    }
}
