using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Aurelia;
using Microsoft.Win32;

namespace Xilonen
{
    enum PlayState { Stopped, Loading, Playing, Paused }

    /// One playback of one track (the engine reports which token is audible).
    sealed class PlayToken
    {
        public Track Track;
        public Playlist List;
        public ResolvedMedia Media;
        public IAudioDecoder Decoder;
        public bool WantVideo;
        public int Gen;
    }

    /// Playlists on disk (one .xpl per playlist, written in the background when dirty).
    sealed class Library
    {
        public readonly List<Playlist> Lists = new List<Playlist>();
        readonly string dir;
        readonly Settings cfg;

        public Library(Settings s)
        {
            cfg = s;
            dir = s.PlaylistDir;
        }

        public void Load()
        {
            Lists.Clear();
            var byId = new Dictionary<string, Playlist>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.xpl"))
                    {
                        try { var pl = PlaylistIO.LoadXpl(f); byId[pl.Id] = pl; } catch { }
                    }
            }
            catch { }
            foreach (var id in (cfg.PlaylistOrder ?? "").Split('|'))
            {
                Playlist pl;
                if (id.Length > 0 && byId.TryGetValue(id, out pl)) { Lists.Add(pl); byId.Remove(id); }
            }
            foreach (var pl in byId.Values) Lists.Add(pl);
            if (Lists.Count == 0) Lists.Add(New("Default"));
        }

        public Playlist New(string name)
        {
            var pl = new Playlist { Name = name, Id = "pl-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + new Random().Next(1000, 9999), Dirty = true };
            return pl;
        }

        public void Remove(Playlist pl)
        {
            Lists.Remove(pl);
            try { File.Delete(Path.Combine(dir, pl.Id + ".xpl")); } catch { }
        }

        public void SaveDirty(bool all = false)
        {
            try { Directory.CreateDirectory(dir); } catch { }
            foreach (var pl in Lists)
            {
                if (!pl.Dirty && !all) continue;
                try { PlaylistIO.SaveXpl(pl, Path.Combine(dir, pl.Id + ".xpl")); pl.Dirty = false; } catch { }
            }
            cfg.PlaylistOrder = string.Join("|", Lists.ConvertAll(p => p.Id));
        }

        public Playlist ById(string id) { return Lists.Find(p => p.Id == id); }
    }

    /// Playback logic: playlists navigation, gapless pre-buffering, A-B loops, video and the EQ host for Aurelia's editor.
    sealed class Player : IEqHost
    {
        public readonly Settings Cfg;
        public readonly PlaybackEngine Engine;
        public readonly SectionStore Sections;
        public readonly Tools Tools;
        public readonly Library Library;
        public readonly MetaLoader Meta = new MetaLoader();
        Control ui;

        public PlayState State { get; private set; }
        public bool LoadPaused { get; private set; }
        public bool ShowsPause { get { return State == PlayState.Playing || (State == PlayState.Loading && !LoadPaused); } }
        public Track Current { get; private set; }
        public Playlist CurrentList { get; private set; }
        public PlayToken CurrentToken { get; private set; }
        public string LastError;

        public double LoopA = -1, LoopB = -1;
        public bool LoopOn;

        public event Action TrackChanged, StateChanged, LoopChanged, PresetsChanged, EqReplaced;
        public event Action<string> Notice;

        int openGen, prepareGen;
        CancellationTokenSource openCts;
        PlayToken prepared;
        bool preparing;
        Track prepareFailed;
        int consecutiveErrors;
        int lastIndex = -1;
        readonly List<Track> history = new List<Track>();
        readonly Random rnd = new Random();
        public bool SettingsDirty;

        // video
        VideoSurface surface;
        VideoDecoder video;
        bool surfaceShown;

        public Player(Settings cfg, Tools tools)
        {
            Cfg = cfg;
            Tools = tools;
            Sections = new SectionStore(Path.Combine(cfg.Dir, "sections.tsv"));
            Library = new Library(cfg);
            Engine = new PlaybackEngine(cfg.OutputDevice);
            Engine.Volume = (float)cfg.Volume;
            Engine.Muted = cfg.Muted;
            Engine.RepeatOne = cfg.Repeat == RepeatMode.One;
            PushDsp();
        }

