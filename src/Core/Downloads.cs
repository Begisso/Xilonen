using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Xilonen
{
    /// Saves online tracks as local files (yt-dlp for service links, plain HTTP for direct streams).
    /// When a download finishes, every playlist entry with that link switches to the file (the link is kept in Track.Origin).
    sealed class Downloads
    {
        const int Parallel = 2;
        readonly Player player;
        readonly Control ui;
        readonly List<Job> queue = new List<Job>();
        int running;
        public event Action Changed;
        public event Action<string, bool> Notice;

        sealed class Job
        {
            public Track Track;
            public bool Video;
            public CancellationTokenSource Cts = new CancellationTokenSource();
        }

        public Downloads(Player p, Control uiControl) { player = p; ui = uiControl; }

        public string Folder
        {
            get
            {
                string d = player.Cfg.DownloadDir;
                if (string.IsNullOrWhiteSpace(d)) d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Xilonen");
                return d;
            }
        }

        public int Active { get { lock (queue) return queue.Count + running; } }

        static bool IsDirect(Track t)
        {
            if (t.Source == SourceKind.Stream || t.Source == SourceKind.Audius) return true;
            return t.Source == SourceKind.Archive && t.Location.IndexOf("/download/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public bool CanDownload(Track t) { return t != null && !t.IsLocal && !t.Downloading; }

        /// Queues a download. Returns false (with a notice) when it can't start, e.g. yt-dlp is missing.
        public bool Enqueue(Track t, bool video)
        {
            if (!CanDownload(t)) return false;
            if (t.Source == SourceKind.Archive && !IsDirect(t)) { Notice?.Invoke("Add the album to a playlist first, then download its tracks", true); return false; }
            if (!IsDirect(t) && !player.Tools.HasYtDlp) { Notice?.Invoke("Downloading from " + Sources.Name(t.Source) + " needs yt-dlp (Menu › Tools)", true); return false; }
            t.DlQueued = true;
            lock (queue) queue.Add(new Job { Track = t, Video = video && t.IsVideo });
            Changed?.Invoke();
            Pump();
            return true;
        }

        public void Cancel(Track t)
        {
            lock (queue)
            {
                foreach (var j in queue) if (j.Track == t) { queue.Remove(j); break; }
                foreach (var j in jobsRunning) if (j.Track == t) j.Cts.Cancel();
            }
            t.DlQueued = false;
            Changed?.Invoke();
        }

        readonly List<Job> jobsRunning = new List<Job>();

        void Pump()
        {
            while (true)
            {
                Job job;
                lock (queue)
                {
                    if (running >= Parallel || queue.Count == 0) return;
                    job = queue[0];
                    queue.RemoveAt(0);
                    running++;
                    jobsRunning.Add(job);
                }
                job.Track.DlQueued = false;
                job.Track.DlProgress = 0;
                var j = job;
                Task.Run(() => Run(j)).ContinueWith(task => OnUi(() =>
                {
                    lock (queue) { running--; jobsRunning.Remove(j); }
                    j.Track.DlProgress = -1;
                    if (task.IsFaulted || task.IsCanceled || j.Cts.IsCancellationRequested)
                    {
                        if (!j.Cts.IsCancellationRequested) Notice?.Invoke("Download failed (" + Fmt.Trunc(j.Track.DisplayTitle, 40) + "): " + Online.Short(task.Exception), true);
                    }
                    else Finish(j.Track, task.Result);
                    Changed?.Invoke();
                    Pump();
                }), TaskScheduler.Default);
            }
        }

        void OnUi(Action a)
        {
            if (ui.IsDisposed || !ui.IsHandleCreated) return;
            try { ui.BeginInvoke(a); } catch { }
        }

        /// The finished file replaces the link in every playlist (sections move along).
        void Finish(Track t, string path)
        {
            string old = t.Location;
            int changed = 0;
            foreach (var pl in player.Library.Lists)
                foreach (var x in pl.Items)
                    if (x == t || string.Equals(x.Location, old, StringComparison.Ordinal))
                    {
                        if (string.IsNullOrEmpty(x.Origin)) x.Origin = old;
                        x.Location = path;
                        x.Source = SourceKind.Local;
                        x.IsVideo = Media.IsVideoExt(Fs.Ext(path));
                        x.Error = null;
                        x.MetaLoaded = false;
                        pl.Dirty = true;
                        changed++;
                    }
            if (changed == 0) // e.g. a search result: the track object itself still learns its file
            {
                if (string.IsNullOrEmpty(t.Origin)) t.Origin = old;
                t.Location = path; t.Source = SourceKind.Local; t.MetaLoaded = false;
            }
            var secs = player.Sections.Get(old);
            if (secs != null) player.Sections.Merge(path, secs);
            foreach (var pl in player.Library.Lists) player.Meta.Enqueue(pl.Items);
            Notice?.Invoke("Downloaded: " + Fs.Name(path), false);
        }

        // ---------------------------------------------------------------- worker

        string Run(Job j)
        {
            Directory.CreateDirectory(Folder);
            var t = j.Track;
            var ct = j.Cts.Token;
            return IsDirect(t) ? RunHttp(t, ct) : RunYtDlp(t, j.Video, ct);
        }

        static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "") sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim().TrimEnd('.');
            return r.Length > 150 ? r.Substring(0, 150) : r.Length == 0 ? "download" : r;
        }

        string RunHttp(Track t, CancellationToken ct)
        {
            string ext = "";
            try { ext = Fs.Ext(new Uri(t.Location).AbsolutePath); } catch { ext = Fs.Ext(t.Location); }
            if (!Media.IsMediaExt(ext)) ext = ".mp3";
            string name = SafeName((string.IsNullOrEmpty(t.Artist) ? "" : t.Artist + " - ") + t.DisplayTitle) + ext;
            string path = Path.Combine(Folder, name);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(Folder, Fs.Stem(name) + " (" + i + ")" + ext);
            string tmp = path + ".part";
            try
            {
                Net.Download(t.Location, tmp, (done, total) => t.DlProgress = total > 0 ? Math.Min(0.99, done / (double)total) : 0.01, ct);
                File.Move(tmp, path);
            }
            catch { try { File.Delete(tmp); } catch { } throw; }
            return path;
        }

        /// The yt-dlp command line. The output template is yt-dlp syntax, not a Windows path yet: it contains '|' and
        /// other characters .NET's Path APIs reject ("Illegal characters in path"), so it is joined as plain text.
        /// plain = fallback attempt: an id-only file name and no tag/cover embedding.
        internal static List<string> YtDlpArgs(string folder, string url, bool video, bool ff, int maxH, bool plain)
        {
            string fmt = video
                ? (ff ? "bv*[height<=?" + maxH + "][vcodec^=avc1]+ba[ext=m4a]/bv*[height<=?" + maxH + "]+ba/b[height<=?" + maxH + "]/b" : "b[ext=mp4]/b")
                : (ff ? "ba[ext=m4a]/ba/b" : "ba[ext=m4a]/ba[ext=mp3]/b[ext=mp4]/ba/b");
            string name = plain ? "%(id)s.%(ext)s" : "%(artist,creator,uploader,channel|Unknown)s - %(track,title)s [%(id)s].%(ext)s";
            var a = Online.YtArgs();
            a.AddRange(new[] {
                "--no-playlist", "--newline", "--progress", "--windows-filenames", "--no-mtime", "--trim-filenames", "160",
                "--progress-template", "download:XPROG %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s",
                "--print", "video:XID %(id)s",
                "--print", "after_move:XFILE %(filepath)s",
                "-f", fmt,
                "-o", folder.TrimEnd('\\', '/') + "\\" + name
            });
            if (ff && !plain) { a.Add("--embed-metadata"); a.Add("--embed-thumbnail"); }
            if (ff && video) { a.Add("--merge-output-format"); a.Add("mp4"); }
            a.Add(url);
            return a;
        }

        /// Tries the nice file name with tags and cover first; if anything about that fails (odd characters, long names,
        /// a post-processing hiccup) it quietly retries once with a plain id-named file.
        string RunYtDlp(Track t, bool video, CancellationToken ct)
        {
            string url = Sources.IsUrl(t.Location) ? t.Location : t.Origin;
            try { return YtDlpOnce(t, url, video, false, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                t.DlProgress = 0;
                return YtDlpOnce(t, url, video, true, ct);
            }
        }

        string YtDlpOnce(Track t, string url, bool video, bool plain, CancellationToken ct)
        {
            var a = YtDlpArgs(Folder, url, video, player.Tools.HasFfmpeg, player.Cfg.VideoMaxHeight, plain);
            string file = null, id = null;
            var err = new StringBuilder();
            var psi = Proc.Info(player.Tools.YtDlp, a);
            int exit;
            using (var p = new Process { StartInfo = psi })
            {
                DataReceivedEventHandler onLine = (s, e) =>
                {
                    string line = e.Data;
                    if (string.IsNullOrEmpty(line)) return;
                    int i = line.IndexOf("XPROG ", StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        var parts = line.Substring(i + 6).Split(' ');
                        double done, total = 0;
                        if (parts.Length >= 3 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out done) &&
                            (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out total) || double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out total)) && total > 0)
                            t.DlProgress = Math.Min(0.99, done / total);
                        return;
                    }
                    i = line.IndexOf("XFILE ", StringComparison.Ordinal);
                    if (i >= 0) { file = line.Substring(i + 6).Trim(); return; }
                    i = line.IndexOf("XID ", StringComparison.Ordinal);
                    if (i >= 0) { id = line.Substring(i + 4).Trim(); return; }
                    lock (err) err.AppendLine(line);
                };
                p.OutputDataReceived += onLine;
                p.ErrorDataReceived += onLine;
                p.Start();
                ChildProcesses.Adopt(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                using (ct.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
                {
                    if (!p.WaitForExit(60 * 60 * 1000)) { try { p.Kill(); } catch { } throw new TimeoutException("Download timed out"); }
                    p.WaitForExit();
                }
                exit = p.ExitCode;
            }
            ct.ThrowIfCancellationRequested();
            // a finished file counts even if yt-dlp complained afterwards (e.g. while embedding the cover)
            if (file == null || !SafeExists(file)) file = FindById(id);
            if (file != null && SafeExists(file)) return file;
            string msg;
            lock (err) msg = Online.ExtractError(err.ToString());
            throw new IOException(msg.Length > 0 ? msg : "yt-dlp exit " + exit);
        }

        static bool SafeExists(string path) { try { return File.Exists(path); } catch { return false; } }

        /// The newest complete media file in the download folder whose name carries the video id.
        string FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            try
            {
                FileInfo best = null;
                foreach (var fi in new DirectoryInfo(Folder).EnumerateFiles())
                {
                    string n = fi.Name;
                    if (!(n.Contains("[" + id + "]") || n.StartsWith(id + ".", StringComparison.Ordinal))) continue;
                    if (!Media.IsMediaExt(Fs.Ext(n))) continue; // skips .part / .ytdl / .temp / thumbnails
                    if (best == null || fi.LastWriteTimeUtc > best.LastWriteTimeUtc) best = fi;
                }
                return best != null ? best.FullName : null;
            }
            catch { return null; }
        }
    }
}
