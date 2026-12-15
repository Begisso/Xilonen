using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// AIMP-style mini player: a small borderless always-on-top strip. Snaps to screen edges; when docked to the top
    /// edge it slides away and comes back when the mouse touches the edge.
    sealed class MiniPlayer : Form
    {
        readonly Player player;
        readonly MiniHost host;
        readonly Timer timer = new Timer();
        Rectangle shownBounds;
        bool hidden;
        int outsideSince;
        public Action RestoreClick, ExitClick;
        public Action<Point> MenuClick;

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        public MiniPlayer(Player p)
        {
            player = p;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = p.Cfg.MiniTopmost;
            Text = "Xilonen mini player";
            BackColor = Theme.Bar;
            Size = new Size(Theme.S(440), Theme.S(66));
            host = new MiniHost(this, p) { Dock = DockStyle.Fill };
            Controls.Add(host);
            var wa = Screen.PrimaryScreen.WorkingArea;
            var loc = new Point(wa.Right - Width - Theme.S(24), wa.Bottom - Height - Theme.S(24));
            if (p.Cfg.MiniX != int.MinValue)
            {
                var r = new Rectangle(p.Cfg.MiniX, p.Cfg.MiniY, Width, Height);
                foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(r)) { loc = r.Location; break; }
            }
            Location = loc;
            shownBounds = Bounds;
            timer.Interval = 100;
            timer.Tick += delegate { Tick(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;          // WS_EX_TOOLWINDOW: no Alt+Tab entry
                cp.ClassStyle |= 0x20000;    // CS_DROPSHADOW
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public void ShowMini()
        {
            TopMost = player.Cfg.MiniTopmost;
            hidden = false;
            bool onScreen = false;
            foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(shownBounds)) { onScreen = true; break; }
            if (!onScreen)
            {
                var wa = Screen.PrimaryScreen.WorkingArea;
                shownBounds = new Rectangle(wa.Right - Width - Theme.S(24), wa.Bottom - Height - Theme.S(24), Width, Height);
            }
            Bounds = shownBounds;
            Show();
            host.Sync();
            timer.Start();
        }

        public void HideMini()
        {
            timer.Stop();
            if (hidden) { Bounds = shownBounds; hidden = false; }
            Hide();
        }

        public void Sync() { if (Visible) host.Sync(); }

        public void BeginDrag()
        {
            if (hidden) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, (IntPtr)2 /* HTCAPTION */, IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOVING = 0x0216, WM_EXITSIZEMOVE = 0x0232;
            if (m.Msg == WM_MOVING)
            {
                // snap to the edges of the work area
                var r = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
                int snap = Theme.S(14), w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (Math.Abs(r.Left - wa.Left) < snap) r.Left = wa.Left;
                if (Math.Abs(wa.Right - r.Right) < snap) r.Left = wa.Right - w;
                if (Math.Abs(r.Top - wa.Top) < snap) r.Top = wa.Top;
                if (Math.Abs(wa.Bottom - r.Bottom) < snap) r.Top = wa.Bottom - h;
                r.Right = r.Left + w; r.Bottom = r.Top + h;
                Marshal.StructureToPtr(r, m.LParam, false);
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WM_EXITSIZEMOVE)
            {
                shownBounds = Bounds;
                player.Cfg.MiniX = Left; player.Cfg.MiniY = Top;
                player.SettingsDirty = true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        bool DockedTop { get { var wa = Screen.FromRectangle(shownBounds).WorkingArea; return shownBounds.Top <= wa.Top; } }

        void Tick()
        {
            host.TickPosition();
            if (!player.Cfg.MiniAutoHide || !DockedTop) { if (hidden) { Bounds = shownBounds; hidden = false; } return; }
            var cur = Cursor.Position;
            bool inside = (hidden ? Bounds : shownBounds).Contains(cur) || (MouseButtons != MouseButtons.None && !hidden);
            if (inside)
            {
                outsideSince = 0;
                if (hidden) { Bounds = shownBounds; hidden = false; }
            }
            else if (!hidden)
            {
                if (outsideSince == 0) outsideSince = Environment.TickCount;
                else if (Environment.TickCount - outsideSince > 1200)
                {
                    var wa = Screen.FromRectangle(shownBounds).WorkingArea;
                    Bounds = new Rectangle(shownBounds.X, wa.Top - shownBounds.Height + Theme.S(4), shownBounds.Width, shownBounds.Height);
                    hidden = true;
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideMini(); RestoreClick?.Invoke(); return; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }

        sealed class MiniHost : WidgetHost
        {
            readonly MiniPlayer form;
            readonly Player player;
            readonly IconButton prev, play, next, restore, close;
            Rectangle coverRect, textRect, barRect;
            Bitmap cover;
            int marquee, marqueeTick;

            public MiniHost(MiniPlayer f, Player p)
            {
                form = f; player = p;
                BackColor = Theme.Bar;
                prev = Add(new IconButton { Glyph = Ic.Prev, Round = true, Tip = "Previous" });
                prev.Click = () => player.Prev();
                play = Add(new IconButton { Glyph = Ic.Play, Primary = true, GlyphFont = XTheme.GlyphSmall, Tip = "Play / pause" });
                play.Click = () => { player.PlayPause(); Sync(); };
                next = Add(new IconButton { Glyph = Ic.Next, Round = true, Tip = "Next" });
                next.Click = () => player.Next();
                restore = Add(new IconButton { Glyph = Ic.Restore, Tip = "Restore the main window (double-click)" });
                restore.Click = () => form.RestoreClick?.Invoke();
                close = Add(new IconButton { Glyph = Ic.Close, Tip = "Close the mini player" });
                close.Click = () => { form.HideMini(); form.RestoreClick?.Invoke(); };
            }

            public void SetCover(Bitmap b) { cover = b; Invalidate(coverRect); }

            public void Sync()
            {
                play.Glyph = player.ShowsPause ? Ic.Pause : Ic.Play;
                marquee = 0;
                Invalidate();
            }

            public void TickPosition()
            {
                Invalidate(barRect);
                // slow marquee for long titles
                if (Environment.TickCount - marqueeTick > 60) { marqueeTick = Environment.TickCount; marquee++; Invalidate(textRect); }
            }

            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                if (close == null) return;
                int h = Height - Theme.S(4);
                coverRect = new Rectangle(Theme.S(8), Theme.S(8), h - Theme.S(12), h - Theme.S(12));
                int bs = Theme.S(28), y = (h - bs) / 2;
                close.Bounds = new Rectangle(Width - Theme.S(26), Theme.S(4), Theme.S(22), Theme.S(22));
                restore.Bounds = new Rectangle(Width - Theme.S(26), Theme.S(30), Theme.S(22), Theme.S(22));
                int x = restore.Bounds.X - Theme.S(6);
                next.Bounds = new Rectangle(x - bs, y, bs, bs); x -= bs + Theme.S(2);
                play.Bounds = new Rectangle(x - Theme.S(32), y - Theme.S(2), Theme.S(32), Theme.S(32)); x -= Theme.S(34);
                prev.Bounds = new Rectangle(x - bs, y, bs, bs); x -= bs + Theme.S(8);
                textRect = new Rectangle(coverRect.Right + Theme.S(10), Theme.S(8), Math.Max(10, x - coverRect.Right - Theme.S(10)), h - Theme.S(16));
                barRect = new Rectangle(0, Height - Theme.S(4), Width, Theme.S(4));
                Invalidate();
            }

            protected override void HostMouseDown(MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right) { form.MenuClick?.Invoke(e.Location); return; }
                if (barRect.Contains(e.Location) || e.Y >= Height - Theme.S(8))
                {
                    double d = player.Duration;
                    if (d > 0) player.Seek(d * e.X / (double)Width);
                    return;
                }
                if (e.Button == MouseButtons.Left && e.Clicks == 1) form.BeginDrag();
            }

            protected override void HostDoubleClick(MouseEventArgs e) { form.RestoreClick?.Invoke(); }

            protected override void HostWheel(MouseEventArgs e) { player.SetVolume(player.Cfg.Volume + e.Delta / 120.0 * 0.04); }

            protected override void PaintBackground(Graphics g)
            {
                g.Clear(Theme.Bar);
                using (var pen = new Pen(Theme.BarLine)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var img = form.Cover ?? XTheme.Logo;
                using (var path = Theme.Round(coverRect, Theme.SF(5)))
                {
                    var clip = g.Clip;
                    g.SetClip(path);
                    using (var b = new SolidBrush(Color.FromArgb(14, 14, 16))) g.FillPath(b, path);
                    if (form.Cover != null)
                    {
                        double s = Math.Max(coverRect.Width / (double)img.Width, coverRect.Height / (double)img.Height);
                        int w = (int)(img.Width * s), hh = (int)(img.Height * s);
                        g.DrawImage(img, coverRect.X + (coverRect.Width - w) / 2, coverRect.Y + (coverRect.Height - hh) / 2, w, hh);
                    }
                    else g.DrawImage(img, Rectangle.Inflate(coverRect, -Theme.S(4), -Theme.S(4)));
                    g.Clip = clip;
                }
                var t = player.Current;
                string title = t != null ? t.DisplayTitle : "Xilonen";
                string sub = t != null ? (t.Artist.Length > 0 ? t.Artist : Sources.Name(t.Source)) : "Nothing playing";
                var tr = new Rectangle(textRect.X, textRect.Y, textRect.Width, Theme.S(22));
                int tw = TextRenderer.MeasureText(g, title, Theme.UIBold).Width;
                if (tw > tr.Width)
                {
                    // marquee
                    int span = tw + Theme.S(40);
                    int off = (marquee * Theme.S(1)) % span;
                    var clip = g.Clip;
                    g.SetClip(tr);
                    TextRenderer.DrawText(g, title, Theme.UIBold, new Point(tr.X - off, tr.Y + Theme.S(2)), Theme.Text, TextFormatFlags.NoPadding);
                    TextRenderer.DrawText(g, title, Theme.UIBold, new Point(tr.X - off + span, tr.Y + Theme.S(2)), Theme.Text, TextFormatFlags.NoPadding);
                    g.Clip = clip;
                }
                else Theme.Text_(g, title, Theme.UIBold, Theme.Text, tr, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                double d = player.Duration, p = player.State == PlayState.Stopped ? 0 : player.Position;
                string time = Fmt.Time(p) + (d > 0 ? " / " + Fmt.Time(d) : "");
                Theme.Text_(g, sub, Theme.UISmall, Theme.TextDim, new Rectangle(textRect.X, textRect.Y + Theme.S(22), textRect.Width - Theme.S(80), Theme.S(18)),
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                Theme.Text_(g, time, Theme.UISmall, Theme.TextFaint, new Rectangle(textRect.Right - Theme.S(80), textRect.Y + Theme.S(22), Theme.S(80), Theme.S(18)),
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                // seek line
                using (var b = new SolidBrush(Theme.Control)) g.FillRectangle(b, barRect);
                if (d > 0)
                {
                    if (player.LoopA >= 0 && player.LoopB > player.LoopA)
                        using (var b = new SolidBrush(Theme.A(Theme.Side, 110)))
                            g.FillRectangle(b, (float)(barRect.Width * player.LoopA / d), barRect.Y, (float)(barRect.Width * (player.LoopB - player.LoopA) / d), barRect.Height);
                    using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, 0, barRect.Y, (float)(barRect.Width * Math.Min(1, p / d)), barRect.Height);
                }
            }
        }

        public Bitmap Cover;
        public void CoverChanged() { host.Invalidate(); }
    }

    /// Taskbar thumbnail toolbar (prev / play-pause / next) and progress.
    sealed class TaskbarButtons
    {
        [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ITaskbarList3
        {
            void HrInit();
            void AddTab(IntPtr hwnd);
            void DeleteTab(IntPtr hwnd);
            void ActivateTab(IntPtr hwnd);
            void SetActiveAlt(IntPtr hwnd);
            void MarkFullscreenWindow(IntPtr hwnd, int fullscreen);
            [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong done, ulong total);
            [PreserveSig] int SetProgressState(IntPtr hwnd, int flags);
            [PreserveSig] int RegisterTab(IntPtr tab, IntPtr mdi);
            [PreserveSig] int UnregisterTab(IntPtr tab);
            [PreserveSig] int SetTabOrder(IntPtr tab, IntPtr before);
            [PreserveSig] int SetTabActive(IntPtr tab, IntPtr mdi, int reserved);
            [PreserveSig] int ThumbBarAddButtons(IntPtr hwnd, uint count, [MarshalAs(UnmanagedType.LPArray)] THUMBBUTTON[] buttons);
            [PreserveSig] int ThumbBarUpdateButtons(IntPtr hwnd, uint count, [MarshalAs(UnmanagedType.LPArray)] THUMBBUTTON[] buttons);
            [PreserveSig] int ThumbBarSetImageList(IntPtr hwnd, IntPtr himl);
            [PreserveSig] int SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string description);
            [PreserveSig] int SetThumbnailTooltip(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string tip);
            [PreserveSig] int SetThumbnailClip(IntPtr hwnd, IntPtr clip);
        }

        [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")] class TaskbarListCom { }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct THUMBBUTTON
        {
            public int dwMask;
            public uint iId, iBitmap;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szTip;
            public int dwFlags;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string s);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public static readonly int TaskbarButtonCreated = RegisterWindowMessage("TaskbarButtonCreated");
        ITaskbarList3 tb;
        IntPtr hwnd;
        IntPtr icPrev, icPlay, icPause, icNext;
        bool added, playing;
        int lastPct = -1, lastState = -1;

        public const int IdPrev = 1, IdPlay = 2, IdNext = 3;

        public void Init(IntPtr h)
        {
            hwnd = h;
            try
            {
                if (tb == null) { tb = (ITaskbarList3)new TaskbarListCom(); tb.HrInit(); }
                if (icPrev == IntPtr.Zero)
                {
                    icPrev = GlyphIcon(Ic.Prev); icPlay = GlyphIcon(Ic.Play); icPause = GlyphIcon(Ic.Pause); icNext = GlyphIcon(Ic.Next);
                }
                var buttons = Buttons();
                if (!added) added = tb.ThumbBarAddButtons(hwnd, (uint)buttons.Length, buttons) >= 0;
                else tb.ThumbBarUpdateButtons(hwnd, (uint)buttons.Length, buttons);
                lastPct = -1; lastState = -1;
            }
            catch { tb = null; }
        }

        THUMBBUTTON[] Buttons()
        {
            const int THB_ICON = 2, THB_TOOLTIP = 4, THB_FLAGS = 8;
            int mask = THB_ICON | THB_TOOLTIP | THB_FLAGS;
            return new[]
            {
                new THUMBBUTTON { dwMask = mask, iId = IdPrev, hIcon = icPrev, szTip = "Previous" },
                new THUMBBUTTON { dwMask = mask, iId = IdPlay, hIcon = playing ? icPause : icPlay, szTip = playing ? "Pause" : "Play" },
                new THUMBBUTTON { dwMask = mask, iId = IdNext, hIcon = icNext, szTip = "Next" },
            };
        }

        public void SetPlaying(bool p)
        {
            if (p == playing || tb == null || !added) { playing = p; return; }
            playing = p;
            try { var b = Buttons(); tb.ThumbBarUpdateButtons(hwnd, (uint)b.Length, b); } catch { }
        }

        /// state: 0 none, 2 normal, 8 paused, 4 error
        public void SetProgress(double fraction, int state)
        {
            if (tb == null) return;
            int pct = (int)(Math.Max(0, Math.Min(1, fraction)) * 1000);
            try
            {
                if (state != lastState) { tb.SetProgressState(hwnd, state); lastState = state; }
                if (state != 0 && pct != lastPct) { tb.SetProgressValue(hwnd, (ulong)pct, 1000); lastPct = pct; }
            }
            catch { }
        }

        static IntPtr GlyphIcon(string glyph)
        {
            int s = SystemInformation.SmallIconSize.Width;
            using (var b = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(b))
                {
                    g.Clear(Color.Transparent);
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    using (var f = new Font(Theme.Glyph.FontFamily, s * 0.62f, GraphicsUnit.Pixel))
                    using (var br = new SolidBrush(Color.White))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString(glyph, f, br, new RectangleF(0, 0, s, s), sf);
                }
                return b.GetHicon();
            }
        }
    }
}
