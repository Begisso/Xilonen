using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    sealed class MainForm : Form
    {
        readonly Player player;
        readonly Settings cfg;
        readonly PlayerBar bar;
        readonly Panel body = new Panel { Dock = DockStyle.Fill };
        readonly PlaylistPanel playlists = new PlaylistPanel { Dock = DockStyle.Fill };
        readonly Panel side = new Panel { Dock = DockStyle.Right };
        readonly Grip sideGrip = new Grip { Dock = DockStyle.Right, Vertical = true };
        readonly TabStrip sideTabs = new TabStrip { Dock = DockStyle.Top };
        readonly Panel sideContent = new Panel { Dock = DockStyle.Fill };
        readonly Panel videoArea = new Panel { Dock = DockStyle.Top, Visible = false };
        readonly VideoPanel videoPanel;
        VideoSurface Video { get { return videoPanel.Surface; } }
        readonly Downloads downloads;
        readonly SearchPanel search;
        readonly SectionsPanel sections;
        EqPanel eq;
        readonly StatusBar status = new StatusBar { Dock = DockStyle.Bottom };
        readonly NotifyIcon tray = new NotifyIcon();
        readonly MiniPlayer mini;
        readonly TaskbarButtons taskbar = new TaskbarButtons();
        readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer(), logicTimer = new System.Windows.Forms.Timer(), videoResize = new System.Windows.Forms.Timer();
        Form fullscreen;
        Playlist active;
        Playlist transient;                  // "Listen" from search results
        bool exiting, everShown, compact, inMini, restoring;
        int fullHeight;
        int lastMeta = -1, saveTick, lastNoticeTick;
        string notice = "";
        bool noticeWarn;
        PlayState lastState = (PlayState)(-1);
        Size videoSize;

        public MainForm(Player p)
        {
            player = p;
            cfg = p.Cfg;
            Text = "Xilonen";
            Font = Theme.UI;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            KeyPreview = true;
            AllowDrop = true;
            Icon = SafeAppIcon();
            MinimumSize = new Size(Theme.S(620), Theme.S(200));
            StartPosition = FormStartPosition.Manual;
            var wa = Screen.PrimaryScreen.WorkingArea;
            var sz = new Size(Math.Min(wa.Width - 40, Theme.S(1240)), Math.Min(wa.Height - 40, Theme.S(800)));
            if (cfg.WinW > 300 && cfg.WinH > 150) sz = new Size(cfg.WinW, cfg.WinH);
            var loc = new Point(wa.X + (wa.Width - sz.Width) / 2, wa.Y + (wa.Height - sz.Height) / 2);
            if (cfg.WinX != int.MinValue)
            {
                var r = new Rectangle(cfg.WinX, cfg.WinY, sz.Width, sz.Height);
                foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(r)) { loc = r.Location; break; }
            }
            Bounds = new Rectangle(loc, sz);
            TopMost = cfg.AlwaysOnTop;

            bar = new PlayerBar(p) { Dock = DockStyle.Top };
            search = new SearchPanel(p) { Dock = DockStyle.Fill };
            sections = new SectionsPanel(p) { Dock = DockStyle.Fill, Visible = false };
            mini = new MiniPlayer(p);
            videoPanel = new VideoPanel(p) { Dock = DockStyle.Fill };
            downloads = new Downloads(p, this);

            // ---- layout
            videoArea.Controls.Add(videoPanel);
            sideContent.Controls.Add(search);
            sideContent.Controls.Add(sections);
            sideTabs.Tabs.AddRange(new[] { "Search", "Sections" });
            sideTabs.Selected = Math.Min(1, cfg.SideTab);
            side.Controls.Add(sideContent);
            side.Controls.Add(sideTabs);
            side.Controls.Add(videoArea);
            side.Width = Math.Min(cfg.SideWidth, Width / 2);
            sideGrip.Width = Theme.S(4);
            body.Controls.Add(playlists);
            body.Controls.Add(sideGrip);
            body.Controls.Add(side);
            Controls.Add(body);
            Controls.Add(status);
            Controls.Add(bar);

            WireUp();
            SelectSideTab(sideTabs.Selected);
        }

        static Icon SafeAppIcon()
        {
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { return XTheme.IconAt(32); }
        }

        void WireUp()
        {
            Video.Logo = XTheme.Logo;
            player.AttachSurface(Video);
            Video.FullscreenToggle += ToggleFullscreen;
            Video.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) VideoMenu(e.Location); };
            videoResize.Interval = 350;
            videoResize.Tick += delegate
            {
                videoResize.Stop();
                if (player.VideoActive && Video.ClientSize != videoSize) { videoSize = Video.ClientSize; player.RefreshVideo(); }
            };
            Video.Resize += delegate { videoResize.Stop(); videoResize.Start(); };
            videoPanel.Bar.FullscreenClick = ToggleFullscreen;

            // downloads (row buttons, menus)
            downloads.Changed += () => { playlists.List.Invalidate(); search.Results.Invalidate(); playlists.UpdateFooter(); };
            downloads.Notice += (s, warn) => Notify(s, warn);
            playlists.List.DownloadClicked += t => ToggleDownload(t, cfg.DownloadVideo);
            search.Download = t => ToggleDownload(t, cfg.DownloadVideo);

            sideTabs.SelectedChanged = SelectSideTab;
            sideGrip.Dragged = d => { side.Width = Math.Max(Theme.S(280), Math.Min(body.Width - Theme.S(300), side.Width - d)); cfg.SideWidth = side.Width; player.SettingsDirty = true; FitVideoArea(); };
            side.Resize += delegate { FitVideoArea(); };

            // player bar
            bar.MenuClick = () => ShowMainMenu(bar, bar.MenuAnchor);
            bar.CompactClick = () => SetCompact(!compact);
            bar.MiniClick = EnterMini;
            bar.EqClick = () => ToggleEq();
            bar.VideoClick = () => { cfg.VideoEnabled = !cfg.VideoEnabled; player.SettingsDirty = true; UpdateVideoArea(); bar.Sync(); Notify(cfg.VideoEnabled ? "Video window on" : "Video window off (audio only)", false); };
            bar.SaveSectionClick = SaveSection;
            bar.CoverClick = () => { if (player.Current != null) { SelectPlaylist(player.CurrentList); playlists.List.Reveal(player.Current); } };

            // playlists
            playlists.Tabs.SelectedChanged = i => SelectPlaylist(player.Library.Lists[i]);
            playlists.Tabs.AddClick = () => NewPlaylist();
            playlists.Tabs.DoubleClicked = i => RenamePlaylist(player.Library.Lists[i]);
            playlists.Tabs.MiddleClicked = i => ClosePlaylist(player.Library.Lists[i]);
            playlists.Tabs.TabMenu = (i, pt) => PlaylistMenu(player.Library.Lists[i], playlists.Tabs, pt);
            playlists.Tabs.MenuClick = pt => PlaylistMenu(active, playlists.Tabs, new Point(pt.X - Theme.S(200), pt.Y));
            var list = playlists.List;
            list.NowPlaying = () => player.Current;
            list.IsPaused = () => player.State == PlayState.Paused;
            list.Sections = player.Sections;
            list.Activate += t => { int i = active.Items.IndexOf(t); if (i >= 0) player.Play(active, i); };
            list.MenuRequested += pt => TrackMenu(pt);
            list.FilesDropped += (i, files) => AddPaths(active, i, files, false);
            list.TextDropped += (i, text) => AddText(active, i, text);
            list.TracksDropped += (i, tracks) => InsertTracks(active, i, tracks.ConvertAll(t => t.Clone()), false);
            list.Edited += () => { player.PlaylistEdited(active); playlists.UpdateFooter(); };

            // side panel
            search.ActivePlaylist = () => active;
            search.AddTracks = (tracks, play) => InsertTracks(active, active.Items.Count, tracks, play);
            search.Listen = tracks =>
            {
                transient = new Playlist { Name = "Search results", Id = "" };
                transient.Items.AddRange(tracks);
                player.Play(transient, 0);
            };
            search.InstallTool = k => InstallTool(k);
            sections.SaveClick = SaveSection;

            // status bar
            status.OutputClick = pt => OutputMenu(status, pt);

            // player events
            player.TrackChanged += OnTrackChanged;
            player.StateChanged += OnStateChanged;
            player.LoopChanged += () => { bar.Sync(); sections.Sync(); mini.Sync(); videoPanel.Bar.Sync(); playlists.List.Invalidate(); };
            player.Notice += s => Notify(s, true);
            player.PlayRequested += PlaySelection;
            player.Tools.Changed += () => BeginInvokeSafe(() => { UpdateVideoArea(); UpdateStatus(); });

            // tray
            tray.Icon = XTheme.IconAt(SystemInformation.SmallIconSize.Width);
            tray.Text = "Xilonen";
            tray.ContextMenuStrip = Theme.Menu();
            tray.ContextMenuStrip.Opening += (s, e) => BuildTrayMenu(tray.ContextMenuStrip);
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleFromTray(); };
            tray.Visible = cfg.TrayIcon;

            // mini player
            mini.RestoreClick = RestoreFromMini;
            mini.MenuClick = pt => MiniMenu(pt);

            // timers
            uiTimer.Interval = 33;
            uiTimer.Tick += delegate { UiTick(); };
            logicTimer.Interval = 125;
            logicTimer.Tick += delegate { LogicTick(); };
        }

        // ================================================================ startup / shutdown

        public void Start(string[] args)
        {
            var h = Handle;
            player.Attach(this);
            player.Library.Load();
            foreach (var pl in player.Library.Lists) player.Meta.Enqueue(pl.Items);
            RefreshTabs();
            int ai = Math.Max(0, Math.Min(player.Library.Lists.Count - 1, cfg.ActivePlaylist));
            SelectPlaylist(player.Library.Lists[ai]);
            if (cfg.EqVisible) ToggleEq(true);
            SetCompact(cfg.ViewMode == 1);
            if (cfg.WinMax) WindowState = FormWindowState.Maximized;
            logicTimer.Start();
            UpdateStatus();

            // first run: bring over Aurelia presets
            if (!cfg.AureliaImportDone)
            {
                cfg.AureliaImportDone = true;
                player.SettingsDirty = true;
                string ini = Player.FindAureliaIni();
                if (ini != null)
                {
                    try
                    {
                        int n = player.ImportAurelia(ini);
                        if (n > 0) Notify("Imported " + n + " EQ preset" + (n == 1 ? "" : "s") + " from your Aurelia settings", false);
                    }
                    catch { }
                }
            }

            bool hadArgs = args != null && args.Length > 0;
            if (hadArgs) OpenArgs(args);
            else if (cfg.Resume && cfg.ResumeIndex >= 0)
            {
                var pl = player.Library.ById(cfg.ResumePlaylist);
                if (pl != null && cfg.ResumeIndex < pl.Items.Count)
                {
                    SelectPlaylist(pl);
                    playlists.List.Reveal(pl.Items[cfg.ResumeIndex]);
                    player.Play(pl, cfg.ResumeIndex, cfg.ResumePos, paused: true); // cued, press Play to continue
                }
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            everShown = true;
            uiTimer.Start();
            if (eq != null && cfg.EqVisible) eq.View.SetActive(true); // was created while the form was still hidden
            UpdateVideoArea();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.DarkTitleBar(Handle);
            RegisterMediaKeys(cfg.MediaKeys);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing && cfg.CloseToTray)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnFormClosing(e);
            if (!e.Cancel) ExitApp();
        }

        public void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            uiTimer.Stop();
            logicTimer.Stop();
            RememberBounds();
            cfg.ActivePlaylist = Math.Max(0, player.Library.Lists.IndexOf(active));
            cfg.ViewMode = compact ? 1 : 0;
            if (fullscreen != null) ToggleFullscreen();
            eq?.View.SetActive(false);
            player.Shutdown();
            cfg.Save();
            RegisterMediaKeys(false);
            tray.Visible = false;
            tray.Dispose();
            mini.HideMini();
            Application.Exit();
        }

        // ================================================================ timers

        void UiTick()
        {
            if (!Visible || WindowState == FormWindowState.Minimized) return;
            bar.TickPosition();
            if (videoArea.Visible || fullscreen != null) videoPanel.Bar.Tick();
        }

        void ToggleDownload(Track t, bool video)
        {
            if (t == null) return;
            if (t.Downloading) { downloads.Cancel(t); Notify("Download cancelled", false); return; }
            if (downloads.Enqueue(t, video)) Notify("Downloading \"" + Fmt.Trunc(t.DisplayTitle, 50) + "\" to " + downloads.Folder, false);
        }

        void LogicTick()
        {
            player.Tick();
            if (player.State != lastState) OnStateChanged();
            // the 30 fps position timer only runs while something moves on screen
            bool animate = everShown && Visible && WindowState != FormWindowState.Minimized && (player.State == PlayState.Playing || bar.Seek.Dragging);
            if (uiTimer.Enabled != animate) { uiTimer.Enabled = animate; if (!animate) bar.TickPosition(); }
            // taskbar progress
            double d = player.Duration;
            int tbState = player.State == PlayState.Playing ? 2 : player.State == PlayState.Paused ? 8 : 0;
            if (tbState != 0 && d > 0) taskbar.SetProgress(player.Position / d, tbState); else taskbar.SetProgress(0, 0);
            if (downloads.Active > 0) { playlists.List.Invalidate(); search.Results.Invalidate(); } // progress %
            // tags read in the background
            int m = player.Meta.LoadedCount;
            if (m != lastMeta)
            {
                lastMeta = m;
                playlists.List.Invalidate();
                playlists.UpdateFooter();
                foreach (var pl in player.Library.Lists) if (pl.Items.Exists(t => t.MetaLoaded)) pl.Dirty = true;
                if (player.Current != null) bar.Invalidate();
            }
            // autosave every ~4 s
            if (++saveTick >= 32)
            {
                saveTick = 0;
                player.Library.SaveDirty();
                player.Sections.Save();
                if (player.SettingsDirty) { player.SettingsDirty = false; RememberBounds(); cfg.Save(); }
                UpdateStatus();
            }
            if (notice.Length > 0 && Environment.TickCount - lastNoticeTick > 9000) { notice = ""; UpdateStatus(); }
        }

        // ================================================================ player events

        void OnTrackChanged()
        {
            var t = player.Current;
            Text = t != null ? t.Line + "  ·  Xilonen" : "Xilonen";
            tray.Text = Fmt.Trunc(t != null ? "Xilonen - " + t.Line : "Xilonen", 63);
            bar.Sync();
            sections.Sync();
            mini.Sync();
            videoPanel.Bar.Sync();
            playlists.List.Invalidate();
            UpdateVideoArea();
            UpdateStatus();
            LoadCover(t);
        }

        void OnStateChanged()
        {
            lastState = player.State;
            bar.Sync();
            mini.Sync();
            videoPanel.Bar.Sync();
            taskbar.SetPlaying(player.ShowsPause);
            playlists.List.Invalidate();
            UpdateStatus();
            if (player.State == PlayState.Stopped) bar.TickPosition();
        }

        int coverGen;

        void LoadCover(Track t)
        {
            int gen = ++coverGen;
            if (t == null) { SetCover(null); return; }
            if (t.IsLocal)
            {
                string path = t.Location;
                var th = new Thread(() =>
                {
                    Bitmap b = null;
                    try { b = Tags.LocalCover(path, 256); } catch { }
                    BeginInvokeSafe(() => { if (gen == coverGen) SetCover(b); else b?.Dispose(); });
                }) { IsBackground = true };
                th.SetApartmentState(ApartmentState.STA);
                th.Start();
            }
            else if (!string.IsNullOrEmpty(t.Thumb))
            {
                string url = t.Thumb;
                Task.Run(() =>
                {
                    Bitmap b = null;
                    try { b = Tags.FromBytes(Net.GetBytes(url, 4 << 20, CancellationToken.None)); } catch { }
                    BeginInvokeSafe(() => { if (gen == coverGen) SetCover(b); else b?.Dispose(); });
                });
            }
            else SetCover(null);
        }

        void SetCover(Bitmap b)
        {
            mini.Cover = b;
            bar.SetCover(b);
            mini.CoverChanged();
        }

        void BeginInvokeSafe(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch { }
        }

        public void Notify(string text, bool warn)
        {
            notice = text ?? "";
            noticeWarn = warn;
            lastNoticeTick = Environment.TickCount;
            UpdateStatus();
        }

        void UpdateStatus()
        {
            string left;
            bool warn = false;
            if (notice.Length > 0) { left = notice; warn = noticeWarn; }
            else
            {
                var t = player.Current;
                string state = player.State == PlayState.Playing ? (player.Engine.Buffering ? "Buffering" : "Playing") : player.State == PlayState.Paused ? "Paused" :
                               player.State == PlayState.Loading ? "Opening" : "Stopped";
                left = state;
                if (t != null && player.State != PlayState.Stopped)
                {
                    string info = player.Engine.HeardInfo;
                    if (!string.IsNullOrEmpty(info)) left += "  ·  " + info;
                    if (player.Engine.SampleRate > 0) left += "  →  " + (player.Engine.SampleRate / 1000.0).ToString("0.#") + " kHz";
                    if (!t.IsLocal && player.CurrentToken?.Media != null && player.CurrentToken.Media.Format.Length > 0) left += "  ·  " + Sources.Name(t.Source) + " " + player.CurrentToken.Media.Format.Trim();
                    if (player.VideoActive) left += "  ·  video " + player.VideoInfo;
                    if (downloads.Active > 0) left += "  ·  " + downloads.Active + " download" + (downloads.Active == 1 ? "" : "s");
                }
                if (!cfg.EqPower) left += "  ·  EQ bypassed";
                if (Player.AureliaRunning && cfg.EqPower && string.IsNullOrEmpty(cfg.OutputDevice)) left += "  ·  Aurelia (system-wide) is also running";
            }
            var tools = new List<string>();
            if (!player.Tools.HasYtDlp) tools.Add("no yt-dlp");
            if (!player.Tools.HasFfmpeg) tools.Add("no ffmpeg");
            status.Left_ = left;
            status.Warn = warn;
            status.Right_ = tools.Count > 0 ? string.Join(", ", tools) + " (Menu › Tools)" : "";
            status.SetDevice(string.IsNullOrEmpty(player.Engine.DeviceName) ? "Default output" : player.Engine.DeviceName);
            status.Invalidate();
        }

        // ================================================================ playlists

        void RefreshTabs()
        {
            playlists.Tabs.Tabs.Clear();
            foreach (var pl in player.Library.Lists) playlists.Tabs.Tabs.Add(pl.Name);
            playlists.Tabs.Selected = Math.Max(0, player.Library.Lists.IndexOf(active));
            playlists.Tabs.Changed();
        }

        void SelectPlaylist(Playlist pl)
        {
            if (pl == null) return;
            active = pl;
            playlists.List.List = pl;
            playlists.FilterBox.Text = "";
            playlists.Tabs.Selected = player.Library.Lists.IndexOf(pl);
            playlists.Tabs.Invalidate();
            playlists.UpdateFooter();
            cfg.ActivePlaylist = Math.Max(0, playlists.Tabs.Selected);
        }

        Playlist NewPlaylist(string name = null)
        {
            var pl = player.Library.New(name ?? "Playlist " + (player.Library.Lists.Count + 1));
            player.Library.Lists.Add(pl);
            RefreshTabs();
            SelectPlaylist(pl);
            return pl;
        }

        void RenamePlaylist(Playlist pl)
        {
            string n = InputBox.Ask(this, "Rename playlist", "Name:", pl.Name);
            if (string.IsNullOrWhiteSpace(n)) return;
            pl.Name = n.Trim();
            pl.Dirty = true;
            RefreshTabs();
        }

        void ClosePlaylist(Playlist pl)
        {
            if (pl.Items.Count > 0 &&
                MessageBox.Show(this, "Delete the playlist \"" + pl.Name + "\" (" + pl.Items.Count + " tracks)?\nSave it as Excel first if you want to keep it.", "Xilonen",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            int i = player.Library.Lists.IndexOf(pl);
            player.Library.Remove(pl);
            if (player.Library.Lists.Count == 0) player.Library.Lists.Add(player.Library.New("Default"));
            RefreshTabs();
            SelectPlaylist(player.Library.Lists[Math.Max(0, Math.Min(i, player.Library.Lists.Count - 1))]);
        }

        void InsertTracks(Playlist pl, int index, List<Track> tracks, bool play)
        {
            if (tracks.Count == 0) return;
            if (pl == null || pl == transient || !player.Library.Lists.Contains(pl)) pl = active;
            index = Math.Max(0, Math.Min(pl.Items.Count, index));
            foreach (var x in pl.Items) x.Sel = false;
            pl.Items.InsertRange(index, tracks);
            player.PlaylistEdited(pl);
            if (pl == active)
            {
                playlists.List.RebuildView();
                playlists.List.SelectItems(tracks);
                playlists.UpdateFooter();
            }
            if (play) player.Play(pl, index);
            Notify("Added " + tracks.Count + " track" + (tracks.Count == 1 ? "" : "s") + " to " + pl.Name, false);
        }

        /// Files, folders and playlist files (Excel, M3U) -> tracks (folders are walked in the background).
        void AddPaths(Playlist pl, int index, IEnumerable<string> paths, bool play)
        {
            var list = new List<string>(paths);
            var importLists = list.Where(p => File.Exists(p) && Media.IsPlaylistExt(Path.GetExtension(p))).ToList();
            foreach (var f in importLists) ImportFile(f, true);
            list.RemoveAll(importLists.Contains);
            if (list.Count == 0) return;
            Task.Run(() =>
            {
                var tracks = new List<Track>();
                foreach (var p in list)
                {
                    if (Sources.IsUrl(p)) { tracks.Add(Track.FromUrl(p)); continue; }
                    if (Directory.Exists(p))
                    {
                        var files = new List<string>();
                        try { files.AddRange(Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(f => Media.IsMediaExt(Path.GetExtension(f)))); } catch { }
                        files.Sort(new NaturalComparer());
                        foreach (var f in files) tracks.Add(Track.FromPath(f));
                    }
                    else if (File.Exists(p) && Media.IsMediaExt(Path.GetExtension(p))) tracks.Add(Track.FromPath(p));
                }
                return tracks;
            }).ContinueWith(t => BeginInvokeSafe(() =>
            {
                if (t.Result.Count == 0) { Notify("No playable files found", true); return; }
                InsertTracks(pl, index, t.Result, play);
            }), TaskScheduler.Default);
        }

        void AddText(Playlist pl, int index, string text)
        {
            var urls = new List<string>();
            var paths = new List<string>();
            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                string s = raw.Trim().Trim('"');
                if (s.Length == 0) continue;
                if (Sources.IsUrl(s)) urls.Add(s);
                else if (File.Exists(s) || Directory.Exists(s)) paths.Add(s);
            }
            if (paths.Count > 0) AddPaths(pl, index, paths, false);
            if (urls.Count == 1 && !Sources.LooksLikeDirectMedia(urls[0])) { search.AddLink(urls[0]); return; } // may be a playlist/album
            if (urls.Count > 0) InsertTracks(pl, index, urls.ConvertAll(u => { var t = Track.FromUrl(u); t.MetaLoaded = true; return t; }), false);
        }

        void PasteIntoPlaylist()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var files = new List<string>();
                    foreach (string f in Clipboard.GetFileDropList()) files.Add(f);
                    AddPaths(active, playlists.List.InsertIndex, files, false);
                }
                else if (Clipboard.ContainsText()) AddText(active, playlists.List.InsertIndex, Clipboard.GetText());
            }
            catch { }
        }

        void OpenFiles()
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "Add music",
                Multiselect = true,
                Filter = "Media and playlists|" + string.Join(";", Media.AudioExts.Concat(Media.VideoExts).Select(x => "*" + x)) + ";*.xlsx;*.m3u;*.m3u8;*.pls|Excel playlist (*.xlsx)|*.xlsx|All files|*.*"
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(active, active.Items.Count, dlg.FileNames, false);
            }
        }

        void AddFolder()
        {
            using (var dlg = new FolderBrowserDialog { Description = "Add a folder (and its subfolders) to the playlist", ShowNewFolderButton = false })
                if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(active, active.Items.Count, new[] { dlg.SelectedPath }, false);
        }

        void ImportDialog()
        {
            using (var dlg = new OpenFileDialog { Title = "Import playlist", Multiselect = true, Filter = "Playlists (*.xlsx;*.m3u;*.m3u8;*.pls)|*.xlsx;*.m3u;*.m3u8;*.pls|All files|*.*" })
                if (dlg.ShowDialog(this) == DialogResult.OK) foreach (var f in dlg.FileNames) ImportFile(f, true);
        }

        void ImportFile(string path, bool select)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                List<Playlist> lists;
                if (ext == ".xlsx") lists = PlaylistIO.LoadXlsx(path, player.Sections);
                else if (ext == ".xpl") lists = new List<Playlist> { PlaylistIO.LoadXpl(path) };
                else lists = new List<Playlist> { PlaylistIO.LoadM3u(path) };
                if (lists.Count == 0 || lists.All(l => l.Items.Count == 0)) { Notify("No tracks found in " + Path.GetFileName(path), true); return; }
                Playlist last = null;
                foreach (var src in lists)
                {
                    if (src.Items.Count == 0) continue;
                    string name = lists.Count == 1 && ext == ".xlsx" && (src.Name == "Sheet1" || src.Name == "Лист1") ? Path.GetFileNameWithoutExtension(path) : src.Name;
                    var pl = player.Library.New(name);
                    pl.Items.AddRange(src.Items);
                    player.Library.Lists.Add(pl);
                    player.PlaylistEdited(pl);
                    last = pl;
                }
                RefreshTabs();
                if (select && last != null) SelectPlaylist(last);
                int total = lists.Sum(l => l.Items.Count);
                Notify("Imported " + total + " tracks from " + Path.GetFileName(path) + (lists.Count > 1 ? " (" + lists.Count + " sheets)" : ""), false);
            }
            catch (Exception ex) { Notify("Import failed: " + ex.Message, true); }
        }

        void SaveExcel(IList<Playlist> lists, string suggested)
        {
            using (var dlg = new SaveFileDialog { Title = "Save playlist as Excel", Filter = "Excel workbook (*.xlsx)|*.xlsx", FileName = MakeFileName(suggested) + ".xlsx" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    PlaylistIO.SaveXlsx(dlg.FileName, lists, player.Sections);
                    Notify("Saved " + lists.Sum(l => l.Items.Count) + " tracks to " + Path.GetFileName(dlg.FileName), false);
                }
                catch (Exception ex) { MessageBox.Show(this, "Couldn't save:\n" + ex.Message, "Xilonen", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        void SaveM3u(Playlist pl)
        {
            using (var dlg = new SaveFileDialog { Title = "Export playlist", Filter = "M3U8 playlist (*.m3u8)|*.m3u8", FileName = MakeFileName(pl.Name) + ".m3u8" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try { PlaylistIO.SaveM3u(pl, dlg.FileName); Notify("Exported " + pl.Items.Count + " tracks", false); }
                catch (Exception ex) { Notify("Export failed: " + ex.Message, true); }
            }
        }

        static string MakeFileName(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Trim().Length > 0 ? s.Trim() : "playlist";
        }

        void PlaySelection()
        {
            var t = playlists.List.FocusedTrack ?? (active.Items.Count > 0 ? active.Items[0] : null);
            if (t == null) return;
            player.Play(active, active.Items.IndexOf(t));
        }

        public void OpenArgs(string[] args)
        {
            var paths = args.Where(a => !a.StartsWith("--")).ToList();
            if (paths.Count == 0) return;
            AddPaths(active, active.Items.Count, paths, true);
            ShowFromTray();
        }

        // ================================================================ menus

        void ShowMainMenu(Control owner, Point at)
        {
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item("Open files...\tCtrl+O", delegate { OpenFiles(); }));
            m.Items.Add(Theme.Item("Add folder...", delegate { AddFolder(); }));
            m.Items.Add(Theme.Item("Add link...\tCtrl+L", delegate { search.AddLink(null); }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Import playlist (Excel / M3U)...\tCtrl+I", delegate { ImportDialog(); }));
            m.Items.Add(Theme.Item("Save playlist as Excel...\tCtrl+S", delegate { SaveExcel(new[] { active }, active.Name); }));
            m.Items.Add(Theme.Item("Save all playlists to one Excel file...", delegate { SaveExcel(player.Library.Lists, "Xilonen playlists"); }));
            m.Items.Add(Theme.Item("New playlist\tCtrl+T", delegate { NewPlaylist(); }));
            m.Items.Add(new ToolStripSeparator());

            var view = XTheme.Sub("View");
            view.DropDownItems.Add(XTheme.Check("Compact (player only)\tCtrl+K", compact, delegate { SetCompact(!compact); }));
            view.DropDownItems.Add(Theme.Item("Mini player\tCtrl+M", delegate { EnterMini(); }));
            view.DropDownItems.Add(XTheme.Check("Aurelia EQ\tE", eq != null && eq.Visible, delegate { ToggleEq(); }));
            view.DropDownItems.Add(XTheme.Check("Always on top", cfg.AlwaysOnTop, delegate { cfg.AlwaysOnTop = !cfg.AlwaysOnTop; TopMost = cfg.AlwaysOnTop; player.SettingsDirty = true; }));
            m.Items.Add(view);

            var pb = XTheme.Sub("Playback");
            pb.DropDownItems.Add(XTheme.Check("Gapless (pre-buffer the next track)", cfg.Gapless, delegate { cfg.Gapless = !cfg.Gapless; player.SettingsDirty = true; }));
            pb.DropDownItems.Add(XTheme.Check("Resume last track on start", cfg.Resume, delegate { cfg.Resume = !cfg.Resume; player.SettingsDirty = true; }));
            pb.DropDownItems.Add(XTheme.Check("Skip tracks that can't be played", cfg.SkipErrors, delegate { cfg.SkipErrors = !cfg.SkipErrors; player.SettingsDirty = true; }));
            var outSub = XTheme.Sub("Output device");
            AddOutputItems(outSub.DropDownItems);
            pb.DropDownItems.Add(outSub);
            m.Items.Add(pb);

            var vid = XTheme.Sub("Video");
            vid.DropDownItems.Add(XTheme.Check("Embedded video window\tV", cfg.VideoEnabled, delegate { cfg.VideoEnabled = !cfg.VideoEnabled; player.SettingsDirty = true; UpdateVideoArea(); bar.Sync(); }));
            var q = XTheme.Sub("Online video quality (max)");
            foreach (int hgt in new[] { 480, 720, 1080, 1440, 2160 })
            {
                int hh = hgt;
                q.DropDownItems.Add(XTheme.Check(hgt == 2160 ? "2160p (4K)" : hgt + "p", cfg.VideoMaxHeight == hgt, delegate
                {
                    cfg.VideoMaxHeight = hh; player.SettingsDirty = true;
                    if (player.Current != null) Online.Forget(player.Current);
                    player.RefreshVideo();
                }));
            }
            vid.DropDownItems.Add(q);
            var fr = XTheme.Sub("Frame rate");
            foreach (int f in new[] { 0, 30, 60 })
            {
                int ff = f;
                fr.DropDownItems.Add(XTheme.Check(f == 0 ? "Same as the video (up to 60)" : "Up to " + f + " fps", cfg.VideoFps == f, delegate { cfg.VideoFps = ff; player.SettingsDirty = true; player.RefreshVideo(); }));
            }
            vid.DropDownItems.Add(fr);
            vid.DropDownItems.Add(Theme.Item("Full screen\tF11 / double-click", delegate { ToggleFullscreen(); }));
            m.Items.Add(vid);

            var win = XTheme.Sub("Window");
            var minTo = XTheme.Sub("Minimize to");
            string[] modes = { "Taskbar", "Tray", "Mini player (AIMP style)" };
            for (int i = 0; i < 3; i++)
            {
                var mm = (MinimizeMode)i;
                minTo.DropDownItems.Add(XTheme.Check(modes[i], cfg.MinimizeTo == mm, delegate { cfg.MinimizeTo = mm; player.SettingsDirty = true; }));
            }
            win.DropDownItems.Add(minTo);
            win.DropDownItems.Add(XTheme.Check("Close button hides to tray", cfg.CloseToTray, delegate { cfg.CloseToTray = !cfg.CloseToTray; if (cfg.CloseToTray) { cfg.TrayIcon = true; tray.Visible = true; } player.SettingsDirty = true; }));
            win.DropDownItems.Add(XTheme.Check("Tray icon", cfg.TrayIcon, delegate { cfg.TrayIcon = !cfg.TrayIcon; tray.Visible = cfg.TrayIcon; player.SettingsDirty = true; }));
            win.DropDownItems.Add(XTheme.Check("Mini player always on top", cfg.MiniTopmost, delegate { cfg.MiniTopmost = !cfg.MiniTopmost; mini.TopMost = cfg.MiniTopmost; player.SettingsDirty = true; }));
            win.DropDownItems.Add(XTheme.Check("Mini player hides when docked to the top edge", cfg.MiniAutoHide, delegate { cfg.MiniAutoHide = !cfg.MiniAutoHide; player.SettingsDirty = true; }));
            win.DropDownItems.Add(XTheme.Check("Global media keys", cfg.MediaKeys, delegate { cfg.MediaKeys = !cfg.MediaKeys; RegisterMediaKeys(cfg.MediaKeys); player.SettingsDirty = true; }));
            m.Items.Add(win);

            var online = XTheme.Sub("Online");
            online.DropDownItems.Add(Theme.Item("Proxy" + (cfg.Proxy.Length > 0 ? " (" + cfg.Proxy + ")" : "") + "...", delegate
            {
                string v = InputBox.Ask(this, "Proxy", "Proxy for online search and streaming, e.g. http://127.0.0.1:8080 or socks5://127.0.0.1:1080 (empty = none):", cfg.Proxy);
                if (v == null) return;
                cfg.Proxy = v.Trim(); Net.Proxy = cfg.Proxy; player.SettingsDirty = true;
            }));
            var per = XTheme.Sub("Results per search");
            foreach (int n in new[] { 25, 50, 100, 200 })
            {
                int nn = n;
                per.DropDownItems.Add(XTheme.Check(n.ToString(), cfg.ResultsPerSearch == n, delegate { cfg.ResultsPerSearch = nn; player.SettingsDirty = true; }));
            }
            online.DropDownItems.Add(per);
            online.DropDownItems.Add(XTheme.Check("Internet Archive: prefer lossless files", cfg.ArchiveLossless, delegate { cfg.ArchiveLossless = !cfg.ArchiveLossless; player.SettingsDirty = true; }));
            online.DropDownItems.Add(new ToolStripSeparator());
            online.DropDownItems.Add(Theme.Item("Download folder: " + Fmt.Trunc(downloads.Folder, 60) + "...", delegate
            {
                using (var dlg = new FolderBrowserDialog { Description = "Where downloaded tracks are saved", SelectedPath = downloads.Folder })
                    if (dlg.ShowDialog(this) == DialogResult.OK) { cfg.DownloadDir = dlg.SelectedPath; player.SettingsDirty = true; }
            }));
            online.DropDownItems.Add(XTheme.Check("Download video tracks with their picture", cfg.DownloadVideo, delegate { cfg.DownloadVideo = !cfg.DownloadVideo; player.SettingsDirty = true; }));
            online.DropDownItems.Add(Theme.Item("Open download folder", delegate { try { Directory.CreateDirectory(downloads.Folder); Process.Start("explorer.exe", "\"" + downloads.Folder + "\""); } catch { } }));
            m.Items.Add(online);

            var libf = XTheme.Sub("Library folders (search without Everything)");
            foreach (var f in cfg.LibraryFolders)
            {
                string ff = f;
                var it = XTheme.Sub(f);
                it.DropDownItems.Add(Theme.Item("Remove", delegate { cfg.LibraryFolders.Remove(ff); player.SettingsDirty = true; search.RescanLibrary(); }));
                libf.DropDownItems.Add(it);
            }
            libf.DropDownItems.Add(new ToolStripSeparator());
            libf.DropDownItems.Add(Theme.Item("Add folder...", delegate
            {
                using (var dlg = new FolderBrowserDialog { Description = "Folder to include in local search" })
                    if (dlg.ShowDialog(this) == DialogResult.OK && !cfg.LibraryFolders.Contains(dlg.SelectedPath)) { cfg.LibraryFolders.Add(dlg.SelectedPath); player.SettingsDirty = true; search.RescanLibrary(); }
            }));
            libf.DropDownItems.Add(Theme.Item("Rescan", delegate { search.RescanLibrary(); }));
            m.Items.Add(libf);

            var tools = XTheme.Sub("Tools");
            var tl = player.Tools;
            bool updateAll;
            var all = tl.AllToInstall(out updateAll);
            if (all.Count > 0)
            {
                tools.DropDownItems.Add(Theme.Item((updateAll ? "Update all tools (" : "Install all missing tools (") + Tools.Names(all) + ")", delegate { InstallAllTools(); }));
                tools.DropDownItems.Add(new ToolStripSeparator());
            }
            tools.DropDownItems.Add(Theme.Item(tl.HasYtDlp ? "Update yt-dlp" : "Install yt-dlp (online search & streaming)", delegate { InstallTool(Tools.Kind.YtDlp); }));
            tools.DropDownItems.Add(Theme.Item(tl.HasFfmpeg ? "Reinstall ffmpeg" : "Install ffmpeg (Opus/Ogg/APE..., video)", delegate { InstallTool(Tools.Kind.Ffmpeg); }));
            tools.DropDownItems.Add(Theme.Item(tl.Deno != null ? "Reinstall Deno" : "Install Deno (YouTube JavaScript checks)", delegate { InstallTool(Tools.Kind.Deno); }));
            if (tl.CanInstall(Tools.Kind.Everything))
                tools.DropDownItems.Add(Theme.Item(tl.Everything != null ? "Update Everything" : "Install Everything (instant search of all drives)", delegate { InstallTool(Tools.Kind.Everything); }));
            tools.DropDownItems.Add(new ToolStripSeparator());
            var info = new ToolStripMenuItem("yt-dlp: " + (tl.YtDlp ?? "not found") + "\nffmpeg: " + (tl.Ffmpeg ?? "not found") + "\nDeno: " + (tl.Deno ?? "not found")
                                             + "\nEverything: " + (tl.Everything ?? "not found")) { Enabled = false };
            tools.DropDownItems.Add(info);
            tools.DropDownItems.Add(Theme.Item("Open tools folder", delegate { try { Directory.CreateDirectory(tl.Dir); Process.Start("explorer.exe", "\"" + tl.Dir + "\""); } catch { } }));
            m.Items.Add(tools);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Keyboard shortcuts\tF1", delegate { ShowHelp(); }));
            m.Items.Add(Theme.Item("Open settings folder", delegate { try { Process.Start("explorer.exe", "/select,\"" + cfg.FilePath + "\""); } catch { } }));
            m.Items.Add(Theme.Item("Exit\tCtrl+Q", delegate { ExitApp(); }));
            XTheme.Popup(owner, m, new Point(at.X - Theme.S(280), at.Y));
        }

        void AddOutputItems(ToolStripItemCollection items)
        {
            items.Add(XTheme.Check("Windows default", string.IsNullOrEmpty(cfg.OutputDevice), delegate { player.SetDevice(""); }));
            try
            {
                foreach (var d in Devices.ListRender())
                {
                    string id = d.Id;
                    items.Add(XTheme.Check(d.Name, string.Equals(id, cfg.OutputDevice, StringComparison.OrdinalIgnoreCase), delegate { player.SetDevice(id); }));
                }
            }
            catch { }
        }

        void OutputMenu(Control owner, Point at)
        {
            var m = XTheme.Menu();
            AddOutputItems(m.Items);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Windows sound settings...", delegate { try { Process.Start("ms-settings:sound"); } catch { } }));
            m.Show(owner, at, ToolStripDropDownDirection.AboveLeft);
        }

        void PlaylistMenu(Playlist pl, Control owner, Point at)
        {
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item("Add files...", delegate { SelectPlaylist(pl); OpenFiles(); }));
            m.Items.Add(Theme.Item("Add folder...", delegate { SelectPlaylist(pl); AddFolder(); }));
            m.Items.Add(Theme.Item("Add link...", delegate { SelectPlaylist(pl); search.AddLink(null); }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Save as Excel...", delegate { SaveExcel(new[] { pl }, pl.Name); }));
            m.Items.Add(Theme.Item("Export as M3U8...", delegate { SaveM3u(pl); }));
            m.Items.Add(Theme.Item("Import Excel / M3U...", delegate { ImportDialog(); }));
            m.Items.Add(new ToolStripSeparator());
            var sort = XTheme.Sub("Sort by");
            sort.DropDownItems.Add(Theme.Item("Title", delegate { SortBy(pl, t => t.DisplayTitle); }));
            sort.DropDownItems.Add(Theme.Item("Artist", delegate { SortBy(pl, t => t.Artist + "\u0001" + t.Album + "\u0001" + t.Location); }));
            sort.DropDownItems.Add(Theme.Item("Album", delegate { SortBy(pl, t => t.Album + "\u0001" + t.Location); }));
            sort.DropDownItems.Add(Theme.Item("Duration", delegate { pl.Items.Sort((a, b) => a.Duration.CompareTo(b.Duration)); Edited(pl); }));
            sort.DropDownItems.Add(Theme.Item("Source", delegate { SortBy(pl, t => ((int)t.Source).ToString("00") + t.Line); }));
            sort.DropDownItems.Add(Theme.Item("File path / link", delegate { SortBy(pl, t => t.Location); }));
            sort.DropDownItems.Add(new ToolStripSeparator());
            sort.DropDownItems.Add(Theme.Item("Reverse", delegate { pl.Items.Reverse(); Edited(pl); }));
            sort.DropDownItems.Add(Theme.Item("Randomize", delegate { var r = new Random(); for (int i = pl.Items.Count - 1; i > 0; i--) { int j = r.Next(i + 1); var x = pl.Items[i]; pl.Items[i] = pl.Items[j]; pl.Items[j] = x; } Edited(pl); }));
            m.Items.Add(sort);
            m.Items.Add(Theme.Item("Remove duplicates", delegate
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int before = pl.Items.Count;
                pl.Items.RemoveAll(t => !seen.Add(t.Location));
                Edited(pl);
                Notify("Removed " + (before - pl.Items.Count) + " duplicates", false);
            }));
            m.Items.Add(Theme.Item("Remove missing files", delegate
            {
                int before = pl.Items.Count;
                pl.Items.RemoveAll(t => t.IsLocal && !File.Exists(t.Location));
                Edited(pl);
                Notify("Removed " + (before - pl.Items.Count) + " missing files", false);
            }));
            m.Items.Add(Theme.Item("Clear", delegate { if (MessageBox.Show(this, "Remove all tracks from \"" + pl.Name + "\"?", "Xilonen", MessageBoxButtons.YesNo) == DialogResult.Yes) { pl.Items.Clear(); Edited(pl); } }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Rename...", delegate { RenamePlaylist(pl); }));
            m.Items.Add(Theme.Item("Delete playlist", delegate { ClosePlaylist(pl); }));
            XTheme.Popup(owner, m, at);
        }

        void SortBy(Playlist pl, Func<Track, string> key)
        {
            var cmp = new NaturalComparer();
            var sorted = pl.Items.OrderBy(key, cmp).ToList();
            pl.Items.Clear();
            pl.Items.AddRange(sorted);
            Edited(pl);
        }

        void Edited(Playlist pl)
        {
            player.PlaylistEdited(pl);
            if (pl == active) { playlists.List.RebuildView(); playlists.UpdateFooter(); }
        }

        void TrackMenu(Point at)
        {
            var sel = playlists.List.SelectedTracks();
            var m = XTheme.Menu();
            if (sel.Count > 0)
            {
                var play = Theme.Item("Play", delegate { player.Play(active, active.Items.IndexOf(sel[0])); });
                play.Font = Theme.UIBold;
                m.Items.Add(play);
                m.Items.Add(Theme.Item("Play next", delegate
                {
                    if (player.CurrentList != active) return;
                    int ci = active.Items.IndexOf(player.Current);
                    var set = new HashSet<Track>(sel);
                    active.Items.RemoveAll(t => set.Contains(t) && t != player.Current);
                    ci = active.Items.IndexOf(player.Current);
                    active.Items.InsertRange(ci + 1, sel.Where(t => t != player.Current));
                    Edited(active);
                }));
                var copyTo = XTheme.Sub("Copy to playlist");
                foreach (var pl in player.Library.Lists)
                {
                    if (pl == active) continue;
                    var target = pl;
                    copyTo.DropDownItems.Add(Theme.Item(pl.Name, delegate { target.Items.AddRange(sel.Select(t => t.Clone())); player.PlaylistEdited(target); Notify("Copied " + sel.Count + " to " + target.Name, false); }));
                }
                copyTo.DropDownItems.Add(Theme.Item("New playlist...", delegate
                {
                    var pl = player.Library.New("Playlist " + (player.Library.Lists.Count + 1));
                    pl.Items.AddRange(sel.Select(t => t.Clone()));
                    player.Library.Lists.Add(pl);
                    player.PlaylistEdited(pl);
                    RefreshTabs();
                }));
                m.Items.Add(copyTo);
                var online = sel.FindAll(t => !t.IsLocal && !t.Downloading);
                if (online.Count > 0)
                {
                    m.Items.Add(Theme.Item("Download" + (online.Count > 1 ? " (" + online.Count + ")" : "") + "  → " + Fmt.Trunc(downloads.Folder, 40), delegate { foreach (var t in online) ToggleDownload(t, false); }));
                    if (online.Exists(t => t.IsVideo))
                        m.Items.Add(Theme.Item("Download with video", delegate { foreach (var t in online) ToggleDownload(t, true); }));
                }
                var running = sel.FindAll(t => t.Downloading);
                if (running.Count > 0) m.Items.Add(Theme.Item("Cancel download", delegate { foreach (var t in running) downloads.Cancel(t); }));
                if (sel[0].IsLocal && Sources.IsUrl(sel[0].Origin))
                {
                    string origin = sel[0].Origin;
                    m.Items.Add(Theme.Item("Open original link", delegate { try { Process.Start(origin); } catch { } }));
                }
                m.Items.Add(new ToolStripSeparator());
                var first = sel[0];
                if (first.IsLocal) m.Items.Add(Theme.Item("Show in Explorer", delegate { try { Process.Start("explorer.exe", "/select,\"" + first.Location + "\""); } catch { } }));
                else m.Items.Add(Theme.Item("Open in browser", delegate { try { Process.Start(first.Location); } catch { } }));
                m.Items.Add(Theme.Item("Copy path / link", delegate { try { Clipboard.SetText(string.Join(Environment.NewLine, sel.Select(t => t.Location))); } catch { } }));
                m.Items.Add(Theme.Item("Edit title / artist...", delegate
                {
                    string v = InputBox.Ask(this, "Edit", "Artist — Title:", (first.Artist.Length > 0 ? first.Artist + " — " : "") + first.DisplayTitle);
                    if (v == null) return;
                    int dash = v.IndexOf(" — ", StringComparison.Ordinal);
                    if (dash < 0) dash = v.IndexOf(" - ", StringComparison.Ordinal);
                    if (dash > 0) { first.Artist = v.Substring(0, dash).Trim(); first.Title = v.Substring(dash + 3).Trim(); }
                    else first.Title = v.Trim();
                    Edited(active);
                    bar.Invalidate();
                }));
                if (sel.Exists(t => t.Error != null))
                    m.Items.Add(Theme.Item("Clear error mark", delegate { foreach (var t in sel) { t.Error = null; Online.Forget(t); } playlists.List.Invalidate(); }));
                m.Items.Add(new ToolStripSeparator());
                m.Items.Add(Theme.Item("Remove\tDel", delegate { playlists.List.RemoveSelected(); }));
            }
            m.Items.Add(Theme.Item("Paste\tCtrl+V", delegate { PasteIntoPlaylist(); }));
            m.Items.Add(Theme.Item("Select all\tCtrl+A", delegate { playlists.List.SelectAll(); }));
            XTheme.Popup(playlists.List, m, at);
        }

        void BuildTrayMenu(ContextMenuStrip m)
        {
            m.Items.Clear();
            var open = Theme.Item(Visible ? "Hide Xilonen" : "Show Xilonen", delegate { ToggleFromTray(); });
            open.Font = Theme.UIBold;
            m.Items.Add(open);
            var t = player.Current;
            if (t != null) m.Items.Add(new ToolStripMenuItem(Fmt.Trunc(t.Line, 60)) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item(player.State == PlayState.Playing ? "Pause" : "Play", delegate { player.PlayPause(); }));
            m.Items.Add(Theme.Item("Next", delegate { player.Next(); }));
            m.Items.Add(Theme.Item("Previous", delegate { player.Prev(); }));
            m.Items.Add(Theme.Item("Stop", delegate { player.Stop(); }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(XTheme.Check("Mini player", inMini, delegate { if (inMini) RestoreFromMini(); else EnterMini(); }));
            m.Items.Add(XTheme.Check("EQ on", cfg.EqPower, delegate { player.SetEqPower(!cfg.EqPower); bar.Sync(); eq?.RefreshStrip(); }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Exit", delegate { ExitApp(); }));
        }

        void MiniMenu(Point at)
        {
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item("Restore main window", delegate { RestoreFromMini(); }));
            m.Items.Add(XTheme.Check("Always on top", cfg.MiniTopmost, delegate { cfg.MiniTopmost = !cfg.MiniTopmost; mini.TopMost = cfg.MiniTopmost; player.SettingsDirty = true; }));
            m.Items.Add(XTheme.Check("Hide when docked to the top edge", cfg.MiniAutoHide, delegate { cfg.MiniAutoHide = !cfg.MiniAutoHide; player.SettingsDirty = true; }));
            m.Items.Add(XTheme.Check("Shuffle", cfg.Shuffle, delegate { player.SetShuffle(!cfg.Shuffle); bar.Sync(); }));
            m.Items.Add(XTheme.Check("EQ on", cfg.EqPower, delegate { player.SetEqPower(!cfg.EqPower); bar.Sync(); }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Exit", delegate { ExitApp(); }));
            m.Show(mini, at);
        }

        void VideoMenu(Point at)
        {
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item(fullscreen != null ? "Exit full screen\tEsc" : "Full screen\tF11", delegate { ToggleFullscreen(); }));
            m.Items.Add(XTheme.Check("Video window", cfg.VideoEnabled, delegate { cfg.VideoEnabled = !cfg.VideoEnabled; player.SettingsDirty = true; UpdateVideoArea(); bar.Sync(); }));
            m.Items.Add(Theme.Item("Bigger", delegate { side.Width = Math.Min(body.Width - Theme.S(300), side.Width + Theme.S(120)); cfg.SideWidth = side.Width; }));
            m.Items.Add(Theme.Item("Smaller", delegate { side.Width = Math.Max(Theme.S(280), side.Width - Theme.S(120)); cfg.SideWidth = side.Width; }));
            m.Show(Video, at);
        }

        void ShowHelp()
        {
            MessageBox.Show(this,
                "Playback\n" +
                "  Space  play / pause        Ctrl+Left / Right  previous / next\n" +
                "  Left / Right  seek 5 s (Shift: 1 s, Ctrl+Shift: 30 s)      Ctrl+G  go to a time (1:23, +10)\n" +
                "  Ctrl+Up / Down  volume       M  mute       S  shuffle       R  repeat\n\n" +
                "Sections (A-B repeat)\n" +
                "  [  set A       ]  set B and loop       L  loop on/off       Ctrl+B  save section\n" +
                "  Drag the A / B flags on the seek bar; right-click the seek bar for more.\n\n" +
                "Playlists\n" +
                "  Enter play    Del remove    Ctrl+A select all    Ctrl+V paste files or links\n" +
                "  Ctrl+F filter    Ctrl+T new playlist    Ctrl+W delete playlist\n" +
                "  Ctrl+O open files    Ctrl+L add link    Ctrl+I import Excel/M3U    Ctrl+S save as Excel\n\n" +
                "Search\n" +
                "  Ctrl+E search (Everything or online)    double-click: listen    Ins: add    drag results into a playlist\n\n" +
                "Window\n" +
                "  E  Aurelia EQ    V  video window    F11  full-screen video    Ctrl+K compact    Ctrl+M mini player\n" +
                "  Online tracks: the ↓ button on a row downloads them (Menu › Online sets the folder)\n" +
                "  Media keys work globally (Menu › Window).",
                "Xilonen - keyboard shortcuts", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ================================================================ tools

        bool installing;

        public void InstallTool(Tools.Kind kind) { InstallTools(new List<Tools.Kind> { kind }, false); }

        /// Menu > Tools > Install all missing tools (or Update all tools when nothing is missing).
        public void InstallAllTools()
        {
            bool update;
            var kinds = player.Tools.AllToInstall(out update);
            if (kinds.Count == 0) { Notify("All tools are installed.", false); return; }
            InstallTools(kinds, update);
        }

        void InstallTools(List<Tools.Kind> kinds, bool update)
        {
            if (installing) { Notify("Another download is still running", true); return; }
            string ask;
            if (kinds.Count == 1) ask = "Download " + Tools.Describe(kinds[0]) + " from " + Tools.Source(kinds[0]) + " into\n" + player.Tools.Dir + "?";
            else
            {
                ask = (update ? "Update" : "Download") + " these tools into\n" + player.Tools.Dir + "?\n";
                foreach (var k in kinds) ask += "\n•  " + Tools.Describe(k) + ", from " + Tools.Source(k);
            }
            if (MessageBox.Show(this, ask, "Xilonen", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            installing = true;
            status.Progress = 0;
            player.Tools.InstallMany(kinds, (text, frac) => BeginInvokeSafe(() => { status.Progress = frac; Notify(text, false); }), CancellationToken.None)
                .ContinueWith(t => BeginInvokeSafe(() =>
                {
                    installing = false;
                    status.Progress = -1;
                    if (t.IsFaulted) { Notify("Download failed: " + Online.Short(t.Exception), true); UpdateStatus(); return; }
                    var failed = t.Result;
                    var ready = kinds.FindAll(k => !failed.ContainsKey(k));
                    if (failed.Count == 0) Notify(Tools.Names(kinds) + (kinds.Count == 1 ? " is" : " are") + " ready.", false);
                    else if (kinds.Count == 1) Notify("Download failed: " + failed[kinds[0]], true);
                    else
                    {
                        var why = new List<string>();
                        foreach (var f in failed) why.Add(Tools.Name(f.Key) + ": " + f.Value);
                        Notify((ready.Count > 0 ? Tools.Names(ready) + (ready.Count == 1 ? " is" : " are") + " ready. " : "") + "Failed - " + string.Join("; ", why), true);
                    }
                    // a freshly installed portable Everything has to run before search can use it
                    if (ready.Contains(Tools.Kind.Everything) && !EverythingClient.IsRunning) EverythingClient.Start();
                    UpdateStatus();
                }), TaskScheduler.Default);
        }

        // ================================================================ EQ / video / side panel

        void ToggleEq(bool? show = null)
        {
            bool on = show ?? !(eq != null && eq.Visible);
            if (on && eq == null)
            {
                eq = new EqPanel(player) { Dock = DockStyle.Bottom, Height = Math.Max(Theme.S(200), cfg.EqHeight) };
                eq.CloseClick = () => ToggleEq(false);
                eq.Grip.Dragged = d =>
                {
                    eq.Height = Math.Max(Theme.S(200), Math.Min(ClientSize.Height - bar.Height - Theme.S(140), eq.Height - d));
                    cfg.EqHeight = eq.Height;
                    player.SettingsDirty = true;
                };
                Controls.Add(eq);
                Controls.SetChildIndex(eq, Controls.GetChildIndex(body)); // above the status bar, below the body
                Controls.SetChildIndex(body, 0);
            }
            if (eq == null) return;
            if (on && compact) SetCompact(false);
            eq.Visible = on;
            eq.View.SetActive(on && Visible);
            cfg.EqVisible = on;
            player.SettingsDirty = true;
            if (on) eq.RefreshStrip();
        }

        void SelectSideTab(int i)
        {
            sideTabs.Selected = i;
            sideTabs.Invalidate();
            search.Visible = i == 0;
            sections.Visible = i == 1;
            if (i == 1) sections.Sync();
            cfg.SideTab = i;
        }

        void FitVideoArea()
        {
            int h = Math.Max(Theme.S(140), side.Width * 9 / 16) + videoPanel.Bar.Height;
            h = Math.Min(h, Math.Max(Theme.S(176), body.Height - Theme.S(200)));
            if (videoArea.Height != h) videoArea.Height = h;
        }

        /// The video pane appears above the side panel only while a video plays with the video window enabled.
        void UpdateVideoArea()
        {
            var t = player.Current;
            bool show = cfg.VideoEnabled && t != null && t.IsVideo && player.State != PlayState.Stopped;
            if (fullscreen == null)
            {
                FitVideoArea();
                if (videoArea.Visible != show) videoArea.Visible = show;
            }
            bool shown = fullscreen != null || (show && Visible && WindowState != FormWindowState.Minimized && !compact && !inMini);
            player.VideoPossible = fullscreen != null || (Visible && WindowState != FormWindowState.Minimized && !compact && !inMini);
            player.SurfaceShown(shown);
            videoSize = Video.ClientSize;
        }

        void ToggleFullscreen()
        {
            if (fullscreen == null)
            {
                if (!(cfg.VideoEnabled && player.Current != null && player.Current.IsVideo)) return;
                fullscreen = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Color.Black, StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, KeyPreview = true, Text = "Xilonen video" };
                fullscreen.Bounds = Screen.FromControl(this).Bounds;
                fullscreen.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.G && e.Control) { videoPanel.Bar.Visible = true; videoPanel.Bar.BringToFront(); videoPanel.Bar.FocusGoTo(); e.Handled = true; return; }
                    if (videoPanel.Bar.Editing) return; // typing a timestamp
                    if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.F11) ToggleFullscreen();
                    else if (e.KeyCode == Keys.Space) player.PlayPause();
                    else if (e.KeyCode == Keys.Left) player.SeekBy(e.Shift ? -1 : -5);
                    else if (e.KeyCode == Keys.Right) player.SeekBy(e.Shift ? 1 : 5);
                    else if (e.KeyCode == Keys.OemOpenBrackets) player.SetA();
                    else if (e.KeyCode == Keys.OemCloseBrackets) player.SetB();
                    else if (e.KeyCode == Keys.L) player.ToggleLoop();
                    else return;
                    e.Handled = true;
                };
                fullscreen.FormClosed += delegate { if (fullscreen != null) ToggleFullscreen(); };
                videoArea.Controls.Remove(videoPanel);
                fullscreen.Controls.Add(videoPanel);
                videoPanel.SetOverlay(true);
                fullscreen.Show(this);
                fullscreen.Activate();
            }
            else
            {
                var f = fullscreen;
                fullscreen = null;
                f.Controls.Remove(videoPanel);
                videoPanel.SetOverlay(false);
                videoArea.Controls.Add(videoPanel);
                f.Close();
                f.Dispose();
            }
            UpdateVideoArea();
            videoResize.Stop();
            videoResize.Start();
        }

        /// Jump to a typed timestamp: in the video bar's field when video shows, else a small prompt.
        void GoToTime()
        {
            if (player.Current == null) return;
            if (videoArea.Visible && !compact) { videoPanel.Bar.FocusGoTo(); return; }
            string v = InputBox.Ask(this, "Go to time", "Time (1:23, 83, 1:02:03 or +10 / -30):", "");
            if (!string.IsNullOrWhiteSpace(v)) videoPanel.Bar.GoTo(v);
        }

        void SaveSection()
        {
            if (player.Current == null || player.LoopA < 0 || player.LoopB <= player.LoopA) { Notify("Set A and B first ([ and ] keys, or the A / B buttons)", true); return; }
            var list = player.CurrentSections;
            string n = InputBox.Ask(this, "Save section", "Name for " + Fmt.Time(player.LoopA, true) + " – " + Fmt.Time(player.LoopB, true) + ":",
                                    "Section " + ((list != null ? list.Count : 0) + 1));
            if (n == null) return;
            player.SaveSection(n);
            SelectSideTab(1);
            playlists.List.Invalidate();
        }

        // ================================================================ window modes (AIMP style)

        void SetCompact(bool on)
        {
            if (on == compact) { bar.SetCompact(compact); return; }
            if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal;
            if (on)
            {
                if (!compact) fullHeight = Height;
                compact = true;
                body.Visible = false;
                status.Visible = false;
                if (eq != null) { eq.Visible = false; eq.View.SetActive(false); }
                int chrome = Height - ClientSize.Height;
                MinimumSize = new Size(Theme.S(620), bar.Height + chrome);
                MaximumSize = new Size(int.MaxValue, bar.Height + chrome);
                Height = bar.Height + chrome;
            }
            else
            {
                compact = false;
                MaximumSize = Size.Empty;
                MinimumSize = new Size(Theme.S(620), Theme.S(200));
                body.Visible = true;
                status.Visible = true;
                if (eq != null && cfg.EqVisible) { eq.Visible = true; eq.View.SetActive(true); }
                Height = Math.Max(fullHeight > 0 ? fullHeight : (cfg.WinH > 300 ? cfg.WinH : Theme.S(780)), Theme.S(420));
            }
            bar.SetCompact(compact);
            cfg.ViewMode = compact ? 1 : 0;
            player.SettingsDirty = true;
            UpdateVideoArea();
        }

        void EnterMini()
        {
            if (inMini) return;
            inMini = true;
            if (fullscreen != null) ToggleFullscreen();
            RememberBounds();
            Hide();
            eq?.View.SetActive(false);
            mini.ShowMini();
            UpdateVideoArea();
        }

        void RestoreFromMini()
        {
            if (inMini) { inMini = false; mini.HideMini(); }
            ShowFromTray();
        }

        void HideToTray()
        {
            Hide();
            eq?.View.SetActive(false);
            if (!cfg.TrayIcon) { cfg.TrayIcon = true; tray.Visible = true; }
            UpdateVideoArea();
        }

        void ToggleFromTray()
        {
            if (inMini) { RestoreFromMini(); return; }
            if (Visible && WindowState != FormWindowState.Minimized) HideToTray();
            else ShowFromTray();
        }

        public void ShowFromTray()
        {
            if (exiting) return;
            restoring = true;
            try
            {
                if (inMini) { inMini = false; mini.HideMini(); }
                if (!Visible) Show();
                if (WindowState == FormWindowState.Minimized) WindowState = cfg.WinMax ? FormWindowState.Maximized : FormWindowState.Normal;
                Activate();
                Win32.SetForegroundWindow(Handle);
                if (eq != null && eq.Visible) eq.View.SetActive(true);
                UpdateVideoArea();
            }
            finally { restoring = false; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!everShown) return;
            if (!restoring && WindowState == FormWindowState.Minimized && Visible)
            {
                if (cfg.MinimizeTo == MinimizeMode.Tray) HideToTray();
                else if (cfg.MinimizeTo == MinimizeMode.MiniPlayer) EnterMini(); // stays minimized+hidden; restoring un-minimizes
                else eq?.View.SetActive(false);
            }
            else if (WindowState != FormWindowState.Minimized && eq != null && eq.Visible) eq.View.SetActive(true);
            RememberBounds();
            UpdateVideoArea();
        }

        protected override void OnMove(EventArgs e) { base.OnMove(e); RememberBounds(); }

        void RememberBounds()
        {
            if (!everShown || !Visible) return;
            cfg.WinMax = WindowState == FormWindowState.Maximized;
            if (WindowState != FormWindowState.Normal) return;
            cfg.WinX = Left; cfg.WinY = Top; cfg.WinW = Width;
            if (!compact) cfg.WinH = Height;
            player.SettingsDirty = true;
        }

        // ================================================================ keyboard & window messages

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool inText = ActiveControl is TextBoxBase || (ActiveControl is ContainerControl cc && cc.ActiveControl is TextBoxBase) || FocusedText();
            Keys k = keyData & Keys.KeyCode;
            bool ctrl = (keyData & Keys.Control) != 0, shift = (keyData & Keys.Shift) != 0, alt = (keyData & Keys.Alt) != 0;
            if (alt) return base.ProcessCmdKey(ref msg, keyData);
            if (ctrl)
            {
                switch (k)
                {
                    case Keys.O: OpenFiles(); return true;
                    case Keys.L: search.AddLink(null); return true;
                    case Keys.I: ImportDialog(); return true;
                    case Keys.S: SaveExcel(new[] { active }, active.Name); return true;
                    case Keys.T: NewPlaylist(); return true;
                    case Keys.W: ClosePlaylist(active); return true;
                    case Keys.F: if (compact) SetCompact(false); playlists.FilterBox.Focus(); playlists.FilterBox.SelectAll(); return true;
                    case Keys.E: if (compact) SetCompact(false); SelectSideTab(0); search.FocusQuery(); return true;
                    case Keys.K: SetCompact(!compact); return true;
                    case Keys.M: EnterMini(); return true;
                    case Keys.Q: ExitApp(); return true;
                    case Keys.B: SaveSection(); return true;
                    case Keys.G: GoToTime(); return true;
                    case Keys.Left: if (!inText) { if (shift) player.SeekBy(-30); else player.Prev(); return true; } break;
                    case Keys.Right: if (!inText) { if (shift) player.SeekBy(30); else player.Next(); return true; } break;
                    case Keys.Up: player.SetVolume(cfg.Volume + 0.05); bar.Sync(); return true;
                    case Keys.Down: player.SetVolume(cfg.Volume - 0.05); bar.Sync(); return true;
                    case Keys.V: if (!inText) { PasteIntoPlaylist(); return true; } break;
                }
                return base.ProcessCmdKey(ref msg, keyData);
            }
            if (k == Keys.F1) { ShowHelp(); return true; }
            if (k == Keys.F11) { ToggleFullscreen(); return true; }
            if (k == Keys.MediaPlayPause) { player.PlayPause(); return true; }
            if (k == Keys.MediaNextTrack) { player.Next(); return true; }
            if (k == Keys.MediaPreviousTrack) { player.Prev(); return true; }
            if (k == Keys.MediaStop) { player.Stop(); return true; }
            if (inText) return base.ProcessCmdKey(ref msg, keyData);
            bool eqFocused = eq != null && eq.View.Focused; // arrows edit the selected band there
            switch (k)
            {
                case Keys.Space: player.PlayPause(); return true;
                case Keys.Left: if (eqFocused) break; player.SeekBy(shift ? -1 : -5); return true;
                case Keys.Right: if (eqFocused) break; player.SeekBy(shift ? 1 : 5); return true;
                case Keys.OemOpenBrackets: player.SetA(); return true;
                case Keys.OemCloseBrackets: player.SetB(); return true;
                case Keys.L: player.ToggleLoop(); return true;
                case Keys.S: player.SetShuffle(!cfg.Shuffle); bar.Sync(); return true;
                case Keys.R: player.SetRepeat((RepeatMode)(((int)cfg.Repeat + 1) % 3)); bar.Sync(); return true;
                case Keys.M: player.SetMuted(!cfg.Muted); bar.Sync(); return true;
                case Keys.E: ToggleEq(); return true;
                case Keys.V: cfg.VideoEnabled = !cfg.VideoEnabled; player.SettingsDirty = true; UpdateVideoArea(); bar.Sync(); return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        bool FocusedText()
        {
            Control c = ActiveControl;
            while (c is ContainerControl cc2 && cc2.ActiveControl != null) c = cc2.ActiveControl;
            return c is TextBoxBase;
        }

        const int WM_HOTKEY = 0x0312, WM_COMMAND = 0x0111, WM_APPCOMMAND = 0x0319;
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        bool keysRegistered;

        void RegisterMediaKeys(bool on)
        {
            if (!IsHandleCreated) return;
            if (keysRegistered) { for (int i = 1; i <= 4; i++) UnregisterHotKey(Handle, 0x5800 + i); keysRegistered = false; }
            if (!on) return;
            RegisterHotKey(Handle, 0x5801, 0, 0xB3); // play/pause
            RegisterHotKey(Handle, 0x5802, 0, 0xB0); // next
            RegisterHotKey(Handle, 0x5803, 0, 0xB1); // prev
            RegisterHotKey(Handle, 0x5804, 0, 0xB2); // stop
            keysRegistered = true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                switch (m.WParam.ToInt32())
                {
                    case 0x5801: player.PlayPause(); break;
                    case 0x5802: player.Next(); break;
                    case 0x5803: player.Prev(); break;
                    case 0x5804: player.Stop(); break;
                }
                return;
            }
            if (m.Msg == TaskbarButtons.TaskbarButtonCreated) { taskbar.Init(Handle); taskbar.SetPlaying(player.State == PlayState.Playing); }
            if (m.Msg == WM_COMMAND && ((m.WParam.ToInt64() >> 16) & 0xFFFF) == 0x1800 /* THBN_CLICKED */)
            {
                switch ((int)(m.WParam.ToInt64() & 0xFFFF))
                {
                    case TaskbarButtons.IdPrev: player.Prev(); break;
                    case TaskbarButtons.IdPlay: player.PlayPause(); break;
                    case TaskbarButtons.IdNext: player.Next(); break;
                }
                return;
            }
            if (m.Msg == 0x11 /* WM_QUERYENDSESSION */) { try { player.Shutdown(); cfg.Save(); } catch { } }
            base.WndProc(ref m);
        }

        // drag & drop onto the window (anywhere)
        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) AddPaths(active, active.Items.Count, (string[])e.Data.GetData(DataFormats.FileDrop), false);
            else if (e.Data.GetData(DataFormats.UnicodeText) is string s) AddText(active, active.Items.Count, s);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { uiTimer.Dispose(); logicTimer.Dispose(); videoResize.Dispose(); mini.Dispose(); }
            base.Dispose(disposing);
        }

        // ---------------------------------------------------------------- screenshots (--screenshot)

        public Panel Body { get { return body; } }
        public PlayerBar Bar { get { return bar; } }
        public void ShowEqForShot() { ToggleEq(true); }
        public MiniPlayer Mini { get { return mini; } }
        public void SelectSideTabForShot(int i) { SelectSideTab(i); }
        public void ShowVideoForShot() { if (player.Current != null) { player.Current.IsVideo = true; UpdateVideoArea(); videoPanel.Bar.Sync(); } }
        public SearchPanel Search { get { return search; } }
    }

    /// "Track 2" < "Track 10".
    sealed class NaturalComparer : IComparer<string>
    {
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
        public int Compare(string a, string b) { return StrCmpLogicalW(a ?? "", b ?? ""); }
    }
}