        public void Attach(Control uiControl)
        {
            ui = uiControl;
            Engine.Start();
        }

        void OnUi(Action a)
        {
            if (ui == null || ui.IsDisposed) return;
            try { ui.BeginInvoke(a); } catch { }
        }

        void Say(string s) { Notice?.Invoke(s); }

        // ================================================================ playback

        public double Position { get { return CurrentToken != null && ReferenceEquals(Engine.HeardToken, CurrentToken) ? Engine.Position : (State == PlayState.Loading ? 0 : Engine.Position); } }

        public double Duration
        {
            get
            {
                var d = CurrentToken?.Decoder;
                if (d != null && d.Duration > 0) return d.Duration;
                if (CurrentToken?.Media != null && CurrentToken.Media.Duration > 0) return CurrentToken.Media.Duration;
                return Current != null ? Current.Duration : 0;
            }
        }

        /// The window could show a picture (not compact / mini / hidden). Decides whether to resolve video streams up front.
        public bool VideoPossible = true;

        /// Should this track be opened with its picture? (The video pane appears for video tracks, so don't wait for it.)
        public bool WantVideoFor(Track t)
        {
            return t != null && t.IsVideo && Cfg.VideoEnabled && Tools.HasFfmpeg && surface != null && VideoPossible;
        }

        /// Should the picture be decoded right now (pane actually on screen)?
        public bool VideoWanted(Track t) { return WantVideoFor(t) && surfaceShown; }

        public void Play(Playlist list, int index, double startAt = 0, bool paused = false)
        {
            if (list == null || index < 0 || index >= list.Items.Count) return;
            var t = list.Items[index];
            openCts?.Cancel();
            openCts = new CancellationTokenSource();
            var ct = openCts.Token;
            int gen = ++openGen;
            preparing = false;
            prepareFailed = null;
            CancelPrepared();
            StopVideo();
            ClearLoopSilently();
            bool wantVideo = WantVideoFor(t);
            var tok = new PlayToken { Track = t, List = list, WantVideo = wantVideo, Gen = gen };
            Current = t; CurrentList = list; CurrentToken = tok; lastIndex = index;
            t.Error = null;
            LoadPaused = paused;
            State = PlayState.Loading;
            Engine.IsPaused = paused;
            if (history.Count == 0 || history[history.Count - 1] != t) { history.Add(t); if (history.Count > 500) history.RemoveAt(0); }
            t.Played = true;
            TrackChanged?.Invoke();
            StateChanged?.Invoke();
            if (surface != null) { surface.Clear(); surface.Placeholder = wantVideo ? "Loading video..." : VideoHint(t); }

            Task.Run(() => OpenDecoder(tok, wantVideo, ct), ct).ContinueWith(task =>
            {
                if (gen != openGen || ui == null || ui.IsDisposed)
                {
                    if (task.Status == TaskStatus.RanToCompletion) try { task.Result.Dispose(); } catch { }
                    return;
                }
                OnUi(() =>
                {
                    if (gen != openGen)
                    {
                        if (task.Status == TaskStatus.RanToCompletion) try { task.Result.Dispose(); } catch { }
                        return;
                    }
                    if (task.IsCanceled) { Fail(tok, "Opening cancelled"); return; }
                    if (task.IsFaulted) { Fail(tok, Online.Short(task.Exception)); return; }
                    var dec = task.Result;
                    tok.Decoder = dec;
                    ApplyMedia(tok);
                    Engine.IsPaused = LoadPaused;
                    Engine.Open(dec, tok, startAt);
                    State = LoadPaused ? PlayState.Paused : PlayState.Playing;
                    StateChanged?.Invoke();
                    TrackChanged?.Invoke();
                    StartVideo(tok, startAt);
                });
            }, TaskScheduler.Default);
        }

