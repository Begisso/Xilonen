using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// Now-playing strip: cover, title, seek bar with A-B loop, transport, toggles and volume.
    sealed class PlayerBar : WidgetHost
    {
        readonly Player player;
        public readonly SeekBar Seek;
        readonly IconButton prev, play, next, stop, shuffle, repeat, btnA, btnB, loop, saveSec, video, eq, mute, compact, mini, menu;
        readonly VolumeSlider vol;
        Bitmap cover;
        bool showRemaining;
        Rectangle titleRect, timeRect, coverRect;
        public Action MenuClick, CompactClick, MiniClick, EqClick, VideoClick, SaveSectionClick, CoverClick;

        public PlayerBar(Player p)
        {
            player = p;
            BackColor = Theme.Bar;
            Seek = Add(new SeekBar());
            Seek.Seek = t => player.Seek(t);
            Seek.MoveA = t => player.SetA(t);
            Seek.MoveB = t => player.SetB(t);
            Seek.Menu = (pt, t) => SeekMenu(pt, t);

            prev = Add(new IconButton { Glyph = Ic.Prev, Round = true, Tip = "Previous (Ctrl+Left)" });
            prev.Click = () => player.Prev();
            play = Add(new IconButton { Glyph = Ic.Play, Primary = true, GlyphFont = XTheme.GlyphMid, Tip = "Play / pause (Space)" });
            play.Click = () => player.PlayPause();
            next = Add(new IconButton { Glyph = Ic.Next, Round = true, Tip = "Next (Ctrl+Right)" });
            next.Click = () => player.Next();
            stop = Add(new IconButton { Glyph = Ic.Stop, Round = true, Tip = "Stop" });
            stop.Click = () => player.Stop();
            shuffle = Add(new IconButton { Glyph = Ic.Shuffle, Tip = "Shuffle (S)" });
            shuffle.Click = () => { player.SetShuffle(!player.Cfg.Shuffle); Sync(); };
            repeat = Add(new IconButton { Glyph = Ic.RepeatAll, Tip = "Repeat: off / all / one (R)" });
            repeat.Click = () => { player.SetRepeat((RepeatMode)(((int)player.Cfg.Repeat + 1) % 3)); Sync(); };

            btnA = Add(new IconButton { Glyph = "", Text = "A", Tip = "Set loop start A at the current position ([). Right-click: clear" });
            btnA.Click = () => player.SetA();
            btnA.RightClick = () => player.ClearLoop();
            btnB = Add(new IconButton { Glyph = "", Text = "B", Tip = "Set loop end B and start looping (]). Right-click: clear" });
            btnB.Click = () => player.SetB();
            btnB.RightClick = () => player.ClearLoop();
            loop = Add(new IconButton { Glyph = Ic.Loop, Tip = "Loop A-B on/off (L)" });
            loop.Click = () => player.ToggleLoop();
            saveSec = Add(new IconButton { Glyph = Ic.Bookmark, Tip = "Save A-B as a named section (Ctrl+B)" });
            saveSec.Click = () => SaveSectionClick?.Invoke();

            video = Add(new IconButton { Glyph = Ic.Video, Tip = "Video window" });
            video.Click = () => VideoClick?.Invoke();
            eq = Add(new IconButton { Glyph = Ic.Eq, Text = "EQ", Tip = "Aurelia EQ (E). Right-click: bypass on/off" });
            eq.Click = () => EqClick?.Invoke();
            eq.RightClick = () => { player.SetEqPower(!player.Cfg.EqPower); Sync(); };
            mute = Add(new IconButton { Glyph = Ic.Volume, Tip = "Mute (M)" });
            mute.Click = () => { player.SetMuted(!player.Cfg.Muted); Sync(); };
            vol = Add(new VolumeSlider { Tip = "Volume (wheel, Ctrl+Up/Down)" });
            vol.Changed = v => { player.SetVolume(v); if (player.Cfg.Muted) player.SetMuted(false); vol.Muted = false; mute.Glyph = Ic.Volume; Invalidate(mute.Bounds); };
            compact = Add(new IconButton { Glyph = Ic.ChevronUp, Tip = "Compact mode: player only (Ctrl+K)" });
            compact.Click = () => CompactClick?.Invoke();
            mini = Add(new IconButton { Glyph = Ic.Mini, Tip = "Mini player (Ctrl+M)" });
            mini.Click = () => MiniClick?.Invoke();
            menu = Add(new IconButton { Glyph = Ic.Menu, Tip = "Menu" });
            menu.Click = () => MenuClick?.Invoke();

            Height = Theme.S(116);
            Sync();
        }

        public Point MenuAnchor { get { return new Point(menu.Bounds.Right, menu.Bounds.Bottom); } }

        public void SetCover(Bitmap b)
        {
            var old = cover;
            cover = b;
            if (old != null && old != b) old.Dispose();
            Invalidate(coverRect);
        }

        public void SetCompact(bool on)
        {
            compact.Glyph = on ? Ic.ChevronDown : Ic.ChevronUp;
            compact.Tip = on ? "Back to the full window (Ctrl+K)" : "Compact mode: player only (Ctrl+K)";
            Invalidate();
        }

        public void Sync()
        {
            var c = player.Cfg;
            play.Glyph = player.State == PlayState.Playing || player.State == PlayState.Loading ? Ic.Pause : Ic.Play;
            shuffle.Active = c.Shuffle;
            repeat.Active = c.Repeat != RepeatMode.Off;
            repeat.Glyph = c.Repeat == RepeatMode.One ? Ic.RepeatOne : Ic.RepeatAll;
            repeat.Tip = "Repeat: " + (c.Repeat == RepeatMode.Off ? "off" : c.Repeat == RepeatMode.All ? "playlist" : "this track") + " (R)";
            eq.Active = c.EqPower;
            eq.Tip = "Aurelia EQ (E) - " + (c.EqPower ? "on" : "bypassed") + ". Right-click: bypass on/off";
            video.Active = c.VideoEnabled;
            vol.Value = c.Volume;
            vol.Muted = c.Muted;
            mute.Glyph = c.Muted ? Ic.Mute : Ic.Volume;
            mute.Active = c.Muted;
            btnA.Active = player.LoopA >= 0;
            btnB.Active = player.LoopB >= 0;
            loop.Active = player.LoopOn;
            loop.ActiveColor = Theme.Side;
            btnA.ActiveColor = btnB.ActiveColor = Theme.Side;
            saveSec.Enabled = player.LoopA >= 0 && player.LoopB > player.LoopA;
            Seek.A = player.LoopA; Seek.B = player.LoopB; Seek.LoopOn = player.LoopOn;
            Seek.Sections = player.CurrentSections;
            Invalidate();
        }

        /// Called ~30x per second while visible: only the seek bar and the time are repainted.
        public void TickPosition()
        {
            double d = player.Duration, p = player.State == PlayState.Stopped ? 0 : player.Position;
            bool changed = Math.Abs(Seek.Position - p) > 0.01 || Seek.Duration != d;
            if (!changed || Seek.Dragging) return;
            Seek.Duration = d;
            Seek.Position = p;
            Seek.Live = d <= 0 && player.Current != null && !player.Current.IsLocal;
            Invalidate(Rectangle.Inflate(Seek.Bounds, Theme.S(2), Theme.S(18)));
            Invalidate(timeRect);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (menu == null) return;
            int W = Width, H = Height;
            int pad = Theme.S(14);
            int cs = H - pad * 2;
            coverRect = new Rectangle(pad, pad, cs, cs);
            int x0 = coverRect.Right + Theme.S(16);
            int right = W - pad;

            int bs = Theme.S(30);
            menu.Bounds = new Rectangle(right - bs, Theme.S(10), bs, bs);
            mini.Bounds = new Rectangle(menu.Bounds.X - bs - Theme.S(2), Theme.S(10), bs, bs);
            compact.Bounds = new Rectangle(mini.Bounds.X - bs - Theme.S(2), Theme.S(10), bs, bs);
            titleRect = new Rectangle(x0, Theme.S(10), Math.Max(10, compact.Bounds.X - x0 - Theme.S(8)), Theme.S(44));

            int timeW = Theme.S(96);
            timeRect = new Rectangle(right - timeW, Theme.S(54), timeW, Theme.S(22));
            Seek.Bounds = new Rectangle(x0 - Theme.S(6), Theme.S(54), Math.Max(40, timeRect.X - x0 - Theme.S(2)), Theme.S(24));

            int y = H - pad - Theme.S(32);
            int x = x0 - Theme.S(4);
            prev.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(4);
            play.Bounds = new Rectangle(x - Theme.S(2), y - Theme.S(3), Theme.S(36), Theme.S(36)); x += Theme.S(38);
            next.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(2);
            stop.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(12);
            shuffle.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(2);
            repeat.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(12);
            int ab = Theme.S(28);
            btnA.Bounds = new Rectangle(x, y + 1, ab, bs - 2); x += ab + Theme.S(2);
            btnB.Bounds = new Rectangle(x, y + 1, ab, bs - 2); x += ab + Theme.S(2);
            loop.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(2);
            saveSec.Bounds = new Rectangle(x, y, bs, bs); x += bs + Theme.S(12);
            int leftEnd = x;

            int vw = Theme.S(96);
            vol.Bounds = new Rectangle(right - vw, y, vw, bs);
            mute.Bounds = new Rectangle(vol.Bounds.X - bs, y, bs, bs);
            eq.Bounds = new Rectangle(mute.Bounds.X - Theme.S(64), y, Theme.S(58), bs);
            video.Bounds = new Rectangle(eq.Bounds.X - bs - Theme.S(4), y, bs, bs);
            // narrow window: drop the less essential controls
            bool room = video.Bounds.X > leftEnd;
            video.Visible = eq.Visible = room;
            bool room2 = vol.Bounds.X - bs > leftEnd || room;
            saveSec.Visible = loop.Visible = btnA.Visible = btnB.Visible = room2 || mute.Bounds.X > saveSec.Bounds.Right;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Seek.Bounds.Contains(e.Location) || Seek.Dragging) Seek.MouseMoved(e.X);
            Cursor = coverRect.Contains(e.Location) ? Cursors.Hand : Cursor;
        }

        protected override void HostMouseDown(MouseEventArgs e)
        {
            if (coverRect.Contains(e.Location)) { CoverClick?.Invoke(); return; }
            if (timeRect.Contains(e.Location)) { showRemaining = !showRemaining; Invalidate(timeRect); }
        }

        protected override void HostWheel(MouseEventArgs e)
        {
            if (e.Y > Height / 2) { player.SetVolume(player.Cfg.Volume + e.Delta / 120.0 * 0.04); Sync(); }
        }

        void SeekMenu(Point at, double t)
        {
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item("Set A here (" + Fmt.Time(t, true) + ")", delegate { player.SetA(t); }));
            var b = Theme.Item("Set B here and loop", delegate { player.SetB(t); });
            b.Enabled = player.LoopA < 0 || t > player.LoopA + 0.05;
            m.Items.Add(b);
            if (player.LoopA >= 0) m.Items.Add(Theme.Item("Clear A-B", delegate { player.ClearLoop(); }));
            var secs = player.CurrentSections;
            if (secs != null && secs.Count > 0)
            {
                m.Items.Add(new ToolStripSeparator());
                foreach (var s in secs)
                {
                    var ss = s;
                    m.Items.Add(Theme.Item("Loop \"" + s.Name + "\"  " + Fmt.Time(s.A, true) + " – " + Fmt.Time(s.B, true), delegate { player.PlaySection(ss); }));
                }
            }
            XTheme.Popup(this, m, at);
        }

        protected override void PaintBackground(Graphics g)
        {
            g.Clear(Theme.Bar);
            using (var pen = new Pen(Theme.BarLine)) g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            // cover / logo
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.Round(coverRect, Theme.SF(6)))
            {
                using (var b = new SolidBrush(Color.FromArgb(14, 14, 16))) g.FillPath(b, path);
                var clip = g.Clip;
                g.SetClip(path);
                if (cover != null)
                {
                    // fill (crop) the square
                    double s = Math.Max(coverRect.Width / (double)cover.Width, coverRect.Height / (double)cover.Height);
                    int w = (int)(cover.Width * s), h = (int)(cover.Height * s);
                    g.DrawImage(cover, new Rectangle(coverRect.X + (coverRect.Width - w) / 2, coverRect.Y + (coverRect.Height - h) / 2, w, h));
                }
                else
                {
                    int ls = coverRect.Width * 3 / 4;
                    g.DrawImage(XTheme.Logo, new Rectangle(coverRect.X + (coverRect.Width - ls) / 2, coverRect.Y + (coverRect.Height - ls) / 2, ls, ls));
                }
                g.Clip = clip;
            }

            // title + subtitle
            var t = player.Current;
            string title = t != null ? t.DisplayTitle : "Xilonen";
            string sub;
            if (t == null) sub = "Drop music here, search with Everything or online, or open an Excel playlist";
            else
            {
                sub = t.Artist;
                if (!string.IsNullOrEmpty(t.Album)) sub += (sub.Length > 0 ? "  ·  " : "") + t.Album;
                if (player.State == PlayState.Loading) sub = (t.IsLocal ? "Opening..." : "Resolving " + Sources.Name(t.Source) + "...") + (sub.Length > 0 ? "  ·  " + sub : "");
                if (t.Error != null) sub = t.Error;
            }
            int badgeW = t != null ? Theme.S(34) : 0;
            Theme.Text_(g, title, XTheme.TitleFont, t != null && t.Error != null ? XTheme.Error : Theme.Text,
                        new Rectangle(titleRect.X, titleRect.Y, titleRect.Width, Theme.S(24)), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (t != null) XTheme.DrawBadge(g, t.Source, new Rectangle(titleRect.X, titleRect.Y + Theme.S(27), badgeW - Theme.S(4), Theme.S(14)));
            Theme.Text_(g, sub, Theme.UI, t != null && t.Error != null ? XTheme.Error : Theme.TextDim,
                        new Rectangle(titleRect.X + badgeW + (t != null ? Theme.S(4) : 0), titleRect.Y + Theme.S(24), titleRect.Width - badgeW, Theme.S(20)),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            // time
            double d = player.Duration, p = player.State == PlayState.Stopped ? 0 : player.Position;
            string time = Fmt.Time(p) + "  /  " + (d > 0 ? (showRemaining ? "-" + Fmt.Time(Math.Max(0, d - p)) : Fmt.Time(d)) : "--:--");
            Theme.Text_(g, time, Theme.UISmall, Theme.TextDim, timeRect, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && cover != null) cover.Dispose();
            base.Dispose(disposing);
        }
    }
}
