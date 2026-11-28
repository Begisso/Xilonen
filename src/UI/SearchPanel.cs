using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// Small LRU-ish thumbnail cache filled by a few background downloads.
    sealed class ThumbCache
    {
        readonly Dictionary<string, Bitmap> map = new Dictionary<string, Bitmap>();
        readonly LinkedList<string> order = new LinkedList<string>();
        readonly HashSet<string> loading = new HashSet<string>();
        readonly SemaphoreSlim slots = new SemaphoreSlim(4);
        readonly Size size;
        public Action Loaded;

        public ThumbCache(Size s) { size = s; }

        public Bitmap Get(string url, Control ui)
        {
            if (string.IsNullOrEmpty(url)) return null;
            Bitmap b;
            lock (map) { if (map.TryGetValue(url, out b)) return b; if (!loading.Add(url)) return null; }
            Task.Run(async () =>
            {
                await slots.WaitAsync();
                Bitmap thumb = null;
                try
                {
                    var bytes = Net.GetBytes(url, 2 << 20, CancellationToken.None);
                    using (var src = Tags.FromBytes(bytes)) thumb = Fit(src);
                }
                catch { }
                finally { slots.Release(); }
                lock (map)
                {
                    loading.Remove(url);
                    if (thumb != null)
                    {
                        map[url] = thumb;
                        order.AddLast(url);
                        while (order.Count > 300) { var old = order.First.Value; order.RemoveFirst(); map[old].Dispose(); map.Remove(old); }
                    }
                }
                if (thumb != null && ui.IsHandleCreated) try { ui.BeginInvoke((MethodInvoker)delegate { Loaded?.Invoke(); }); } catch { }
            });
            return null;
        }

        Bitmap Fit(Image src)
        {
            var b = new Bitmap(size.Width, size.Height);
            using (var g = Graphics.FromImage(b))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Black);
                double s = Math.Max(size.Width / (double)src.Width, size.Height / (double)src.Height);
                int w = (int)(src.Width * s), h = (int)(src.Height * s);
                g.DrawImage(src, (size.Width - w) / 2, (size.Height - h) / 2, w, h);
            }
            return b;
        }
    }

    /// Two-line result rows with thumbnails.
    sealed class ResultList : Control
    {
        public List<SearchResult> Items = new List<SearchResult>();
        public readonly HashSet<int> Sel = new HashSet<int>();
        int top, focus = -1, hover = -1, anchor = -1;
        readonly int rowH;
        readonly ThumbCache thumbs;
        Point downAt;
        bool armed;
        public event Action<int> Activate;
        public event Action<Point> MenuRequested;
        public event Action<int> DownloadClicked;
        Point mouse = new Point(-1, -1);

        Rectangle DlRect(Rectangle row) { return new Rectangle(row.Right - Theme.S(38), row.Y + Theme.S(4), Theme.S(30), Theme.S(20)); }

        public ResultList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Bg;
            rowH = Theme.S(46);
            thumbs = new ThumbCache(new Size(Theme.S(64), Theme.S(36)));
            thumbs.Loaded = Invalidate;
        }

        public void SetItems(List<SearchResult> items)
        {
            Items = items ?? new List<SearchResult>();
            Sel.Clear();
            top = 0; focus = Items.Count > 0 ? 0 : -1; anchor = focus;
            if (focus >= 0) Sel.Add(0);
            Invalidate();
        }

        int VisibleRows { get { return Math.Max(1, ClientSize.Height / rowH); } }
        public int TopRow { get { return top; } set { top = value; Clamp(); Invalidate(); } }
        void Clamp() { top = Math.Max(0, Math.Min(top, Math.Max(0, Items.Count - VisibleRows))); }

        public List<SearchResult> Selected()
        {
            var l = new List<SearchResult>();
            for (int i = 0; i < Items.Count; i++) if (Sel.Contains(i)) l.Add(Items[i]);
            if (l.Count == 0 && focus >= 0 && focus < Items.Count) l.Add(Items[focus]);
            return l;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int last = Math.Min(Items.Count, top + VisibleRows + 1);
            bool scroll = Items.Count > VisibleRows;
            int w = ClientSize.Width - (scroll ? Theme.S(8) : 0);
            for (int i = top; i < last; i++)
            {
                var it = Items[i];
                var t = it.Track;
                var r = new Rectangle(0, (i - top) * rowH, w, rowH);
                Color bg = Sel.Contains(i) ? (Focused ? XTheme.RowSelFocus : XTheme.RowSel) : i == hover ? XTheme.RowHover : (i & 1) == 1 ? XTheme.RowAlt : BackColor;
                using (var b = new SolidBrush(bg)) g.FillRectangle(b, r);
                int x = r.X + Theme.S(8);
                var tr = new Rectangle(x, r.Y + Theme.S(5), Theme.S(64), Theme.S(36));
                Bitmap th = !t.IsLocal ? thumbs.Get(t.Thumb, this) : null;
                if (th != null) g.DrawImageUnscaled(th, tr.X, tr.Y);
                else
                {
                    using (var b = new SolidBrush(Color.FromArgb(30, 31, 36))) g.FillRectangle(b, tr);
                    XTheme.Glyph(g, t.IsLocal ? (t.IsVideo ? Ic.Video : Ic.Music) : it.IsCollection ? Ic.List : Ic.Globe, XTheme.GlyphMid, Theme.TextFaint, tr);
                }
                if (t.Duration > 0)
                {
                    string d = Fmt.Time(t.Duration);
                    var durR = new Rectangle(tr.Right - Theme.S(34), tr.Bottom - Theme.S(13), Theme.S(34), Theme.S(13));
                    using (var b = new SolidBrush(Color.FromArgb(200, 0, 0, 0))) g.FillRectangle(b, durR);
                    TextRenderer.DrawText(g, d, Theme.UITiny, durR, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                x = tr.Right + Theme.S(10);
                XTheme.DrawBadge(g, t.Source, new Rectangle(x, r.Y + Theme.S(7), Theme.S(32), Theme.S(14)));
                string title = t.DisplayTitle + (it.IsCollection ? "  ▸" : "");
                int titleRight = r.Right;
                var dr = DlRect(r);
                if (t.DlProgress >= 0 || t.DlQueued)
                {
                    Theme.Text_(g, t.DlQueued ? "…" : ((int)(t.DlProgress * 100)) + "%", Theme.UISmall, Theme.Accent, dr, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    titleRight = dr.X;
                }
                else if (!t.IsLocal && !it.IsCollection && i == hover)
                {
                    bool hot = dr.Contains(mouse);
                    if (hot) { g.SmoothingMode = SmoothingMode.AntiAlias; Theme.FillRound(g, Theme.ControlHi, dr, Theme.SF(4)); }
                    XTheme.Glyph(g, Ic.Download, XTheme.GlyphSmall, hot ? Theme.AccentHi : Theme.TextDim, dr);
                    titleRight = dr.X;
                }
                else if (t.IsLocal && t.Origin.Length > 0) { XTheme.Glyph(g, "\uE73E", XTheme.GlyphSmall, Theme.Side, dr); titleRight = dr.X; }
                Theme.Text_(g, title, Theme.UI, Theme.Text, new Rectangle(x + Theme.S(38), r.Y + Theme.S(4), titleRight - x - Theme.S(44), Theme.S(20)),
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                string info = it.Info.Length > 0 ? it.Info : t.Artist;
                Theme.Text_(g, info, Theme.UISmall, Theme.TextDim, new Rectangle(x, r.Y + Theme.S(24), r.Right - x - Theme.S(8), Theme.S(18)),
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | (t.IsLocal ? TextFormatFlags.PathEllipsis : 0));
            }
            if (scroll)
            {
                var sr = new Rectangle(ClientSize.Width - Theme.S(8), 0, Theme.S(8), ClientSize.Height);
                using (var b = new SolidBrush(Color.FromArgb(24, 25, 29))) g.FillRectangle(b, sr);
                int h = Math.Max(Theme.S(20), sr.Height * VisibleRows / Items.Count);
                int y = (int)((sr.Height - h) * (top / (double)Math.Max(1, Items.Count - VisibleRows)));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Theme.FillRound(g, Theme.ControlLine, new RectangleF(sr.X + 1, y, sr.Width - 2, h), Theme.SF(3));
            }
        }

        int RowAt(int y) { int r = top + y / rowH; return r >= 0 && r < Items.Count ? r : -1; }

        protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); top -= e.Delta / 120 * 2; Clamp(); Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            int i = RowAt(e.Y);
            if (e.X > ClientSize.Width - Theme.S(10) && Items.Count > VisibleRows)
            {
                top = (int)(e.Y / (double)ClientSize.Height * Items.Count) - VisibleRows / 2; Clamp(); Invalidate(); return;
            }
            if (i < 0) return;
            if (e.Button == MouseButtons.Left && DlRect(new Rectangle(0, (i - top) * rowH, ClientSize.Width - (Items.Count > VisibleRows ? Theme.S(8) : 0), rowH)).Contains(e.Location))
            {
                var it = Items[i];
                if ((!it.Track.IsLocal && !it.IsCollection) || it.Track.Downloading) { DownloadClicked?.Invoke(i); return; }
            }
            bool ctrl = (ModifierKeys & Keys.Control) != 0, shift = (ModifierKeys & Keys.Shift) != 0;
            if (e.Button == MouseButtons.Right)
            {
                if (!Sel.Contains(i)) { Sel.Clear(); Sel.Add(i); focus = anchor = i; }
                Invalidate();
                MenuRequested?.Invoke(e.Location);
                return;
            }
            if (shift && anchor >= 0) { Sel.Clear(); for (int k = Math.Min(anchor, i); k <= Math.Max(anchor, i); k++) Sel.Add(k); }
            else if (ctrl) { if (!Sel.Remove(i)) Sel.Add(i); anchor = i; }
            else { if (!Sel.Contains(i)) { Sel.Clear(); Sel.Add(i); } anchor = i; }
            focus = i;
            armed = e.Button == MouseButtons.Left;
            downAt = e.Location;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (armed && e.Button == MouseButtons.Left && (Math.Abs(e.Y - downAt.Y) > SystemInformation.DragSize.Height * 2 || Math.Abs(e.X - downAt.X) > SystemInformation.DragSize.Width * 2))
            {
                armed = false;
                var tracks = new List<Track>();
                foreach (var r in Selected()) if (!r.IsCollection) tracks.Add(r.Track.Clone());
                if (tracks.Count == 0) return;
                var data = new DataObject();
                data.SetData(typeof(List<Track>), tracks);
                data.SetText(tracks[0].Location);
                DoDragDrop(data, DragDropEffects.Copy);
                return;
            }
            int h = RowAt(e.Y);
            mouse = e.Location;
            if (h != hover) { hover = h; Invalidate(); }
            else if (h >= 0) Invalidate(new Rectangle(0, (h - top) * rowH, ClientSize.Width, rowH));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (armed && (ModifierKeys & (Keys.Control | Keys.Shift)) == 0) { int i = RowAt(e.Y); if (i >= 0) { Sel.Clear(); Sel.Add(i); Invalidate(); } }
            armed = false;
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            int i = RowAt(e.Y);
            if (i >= 0 && e.Button == MouseButtons.Left) Activate?.Invoke(i);
        }

        protected override bool IsInputKey(Keys k)
        {
            Keys c = k & Keys.KeyCode;
            return c == Keys.Up || c == Keys.Down || c == Keys.PageUp || c == Keys.PageDown || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Items.Count == 0) return;
            int f = Math.Max(0, focus);
            switch (e.KeyCode)
            {
                case Keys.Up: f--; break;
                case Keys.Down: f++; break;
                case Keys.PageUp: f -= VisibleRows; break;
                case Keys.PageDown: f += VisibleRows; break;
                case Keys.Enter: if (focus >= 0) Activate?.Invoke(focus); e.Handled = true; return;
                case Keys.A: if (e.Control) { for (int i = 0; i < Items.Count; i++) Sel.Add(i); Invalidate(); e.Handled = true; } return;
                default: return;
            }
            f = Math.Max(0, Math.Min(Items.Count - 1, f));
            if (!e.Shift) { Sel.Clear(); anchor = f; }
            else { Sel.Clear(); for (int k = Math.Min(anchor, f); k <= Math.Max(anchor, f); k++) Sel.Add(k); }
            Sel.Add(f);
            focus = f;
            if (f < top) top = f; else if (f >= top + VisibleRows) top = f - VisibleRows + 1;
            Clamp();
            Invalidate();
            e.Handled = true;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Clamp(); }
    }

    /// Search: Everything (local) and online services; results can be played right away or added to playlists.
    sealed class SearchPanel : Control
    {
        readonly Player player;
        readonly WidgetHost top;
        readonly Button_ sourceBtn;
        readonly IconButton goBtn, linkBtn;
        public readonly DarkTextBox Query = new DarkTextBox { Cue = "Search..." };
        public readonly ResultList Results = new ResultList { Dock = DockStyle.Fill };
        readonly WidgetHost status;
        readonly Button_ actionBtn, addAllBtn;
        string statusText = "";
        bool statusWarn;
        Action statusAction;
        CancellationTokenSource cts;
        EverythingClient everything;
        readonly LocalIndex index = new LocalIndex();
        Provider provider;
        public Func<Playlist> ActivePlaylist;
        public Action<List<Track>, bool> AddTracks;       // tracks, play first
        public Action<List<Track>> Listen;                // play as a temporary queue
        public Action<Tools.Kind> InstallTool;
        public Action<Track> Download;                    // start (or cancel a running) download

        public SearchPanel(Player p)
        {
            player = p;
            BackColor = Theme.Bg;
            provider = (Provider)Math.Max(0, Math.Min((int)Provider.AllOnline, p.Cfg.SearchSource));
            top = new WidgetHost { Dock = DockStyle.Top, Height = Theme.S(44), BackColor = Theme.Bg };
            sourceBtn = top.Add(new Button_ { DropArrow = true, Tip = "Where to search" });
            sourceBtn.Click = SourceMenu;
            goBtn = top.Add(new IconButton { Glyph = Ic.Search, Tip = "Search (Enter)" });
            goBtn.Click = Run;
            linkBtn = top.Add(new IconButton { Glyph = Ic.Link, Tip = "Add a link (YouTube, archive.org, any site yt-dlp supports, direct stream)  Ctrl+L" });
            linkBtn.Click = () => AddLink(null);
            top.Controls.Add(Query);
            top.Resize += delegate { LayoutTop(); };
            Query.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; Run(); }
                else if (e.KeyCode == Keys.Down) { e.Handled = e.SuppressKeyPress = true; Results.Focus(); }
            };

            status = new WidgetHost { Dock = DockStyle.Top, Height = Theme.S(28), BackColor = Theme.Bg };
            actionBtn = status.Add(new Button_ { Visible = false });
            actionBtn.Click = () => statusAction?.Invoke();
            addAllBtn = status.Add(new Button_ { Text = "Add all", Visible = false, Tip = "Add every result to the current playlist" });
            addAllBtn.Click = () => Add(Results.Items, false);
            status.Resize += delegate { LayoutStatus(); };
            status.Paint += (s, e) =>
            {
                int right = actionBtn.Visible ? actionBtn.Bounds.X : addAllBtn.Visible ? addAllBtn.Bounds.X : status.Width;
                Theme.Text_(e.Graphics, statusText, Theme.UISmall, statusWarn ? Theme.Warn : Theme.TextFaint,
                            new Rectangle(Theme.S(10), 0, right - Theme.S(16), status.Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            };

            Controls.Add(Results);
            Controls.Add(status);
            Controls.Add(top);
            Results.Activate += i => { if (i >= 0 && i < Results.Items.Count) Play(new List<SearchResult> { Results.Items[i] }); };
            Results.MenuRequested += ResultsMenu;
            Results.DownloadClicked += i => { if (i >= 0 && i < Results.Items.Count) Download?.Invoke(Results.Items[i].Track); };
            Results.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Insert || (e.KeyCode == Keys.Enter && e.Control)) { Add(Results.Selected(), false); e.Handled = true; }
            };
            SyncSource();
            SetStatus(Hint(), false, null, null);
        }

        string Hint()
        {
            switch (provider)
            {
                case Provider.Everything: return "Everything: instant search over all your drives (e.g.  artist album  |  title flac)";
                case Provider.AllOnline: return "YouTube + YouTube Music + Audius + Internet Archive at once. Double-click = listen, Ins = add, ↓ = download";
                default: return Online.ProviderNames[(int)provider] + ": double-click to listen, drag into a playlist or Ins to add, ↓ on a row to download";
            }
        }

        void LayoutTop()
        {
            int h = top.Height, y = Theme.S(8), bh = Theme.S(28);
            sourceBtn.Bounds = new Rectangle(Theme.S(8), y, Theme.S(150), bh);
            linkBtn.Bounds = new Rectangle(top.Width - Theme.S(36), y, Theme.S(30), bh);
            goBtn.Bounds = new Rectangle(linkBtn.Bounds.X - Theme.S(32), y, Theme.S(30), bh);
            int qx = sourceBtn.Bounds.Right + Theme.S(6);
            Query.Bounds = new Rectangle(qx, y + (bh - Query.Height) / 2, Math.Max(40, goBtn.Bounds.X - qx - Theme.S(4)), Query.Height);
            top.Invalidate();
        }

        void LayoutStatus()
        {
            int bh = Theme.S(22), y = (status.Height - bh) / 2;
            int x = status.Width - Theme.S(8);
            if (addAllBtn.Visible) { addAllBtn.Bounds = new Rectangle(x - Theme.S(70), y, Theme.S(70), bh); x = addAllBtn.Bounds.X - Theme.S(6); }
            if (actionBtn.Visible)
            {
                int w;
                using (var g = status.CreateGraphics()) w = TextRenderer.MeasureText(g, actionBtn.Text, Theme.UI).Width + Theme.S(20);
                actionBtn.Bounds = new Rectangle(x - w, y, w, bh);
            }
            status.Invalidate();
        }

        void SetStatus(string text, bool warn, string action, Action act)
        {
            statusText = text ?? "";
            statusWarn = warn;
            statusAction = act;
            actionBtn.Text = action ?? "";
            actionBtn.Visible = action != null;
            addAllBtn.Visible = Results.Items.Count > 0 && action == null;
            LayoutStatus();
        }

        void SyncSource()
        {
            sourceBtn.Text = provider == Provider.Everything ? "Everything" : Online.ProviderNames[(int)provider];
            Query.Cue = provider == Provider.Everything ? "Search files with Everything..." : "Search " + Online.ProviderNames[(int)provider] + "...";
            top.Invalidate();
        }

        void SourceMenu()
        {
            var m = XTheme.Menu();
            for (int i = 0; i < Online.ProviderNames.Length; i++)
            {
                var pv = (Provider)i;
                if (i == 1 || i == (int)Provider.AllOnline) m.Items.Add(new ToolStripSeparator());
                string label = Online.ProviderNames[i] + (Online.NeedsYtDlp(pv) && !player.Tools.HasYtDlp ? "   (needs yt-dlp)" : "");
                m.Items.Add(XTheme.Check(label, pv == provider, delegate
                {
                    provider = pv;
                    player.Cfg.SearchSource = (int)pv;
                    player.SettingsDirty = true;
                    SyncSource();
                    if (Query.Text.Trim().Length > 0) Run(); else SetStatus(Hint(), false, null, null);
                }));
            }
            if (provider == Provider.Everything)
            {
                m.Items.Add(new ToolStripSeparator());
                m.Items.Add(XTheme.Check("Include video files", player.Cfg.EverythingVideo, delegate { player.Cfg.EverythingVideo = !player.Cfg.EverythingVideo; player.SettingsDirty = true; }));
            }
            XTheme.Popup(top, m, new Point(sourceBtn.Bounds.X, sourceBtn.Bounds.Bottom + 2));
        }

        public void FocusQuery() { Query.Focus(); Query.SelectAll(); }

        public void SetProvider(Provider p) { provider = p; SyncSource(); }

        // ---------------------------------------------------------------- searching

        /// n results; 'more' = the same query again with a bigger n ("More results"), keeping the scroll position.
        void Run(int n, bool more)
        {
            string q = more && lastQuery != null ? lastQuery : Query.Text.Trim();
            if (q.Length == 0) { Query.Focus(); return; }
            if (!more && Sources.IsUrl(q)) { AddLink(q); return; }
            cts?.Cancel();
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            if (!more && provider == Provider.Everything) { RunEverything(q, ct); return; }
            var prov = more ? lastProvider : provider;
            if (Online.NeedsYtDlp(prov) && !player.Tools.HasYtDlp)
            {
                SetStatus(Online.ProviderNames[(int)prov] + " search needs yt-dlp (free, ~24 MB).", true, "Install yt-dlp", () => InstallTool?.Invoke(Tools.Kind.YtDlp));
                return;
            }
            SetStatus((more ? "Loading up to " + n + " results from " : "Searching ") + Online.ProviderNames[(int)prov] + "...", false, null, null);
            var sw = Stopwatch.StartNew();
            string warning = null;
            Task.Run(() => Online.Search(prov, q, n, ct, w => warning = w), ct).ContinueWith(task => Ui(() =>
            {
                if (ct.IsCancellationRequested) return;
                if (task.IsFaulted)
                {
                    if (!more) Results.SetItems(new List<SearchResult>());
                    string msg = Online.Short(task.Exception);
                    if (msg.Contains("yt-dlp is not installed")) SetStatus(msg, true, "Install yt-dlp", () => InstallTool?.Invoke(Tools.Kind.YtDlp));
                    else if ((prov == Provider.YouTube || prov == Provider.YouTubeMusic || prov == Provider.AllOnline) &&
                             (msg.Contains("JavaScript") || msg.Contains("js runtime") || msg.Contains("n challenge")) && player.Tools.Deno == null)
                        SetStatus(msg, true, "Install Deno", () => InstallTool?.Invoke(Tools.Kind.Deno));
                    else SetStatus(msg, true, null, null);
                    return;
                }
                int top0 = more ? Results.TopRow : 0;
                Results.SetItems(task.Result);
                if (more) Results.TopRow = top0;
                lastQuery = q; lastProvider = prov; lastCount = n;
                bool canMore = task.Result.Count >= n * 0.7 && n < MaxResults;
                string text = task.Result.Count + " results from " + Online.ProviderNames[(int)prov] + " in " + (sw.ElapsedMilliseconds / 1000.0).ToString("0.0") + " s" +
                              (warning != null ? "   ·   " + warning : "");
                if (canMore) SetStatus(text, warning != null, "More results", () => Run(Math.Min(MaxResults, lastCount * 2), true));
                else SetStatus(text, warning != null, null, null);
            }), TaskScheduler.Default);
        }

        const int MaxResults = 300;
        string lastQuery;
        Provider lastProvider;
        int lastCount;

        public void Run() { Run(player.Cfg.ResultsPerSearch, false); }

        void RunEverything(string q, CancellationToken ct)
        {
            bool vid = player.Cfg.EverythingVideo;
            string query = q + " " + Media.EverythingExtFilter(vid);
            if (EverythingClient.IsRunning)
            {
                try
                {
                    if (everything == null) everything = new EverythingClient();
                    var sw = Stopwatch.StartNew();
                    SetStatus("Searching with Everything...", false, null, null);
                    everything.Query(query, 1000, ct).ContinueWith(task =>
                    {
                        if (ct.IsCancellationRequested) return;
                        if (task.IsFaulted) { SetStatus("Everything: " + Online.Short(task.Exception), true, null, null); return; }
                        if (task.IsCanceled) return;
                        Results.SetItems(task.Result);
                        SetStatus(task.Result.Count + (task.Result.Count >= 1000 ? "+" : "") + " files found by Everything in " + sw.ElapsedMilliseconds + " ms", false, null, null);
                    }, TaskScheduler.FromCurrentSynchronizationContext());
                    return;
                }
                catch (Exception ex) { SetStatus("Everything: " + ex.Message, true, null, null); }
            }
            // fallback: library folder index
            string exe = EverythingClient.FindInstall();
            Action fallback = () =>
            {
                var res = index.Search(q, 1000, vid);
                Results.SetItems(res);
                string why = exe != null ? "Everything isn't running" : "Everything isn't installed";
                SetStatus(why + " - searched " + index.Count + " files in your library folders instead (" + res.Count + " found).", true,
                          exe != null ? "Start Everything" : "Get Everything",
                          () =>
                          {
                              if (exe != null)
                              {
                                  EverythingClient.Start();
                                  SetStatus("Starting Everything...", false, null, null);
                                  var t = new System.Windows.Forms.Timer { Interval = 1800 };
                                  t.Tick += delegate { t.Dispose(); Run(); };
                                  t.Start();
                              }
                              else { try { Process.Start("https://www.voidtools.com/downloads/"); } catch { } }
                          });
            };
            if (index.Ready) { fallback(); return; }
            SetStatus("Indexing your library folders (" + string.Join(", ", player.Cfg.LibraryFolders) + ")...", false, null, null);
            index.EnsureScanned(player.Cfg.LibraryFolders, false).ContinueWith(_ => Ui(() => { if (!ct.IsCancellationRequested) fallback(); }), TaskScheduler.Default);
        }

        public void RescanLibrary() { index.EnsureScanned(player.Cfg.LibraryFolders, true); }

        void Ui(Action a) { if (IsHandleCreated && !IsDisposed) try { BeginInvoke(a); } catch { } }

        // ---------------------------------------------------------------- results -> playlist

        /// Expands collections (albums, archive items) in the background, then calls back on the UI thread.
        void Resolve(List<SearchResult> items, Action<List<Track>> done)
        {
            var plain = new List<Track>();
            var collections = new List<SearchResult>();
            foreach (var r in items) { if (r.IsCollection) collections.Add(r); else plain.Add(r.Track.Clone()); }
            if (collections.Count == 0) { done(plain); return; }
            SetStatus("Opening " + (collections.Count == 1 ? "\"" + Fmt.Trunc(collections[0].Track.DisplayTitle, 50) + "\"" : collections.Count + " albums") + "...", false, null, null);
            Task.Run(() =>
            {
                var all = new List<Track>();
                foreach (var r in items)
                {
                    if (!r.IsCollection) { all.Add(r.Track.Clone()); continue; }
                    var expanded = Online.Expand(r.Track.Location, CancellationToken.None);
                    foreach (var t in expanded) { if (string.IsNullOrEmpty(t.Thumb)) t.Thumb = r.Track.Thumb; if (string.IsNullOrEmpty(t.Album)) t.Album = r.Track.Title; }
                    all.AddRange(expanded);
                }
                return all;
            }).ContinueWith(task => Ui(() =>
            {
                if (task.IsFaulted) { SetStatus(Online.Short(task.Exception), true, null, null); return; }
                SetStatus(task.Result.Count + " tracks", false, null, null);
                done(task.Result);
            }), TaskScheduler.Default);
        }

        void Play(List<SearchResult> items) { Resolve(items, tracks => { if (tracks.Count > 0) Listen?.Invoke(tracks); }); }
        void Add(List<SearchResult> items, bool play) { Resolve(items, tracks => { if (tracks.Count > 0) AddTracks?.Invoke(tracks, play); }); }

        void ResultsMenu(Point at)
        {
            var sel = Results.Selected();
            if (sel.Count == 0) return;
            var m = XTheme.Menu();
            var listen = Theme.Item("Listen" + (sel.Count > 1 ? " (" + sel.Count + ")" : ""), delegate { Play(sel); });
            listen.Font = Theme.UIBold;
            m.Items.Add(listen);
            m.Items.Add(Theme.Item("Add to current playlist", delegate { Add(sel, false); }));
            m.Items.Add(Theme.Item("Add and play", delegate { Add(sel, true); }));
            var dl = sel.FindAll(r => !r.IsCollection && !r.Track.IsLocal);
            if (dl.Count > 0)
                m.Items.Add(Theme.Item("Download" + (dl.Count > 1 ? " (" + dl.Count + ")" : ""), delegate { foreach (var r in dl) Download?.Invoke(r.Track); }));
            var to = XTheme.Sub("Add to playlist");
            foreach (var pl in player.Library.Lists)
            {
                var target = pl;
                to.DropDownItems.Add(Theme.Item(pl.Name, delegate
                {
                    Resolve(sel, tracks => { target.Items.AddRange(tracks); player.PlaylistEdited(target); SetStatus("Added " + tracks.Count + " to " + target.Name, false, null, null); });
                }));
            }
            m.Items.Add(to);
            m.Items.Add(new ToolStripSeparator());
            var first = sel[0].Track;
            if (first.IsLocal)
            {
                m.Items.Add(Theme.Item("Show in Explorer", delegate { try { Process.Start("explorer.exe", "/select,\"" + first.Location + "\""); } catch { } }));
                m.Items.Add(Theme.Item("Copy path", delegate { try { Clipboard.SetText(first.Location); } catch { } }));
            }
            else
            {
                m.Items.Add(Theme.Item("Open in browser", delegate { try { Process.Start(first.Location); } catch { } }));
                m.Items.Add(Theme.Item("Copy link", delegate { try { Clipboard.SetText(first.Location); } catch { } }));
            }
            XTheme.Popup(Results, m, at);
        }

        /// Adds a pasted link (single video/track, playlist, album, archive item, direct stream).
        public void AddLink(string url)
        {
            if (url == null)
            {
                string clip = "";
                try { clip = Clipboard.GetText().Trim(); } catch { }
                url = InputBox.Ask(FindForm(), "Add link", "YouTube / SoundCloud / Bandcamp / archive.org / any page yt-dlp supports, or a direct stream URL:",
                                   Sources.IsUrl(clip) ? clip : "");
                if (string.IsNullOrWhiteSpace(url)) return;
            }
            url = url.Trim();
            if (!Sources.IsUrl(url)) { SetStatus("That doesn't look like a link", true, null, null); return; }
            var kind = Sources.Detect(url);
            bool needsYt = kind != SourceKind.Stream && kind != SourceKind.Archive && !url.StartsWith("https://api.audius.co/", StringComparison.OrdinalIgnoreCase);
            if (needsYt && !player.Tools.HasYtDlp)
            {
                SetStatus("Links from " + Sources.Name(kind) + " need yt-dlp.", true, "Install yt-dlp", () => InstallTool?.Invoke(Tools.Kind.YtDlp));
                return;
            }
            SetStatus("Reading " + Fmt.Trunc(url, 80) + "...", false, null, null);
            Task.Run(() => Online.Expand(url, CancellationToken.None)).ContinueWith(task => Ui(() =>
            {
                if (task.IsFaulted) { SetStatus(Online.Short(task.Exception), true, null, null); return; }
                var tracks = task.Result;
                if (tracks.Count == 0) { SetStatus("Nothing playable found at that link", true, null, null); return; }
                AddTracks?.Invoke(tracks, false);
                SetStatus("Added " + tracks.Count + " track" + (tracks.Count == 1 ? "" : "s") + " from " + Sources.Name(tracks[0].Source), false, null, null);
            }), TaskScheduler.Default);
        }

        public void ShowMessage(string text, bool warn) { SetStatus(text, warn, null, null); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { everything?.Dispose(); cts?.Cancel(); }
            base.Dispose(disposing);
        }
    }
}