        string VideoHint(Track t)
        {
            if (t == null || !t.IsVideo) return "";
            if (!Cfg.VideoEnabled) return "Video window is off (Menu › Settings › Video)";
            if (!Tools.HasFfmpeg) return "Video needs ffmpeg (Menu › Tools)";
            return "";
        }

        IAudioDecoder OpenDecoder(PlayToken tok, bool wantVideo, CancellationToken ct)
        {
            int rate = Engine.WaitReady(3000);
            var t = tok.Track;
            if (t.IsLocal)
            {
                if (!File.Exists(t.Location)) throw new FileNotFoundException("File not found: " + t.Location);
                return Decoders.Open(t.Location, rate, null, t.Duration, false, ct);
            }
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var res = Online.Resolve(t, wantVideo, Tools.HasFfmpeg, ct);
                tok.Media = res;
                try { return Decoders.Open(res.AudioUrl, rate, res.Headers, res.Duration > 0 ? res.Duration : t.Duration, true, ct); }
                catch when (attempt == 0 && !ct.IsCancellationRequested) { Online.Forget(t); } // stream URL may have expired: resolve again once
            }
        }

        /// Fills in title/artist/duration learned while opening (online metadata, real decoder duration).
        void ApplyMedia(PlayToken tok)
        {
            var t = tok.Track;
            var m = tok.Media;
            bool changed = false;
            if (m != null)
            {
                if (string.IsNullOrEmpty(t.Title) && !string.IsNullOrEmpty(m.Title)) { t.Title = m.Title; changed = true; }
                if (string.IsNullOrEmpty(t.Artist) && !string.IsNullOrEmpty(m.Artist)) { t.Artist = m.Artist; changed = true; }
                if (string.IsNullOrEmpty(t.Thumb) && !string.IsNullOrEmpty(m.Thumb)) { t.Thumb = m.Thumb; changed = true; }
                if (m.Duration > 0 && Math.Abs(t.Duration - m.Duration) > 1) { t.Duration = m.Duration; changed = true; }
            }
            var d = tok.Decoder;
            if (d != null && d.Duration > 0 && Math.Abs(t.Duration - d.Duration) > 0.5) { t.Duration = d.Duration; changed = true; }
            if (changed && tok.List != null) tok.List.Dirty = true;
        }

        void Fail(PlayToken tok, string message)
        {
            tok.Track.Error = message;
            LastError = message;
            Say("Can't play \"" + Fmt.Trunc(tok.Track.DisplayTitle, 60) + "\": " + message);
            StopVideo();
            if (ReferenceEquals(CurrentToken, tok))
            {
                Engine.Stop();
                State = PlayState.Stopped;
                StateChanged?.Invoke();
                consecutiveErrors++;
                if (Cfg.SkipErrors && consecutiveErrors < 6 && tok.List != null && tok.List.Items.Count > 1)
                {
                    int gen = openGen;
                    var timer = new System.Windows.Forms.Timer { Interval = 900 };
                    timer.Tick += delegate { timer.Dispose(); if (gen == openGen && State == PlayState.Stopped) Advance(true); };
                    timer.Start();
                }
            }
        }

        public void PlayPause()
        {
            switch (State)
            {
                case PlayState.Playing:
                    Engine.IsPaused = true; State = PlayState.Paused; break;
                case PlayState.Paused:
                    Engine.IsPaused = false; State = PlayState.Playing; break;
                case PlayState.Loading:
                    LoadPaused = !LoadPaused; Engine.IsPaused = LoadPaused; break;
                default:
                    if (Current != null && CurrentList != null)
                    {
                        int i = CurrentList.Items.IndexOf(Current);
                        if (i >= 0) { Play(CurrentList, i); return; }
                    }
                    PlayRequested?.Invoke();
                    return;
            }
            StateChanged?.Invoke();
        }

        /// Raised when Play is pressed with nothing loaded (the UI plays the selection).
        public event Action PlayRequested;

        public void Stop()
        {
            openCts?.Cancel();
            ++openGen;
            preparing = false;
            prepareFailed = null;
            LoadPaused = false;
            CancelPrepared();
            StopVideo();
            Engine.Stop();
            Engine.IsPaused = false;
            State = PlayState.Stopped;
            surface?.Clear();
            StateChanged?.Invoke();
        }

        public void Seek(double t)
        {
            if (CurrentToken == null || State == PlayState.Stopped || State == PlayState.Loading) return;
            double d = Duration;
            if (d > 0) t = Math.Min(t, Math.Max(0, d - 0.25));
            t = Math.Max(0, t);
            Engine.Seek(t);
            CancelPrepared();
            if (video != null) StartVideo(CurrentToken, t);
        }

        public void SeekBy(double delta) { Seek(Position + delta); }

        public void Next() { Advance(false); }

        public void Prev()
        {
            if (Current != null && Position > 3 && State != PlayState.Stopped) { Seek(0); return; }
            if (Cfg.Shuffle && history.Count >= 2)
            {
                history.RemoveAt(history.Count - 1);
                var t = history[history.Count - 1];
                history.RemoveAt(history.Count - 1);
                foreach (var pl in Library.Lists)
                {
                    int i = pl.Items.IndexOf(t);
                    if (i >= 0) { Play(pl, i); return; }
                }
            }
            var list = CurrentList;
            if (list == null || list.Items.Count == 0) return;
            int idx = CurrentIndex();
            idx = idx - 1;
            if (idx < 0) idx = Cfg.Repeat == RepeatMode.All ? list.Items.Count - 1 : 0;
            Play(list, idx);
        }

        int CurrentIndex()
        {
            if (CurrentList == null) return -1;
            int i = CurrentList.Items.IndexOf(Current);
            return i >= 0 ? i : Math.Min(Math.Max(lastIndex, 0), CurrentList.Items.Count); // current was removed: its old slot
        }

        /// Index of the track that follows the current one (shuffle / repeat aware), or -1.
        int PeekNextIndex(bool auto, out Playlist list)
        {
            list = CurrentList;
            if (list == null || list.Items.Count == 0) return -1;
            int n = list.Items.Count;
            if (Cfg.Shuffle)
            {
                var pool = new List<int>();
                for (int i = 0; i < n; i++) if (!list.Items[i].Played && list.Items[i] != Current) pool.Add(i);
                if (pool.Count == 0)
                {
                    if (auto && Cfg.Repeat == RepeatMode.Off) return -1;
                    foreach (var x in list.Items) x.Played = false;
                    for (int i = 0; i < n; i++) if (list.Items[i] != Current) pool.Add(i);
                    if (pool.Count == 0) return n == 1 && (Cfg.Repeat != RepeatMode.Off || !auto) ? 0 : -1;
                }
                return pool[rnd.Next(pool.Count)];
            }
            int cur = CurrentList.Items.IndexOf(Current);
            int next = cur >= 0 ? cur + 1 : Math.Max(0, lastIndex);
            if (next >= n)
            {
                if (auto && Cfg.Repeat == RepeatMode.Off) return -1;
                next = 0;
            }
            return next;
        }

        void Advance(bool auto)
        {
            Playlist list;
            int idx = PeekNextIndex(auto, out list);
            if (idx < 0) { Stop(); Say("End of playlist"); return; }
            // gapless decoder already queued for exactly this track? let the engine continue into it
            Play(list, idx);
        }

        // ================================================================ gapless preparation

        void CancelPrepared()
        {
            Engine.SetNext(null);
            prepared = null;
        }

        void PrepareNext()
        {
            Playlist list;
            int idx = PeekNextIndex(true, out list);
            if (idx < 0) return;
            var t = list.Items[idx];
            if (t == Current || t == prepareFailed) return;
            preparing = true;
            int gen = openGen;
            prepareGen = gen;
            bool wantVideo = WantVideoFor(t);
            var tok = new PlayToken { Track = t, List = list, WantVideo = wantVideo, Gen = gen };
            var ct = openCts != null ? openCts.Token : CancellationToken.None;
            Task.Run(() => OpenDecoder(tok, wantVideo, ct), ct).ContinueWith(task =>
            {
                if (gen != openGen || ui == null || ui.IsDisposed)
                {
                    if (task.Status == TaskStatus.RanToCompletion) try { task.Result.Dispose(); } catch { }
                    return;
                }
                OnUi(() =>
                {
                    if (gen == prepareGen) preparing = false;
                    if (task.Status != TaskStatus.RanToCompletion) { if (gen == openGen) prepareFailed = t; return; }
                    if (gen != openGen || State == PlayState.Stopped || LoopOn) { try { task.Result.Dispose(); } catch { } return; }
                    tok.Decoder = task.Result;
                    prepared = tok;
                    Engine.SetNext(new PendingTrack { Decoder = task.Result, Token = tok });
                });
            }, TaskScheduler.Default);
        }

        /// Called by the UI timer (about 8x per second, also while minimized).
        public void Tick()
        {
            // 1. the engine moved on to the pre-buffered track (gapless)
            var heard = Engine.HeardToken as PlayToken;
            if (heard != null && heard != CurrentToken && (heard == prepared || heard.Gen == openGen) && State != PlayState.Stopped)
            {
                prepared = null;
                CurrentToken = heard; Current = heard.Track; CurrentList = heard.List;
                lastIndex = heard.List.Items.IndexOf(heard.Track);
                heard.Track.Played = true;
                history.Add(heard.Track);
                ClearLoopSilently();
                ApplyMedia(heard);
                consecutiveErrors = 0;
                TrackChanged?.Invoke();
                StartVideo(heard, 0);
            }

            if (State == PlayState.Playing && CurrentToken != null && ReferenceEquals(Engine.HeardToken, CurrentToken) && Engine.Active)
                consecutiveErrors = 0;

            // 2. reached the end
            if (State == PlayState.Playing && Engine.Ended && ReferenceEquals(Engine.EndedToken, CurrentToken))
            {
                string err = Engine.HeardError;
                if (err != null && CurrentToken != null) Fail(CurrentToken, err);
                else Advance(true);
                return;
            }

            // 3. pre-buffer the next track ~15 s before the end
            if (Cfg.Gapless && State == PlayState.Playing && !LoopOn && Cfg.Repeat != RepeatMode.One && prepared == null && !preparing && CurrentToken != null)
            {
                double d = Duration, p = Position;
                if (d > 0 && d - p < 15 && d - p > 0.5) PrepareNext();
            }

            // 4. output device changed its sample rate: reopen at the same spot
            if (Engine.RateChanged)
            {
                Engine.RateChanged = false;
                if (Current != null && CurrentList != null && State != PlayState.Stopped)
                {
                    int i = CurrentList.Items.IndexOf(Current);
                    if (i >= 0) Play(CurrentList, i, Position, State == PlayState.Paused);
                }
            }

            // 5. ffmpeg reports duration a moment after opening
            if (CurrentToken?.Decoder != null && Current != null && Current.Duration <= 0 && CurrentToken.Decoder.Duration > 0)
            {
                Current.Duration = CurrentToken.Decoder.Duration;
                if (CurrentList != null) CurrentList.Dirty = true;
                TrackChanged?.Invoke();
            }
        }

        // ================================================================ options

        public void SetVolume(double v) { Cfg.Volume = Math.Max(0, Math.Min(1, v)); Engine.Volume = (float)Cfg.Volume; SettingsDirty = true; }
        public void SetMuted(bool m) { Cfg.Muted = m; Engine.Muted = m; SettingsDirty = true; }
        public void SetShuffle(bool on) { Cfg.Shuffle = on; CancelPrepared(); SettingsDirty = true; if (on && CurrentList != null) foreach (var t in CurrentList.Items) t.Played = t == Current; }
        public void SetRepeat(RepeatMode m) { Cfg.Repeat = m; Engine.RepeatOne = m == RepeatMode.One; CancelPrepared(); SettingsDirty = true; }
        public void SetDevice(string id) { Cfg.OutputDevice = id ?? ""; Engine.SetDevice(Cfg.OutputDevice); SettingsDirty = true; }

        public void PlaylistEdited(Playlist pl)
        {
            pl.Dirty = true;
            if (prepared != null && prepared.List == pl) CancelPrepared(); // the "next" track may have changed
            Meta.Enqueue(pl.Items);
        }

        // ================================================================ A-B loop & sections

        public void SetA(double t = double.NaN)
        {
            if (Current == null) return;
            LoopA = Math.Max(0, double.IsNaN(t) ? Position : t);
            if (LoopB >= 0 && LoopB <= LoopA + 0.05) { LoopB = -1; LoopOn = false; }
            ApplyLoop();
        }

        public void SetB(double t = double.NaN)
        {
            if (Current == null) return;
            double b = double.IsNaN(t) ? Position : t;
            if (LoopA < 0) LoopA = 0;
            if (b <= LoopA + 0.05) { Say("B must come after A"); return; }
            LoopB = b;
            LoopOn = true;
            ApplyLoop();
        }

        public void ToggleLoop()
        {
            if (LoopA >= 0 && LoopB > LoopA) { LoopOn = !LoopOn; ApplyLoop(); }
            else if (LoopA < 0) SetA();
            else SetB();
        }

        public void ClearLoop()
        {
            LoopA = LoopB = -1; LoopOn = false;
            ApplyLoop();
        }

        void ClearLoopSilently()
        {
            if (LoopA < 0 && LoopB < 0 && !LoopOn) return;
            LoopA = LoopB = -1; LoopOn = false;
            LoopChanged?.Invoke();
        }

        public void NudgeLoop(bool a, double delta)
        {
            if (a && LoopA >= 0) { LoopA = Math.Max(0, LoopA + delta); if (LoopB >= 0 && LoopA >= LoopB - 0.05) LoopA = LoopB - 0.05; }
            else if (!a && LoopB >= 0) { LoopB = Math.Max(LoopA + 0.05, LoopB + delta); double d = Duration; if (d > 0) LoopB = Math.Min(LoopB, d); }
            ApplyLoop();
        }

        void ApplyLoop()
        {
            Engine.SetLoop(LoopOn, LoopA, LoopB);
            if (LoopOn) CancelPrepared();
            LoopChanged?.Invoke();
        }

        public void PlaySection(Section s)
        {
            if (Current == null) return;
            LoopA = s.A; LoopB = s.B; LoopOn = true;
            Engine.SetLoop(true, s.A, s.B);
            CancelPrepared();
            Seek(s.A);
            if (State == PlayState.Paused) PlayPause();
            LoopChanged?.Invoke();
        }

        public List<Section> CurrentSections { get { return Current != null ? Sections.Get(Current.Location) : null; } }

        public Section SaveSection(string name)
        {
            if (Current == null || LoopA < 0 || LoopB <= LoopA) return null;
            var list = Sections.GetOrCreate(Current.Location);
            var s = new Section { Name = string.IsNullOrWhiteSpace(name) ? "Section " + (list.Count + 1) : name.Trim(), A = LoopA, B = LoopB };
            list.Add(s);
            list.Sort((x, y) => x.A.CompareTo(y.A));
            Sections.Dirty = true;
            LoopChanged?.Invoke();
            return s;
        }

        public void DeleteSection(Section s)
        {
            var l = CurrentSections;
            if (l != null && l.Remove(s)) { Sections.Dirty = true; LoopChanged?.Invoke(); }
        }

        // ================================================================ video

        public void AttachSurface(VideoSurface s) { surface = s; }

        public void SurfaceShown(bool shown)
        {
            if (surfaceShown == shown) return;
            surfaceShown = shown;
            RefreshVideo();
        }

        /// (Re)starts or stops the picture to match the settings, the surface size and visibility.
        public void RefreshVideo()
        {
            if (CurrentToken == null || State == PlayState.Stopped || State == PlayState.Loading) { StopVideo(); return; }
            var tok = CurrentToken;
            if (!VideoWanted(tok.Track)) { StopVideo(); if (surface != null) { surface.Clear(); surface.Placeholder = VideoHint(tok.Track); } return; }
            if (!tok.Track.IsLocal && (tok.Media == null || tok.Media.VideoUrl == null))
            {
                // playing audio-only: fetch the picture stream without touching the audio
                var t = tok.Track;
                if (surface != null) surface.Placeholder = "Loading video...";
                Task.Run(() => Online.Resolve(t, true, true, CancellationToken.None)).ContinueWith(task => OnUi(() =>
                {
                    if (CurrentToken != tok || task.Status != TaskStatus.RanToCompletion) return;
                    if (task.Result.VideoUrl == null) { if (surface != null) surface.Placeholder = "No video stream"; return; }
                    if (tok.Media == null) tok.Media = task.Result;
                    else tok.Media.VideoUrl = task.Result.VideoUrl;
                    StartVideo(tok, Position);
                }), TaskScheduler.Default);
                return;
            }
            StartVideo(tok, Position);
        }

        void StartVideo(PlayToken tok, double at)
        {
            StopVideo();
            if (surface == null) return;
            if (!VideoWanted(tok.Track)) { surface.Placeholder = VideoHint(tok.Track); surface.Clear(); return; }
            string url = tok.Track.IsLocal ? tok.Track.Location : tok.Media?.VideoUrl;
            if (url == null) { if (!tok.Track.IsLocal) RefreshVideoLater(); return; }
            var sz = surface.ClientSize; // decoded at the size it is shown (VideoMaxHeight limits the stream picked online)
            if (sz.Width < 64 || sz.Height < 36) return;
            surface.Placeholder = "";
            video = new VideoDecoder(Tools.Ffmpeg, url, tok.Media?.Headers, !tok.Track.IsLocal, surface, () => Engine.PositionFor(tok), at,
                                     tok.Media != null ? tok.Media.Fps : 0, Cfg.VideoFps, sz);
        }

        public string VideoInfo { get { var v = video; return v != null ? v.Describe : null; } }

        void RefreshVideoLater()
        {
            var t = new System.Windows.Forms.Timer { Interval = 50 };
            t.Tick += delegate { t.Dispose(); RefreshVideo(); };
            t.Start();
        }

        void StopVideo()
        {
            var v = video;
            video = null;
            v?.Dispose();
        }

        public bool VideoActive { get { return video != null; } }

        // ================================================================ EQ (Aurelia host)

        EqState IEqHost.State { get { return Cfg.Eq; } }
        int IEqHost.DisplayRange { get { return Cfg.DisplayRange; } set { Cfg.DisplayRange = value; SettingsDirty = true; } }
        int IEqHost.AnalyzerMode { get { return Cfg.AnalyzerMode; } }
        Processor IEqHost.Dsp { get { return Engine.Dsp; } }
        int IEqHost.SampleRate { get { return Engine.SampleRate; } }
        bool IEqHost.Running { get { return Engine.Active; } }
        void IEqHost.StateEdited() { PushDsp(); SettingsDirty = true; }
        void IEqHost.MarkDirty() { SettingsDirty = true; }

        public void PushDsp() { Engine.Snapshot = new DspSnapshot(Cfg.Eq.Clone(), Cfg.EqPower); }

        public void SetEqPower(bool on) { Cfg.EqPower = on; PushDsp(); SettingsDirty = true; }

        public bool PresetModified
        {
            get
            {
                EqState p;
                if (string.IsNullOrEmpty(Cfg.PresetName) || !Cfg.Presets.TryGetValue(Cfg.PresetName, out p)) return false;
                return !p.SameAs(Cfg.Eq);
            }
        }

        public void LoadPreset(string name)
        {
            EqState p;
            if (!Cfg.Presets.TryGetValue(name, out p)) return;
            Cfg.Eq = p.Clone();
            Cfg.PresetName = name;
            PushDsp();
            SettingsDirty = true;
            EqReplaced?.Invoke();
            PresetsChanged?.Invoke();
        }

        public void SavePreset(string name)
        {
            name = Settings.CleanName(name);
            if (name.Length == 0) return;
            Cfg.Presets[name] = Cfg.Eq.Clone();
            Cfg.PresetName = name;
            SettingsDirty = true;
            PresetsChanged?.Invoke();
        }

        public void DeletePreset(string name)
        {
            if (!Cfg.Presets.Remove(name)) return;
            if (string.Equals(Cfg.PresetName, name, StringComparison.OrdinalIgnoreCase)) Cfg.PresetName = "";
            SettingsDirty = true;
            PresetsChanged?.Invoke();
        }

        public void ResetEq()
        {
            Cfg.Eq = new EqState();
            Cfg.PresetName = "";
            PushDsp();
            SettingsDirty = true;
            EqReplaced?.Invoke();
            PresetsChanged?.Invoke();
        }

        /// Imports presets (and the current curve) from an Aurelia.ini. Returns how many were added.
        public int ImportAurelia(string path)
        {
            EqState current;
            var presets = Settings.ReadAureliaPresets(path, out current);
            int added = 0;
            foreach (var kv in presets)
            {
                string name = kv.Key;
                if (Cfg.Presets.ContainsKey(name) && !Cfg.Presets[name].SameAs(kv.Value)) name = Settings.CleanName(name + " (Aurelia)");
                if (Cfg.Presets.ContainsKey(name)) continue;
                Cfg.Presets[name] = kv.Value;
                added++;
            }
            if (current != null && current.Bands.Count > 0)
            {
                bool same = false;
                foreach (var p in Cfg.Presets.Values) if (p.SameAs(current)) { same = true; break; }
                if (!same) { Cfg.Presets["Aurelia (current)"] = current; added++; }
            }
            SettingsDirty = true;
            PresetsChanged?.Invoke();
            return added;
        }

        /// Finds Aurelia.ini: next to the Aurelia.exe that starts with Windows, a running Aurelia, or %APPDATA%\Aurelia.
        public static string FindAureliaIni()
        {
            var candidates = new List<string>();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    string v = k?.GetValue("Aurelia") as string;
                    if (!string.IsNullOrEmpty(v))
                    {
                        string exe = v.StartsWith("\"") ? v.Substring(1, Math.Max(0, v.IndexOf('"', 1) - 1)) : v.Split(' ')[0];
                        candidates.Add(Path.Combine(Path.GetDirectoryName(exe) ?? "", "Aurelia.ini"));
                    }
                }
            }
            catch { }
            try
            {
                foreach (var p in Process.GetProcessesByName("Aurelia"))
                {
                    try { candidates.Add(Path.Combine(Path.GetDirectoryName(p.MainModule.FileName), "Aurelia.ini")); } catch { }
                    p.Dispose();
                }
            }
            catch { }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aurelia", "Aurelia.ini"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Aurelia", "dist", "Aurelia.ini"));
            foreach (var c in candidates) { try { if (File.Exists(c)) return c; } catch { } }
            return null;
        }

        static bool aureliaRunning;
        static int aureliaChecked = Environment.TickCount - 100000;

        /// Is the system-wide Aurelia running too? (process list is enumerated at most every 30 s)
        public static bool AureliaRunning
        {
            get
            {
                if (Environment.TickCount - aureliaChecked < 30000) return aureliaRunning;
                aureliaChecked = Environment.TickCount;
                try { var ps = Process.GetProcessesByName("Aurelia"); aureliaRunning = ps.Length > 0; foreach (var p in ps) p.Dispose(); }
                catch { aureliaRunning = false; }
                return aureliaRunning;
            }
        }

        public void Shutdown()
        {
            StopVideo();
            if (Current != null && CurrentList != null)
            {
                Cfg.ResumePlaylist = CurrentList.Id;
                Cfg.ResumeIndex = CurrentList.Items.IndexOf(Current);
                Cfg.ResumePos = State == PlayState.Stopped ? 0 : Position;
            }
            Engine.Shutdown();
            Library.SaveDirty();
            Sections.Save();
        }
    }
}
