using System;
using System.Drawing;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// The video picture plus its own control bar (play, progress, time, "go to" timestamp field, full screen).
    /// In full screen the bar floats over the picture and hides after a moment without mouse movement.
    sealed class VideoPanel : Control
    {
        public readonly VideoSurface Surface = new VideoSurface { Dock = DockStyle.Fill };
        public readonly VideoBar Bar;
        readonly Timer hideTimer = new Timer { Interval = 300 };
        bool overlay;
        int lastMove;
        Point lastPos;

        public VideoPanel(Player p)
        {
            BackColor = Color.Black;
            Bar = new VideoBar(p) { Dock = DockStyle.Bottom };
            Controls.Add(Surface);
            Controls.Add(Bar);
            Surface.MouseMove += (s, e) => Moved(Surface.PointToScreen(e.Location));
            Bar.MouseMove += (s, e) => Moved(Bar.PointToScreen(e.Location));
            hideTimer.Tick += delegate
            {
                if (!overlay) return;
                bool overBar = Bar.Visible && Bar.RectangleToScreen(Bar.ClientRectangle).Contains(Cursor.Position);
                if (Bar.Visible && !overBar && !Bar.Editing && Environment.TickCount - lastMove > 2500) { Bar.Visible = false; Cursor.Hide(); cursorHidden = true; }
            };
        }

        bool cursorHidden;

        void Moved(Point screen)
        {
            if (screen == lastPos) return; // WM_MOUSEMOVE also fires without movement
            lastPos = screen;
            lastMove = Environment.TickCount;
            if (overlay && !Bar.Visible) { Bar.Visible = true; Bar.BringToFront(); }
            if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
        }

        /// Full screen: the bar overlays the picture (the picture keeps its size, so the decoder isn't restarted).
        public void SetOverlay(bool on)
        {
            overlay = on;
            SuspendLayout();
            if (on)
            {
                Bar.Dock = DockStyle.None;
                Bar.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
                Bar.Bounds = new Rectangle(0, ClientSize.Height - Bar.Height, ClientSize.Width, Bar.Height);
                Bar.BringToFront();
                lastMove = Environment.TickCount;
                hideTimer.Start();
            }
            else
            {
                hideTimer.Stop();
                Bar.Visible = true;
                Bar.Dock = DockStyle.Bottom;
                if (cursorHidden) { Cursor.Show(); cursorHidden = false; }
            }
            ResumeLayout(true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (overlay) Bar.Bounds = new Rectangle(0, ClientSize.Height - Bar.Height, ClientSize.Width, Bar.Height);
        }

        protected override void Dispose(bool disposing) { if (disposing) hideTimer.Dispose(); base.Dispose(disposing); }
    }

    sealed class VideoBar : WidgetHost
    {
        readonly Player player;
        readonly IconButton play, full;
        public readonly SeekBar Seek;
        readonly DarkTextBox go = new DarkTextBox { Cue = "go to 1:23" };
        Rectangle timeRect;
        public Action FullscreenClick;

        public VideoBar(Player p)
        {
            player = p;
            BackColor = Color.FromArgb(16, 16, 19);
            Height = Theme.S(36);
            play = Add(new IconButton { Glyph = Ic.Play, Round = true, Tip = "Play / pause (Space)" });
            play.Click = () => { player.PlayPause(); Sync(); };
            Seek = Add(new SeekBar());
            Seek.Seek = t => player.Seek(t);
            Seek.MoveA = t => player.SetA(t);
            Seek.MoveB = t => player.SetB(t);
            full = Add(new IconButton { Glyph = Ic.Fullscreen, Tip = "Full screen (F11, double-click the picture)" });
            full.Click = () => FullscreenClick?.Invoke();
            go.Width = Theme.S(92);
            go.BackColor = Color.FromArgb(34, 35, 40);
            Controls.Add(go);
            go.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; GoTo(go.Text); }
                else if (e.KeyCode == Keys.Escape) { e.Handled = e.SuppressKeyPress = true; go.Text = ""; Parent?.Focus(); }
            };
            var tip = new ToolTip();
            tip.SetToolTip(go, "Type a time and press Enter:  1:23  ·  1:02:03  ·  83  ·  +10 / -30 (relative)");
        }

        public bool Editing { get { return go.Focused; } }

        /// "1:23", "83", "1:02:03.5" jump there; "+10" / "-30" jump relative to now.
        public void GoTo(string text)
        {
            string s = (text ?? "").Trim();
            if (s.Length == 0) return;
            bool rel = s[0] == '+' || s[0] == '-';
            double t = Fmt.ParseTime(rel ? s.Substring(1) : s);
            if (double.IsNaN(t)) { go.SelectAll(); return; }
            if (rel) t = player.Position + (s[0] == '-' ? -t : t);
            player.Seek(Math.Max(0, t));
            go.Text = "";
            Tick();
        }

        public void Sync()
        {
            play.Glyph = player.State == PlayState.Playing || player.State == PlayState.Loading ? Ic.Pause : Ic.Play;
            Seek.A = player.LoopA; Seek.B = player.LoopB; Seek.LoopOn = player.LoopOn;
            Seek.Sections = player.CurrentSections;
            Tick();
            Invalidate();
        }

        public void Tick()
        {
            double d = player.Duration, p = player.State == PlayState.Stopped ? 0 : player.Position;
            if (Seek.Dragging) return;
            if (Math.Abs(Seek.Position - p) < 0.01 && Seek.Duration == d) return;
            Seek.Duration = d; Seek.Position = p;
            Invalidate(Rectangle.Inflate(Seek.Bounds, Theme.S(2), Theme.S(18)));
            Invalidate(timeRect);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (full == null) return;
            int h = Height, bs = Theme.S(28), y = (h - bs) / 2;
            play.Bounds = new Rectangle(Theme.S(6), y, bs, bs);
            timeRect = new Rectangle(play.Bounds.Right + Theme.S(6), 0, Theme.S(100), h);
            full.Bounds = new Rectangle(Width - bs - Theme.S(6), y, bs, bs);
            go.Location = new Point(full.Bounds.X - go.Width - Theme.S(6), (h - go.Height) / 2);
            int sx = timeRect.Right + Theme.S(2);
            Seek.Bounds = new Rectangle(sx, Theme.S(4), Math.Max(20, go.Left - sx - Theme.S(8)), h - Theme.S(4));
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Seek.Bounds.Contains(e.Location) || Seek.Dragging) Seek.MouseMoved(e.X);
            if (timeRect.Contains(e.Location)) Cursor = Cursors.Hand;
        }

        protected override void HostMouseDown(MouseEventArgs e)
        {
            if (!timeRect.Contains(e.Location)) return;
            // timestamps: copy the current time, or a link that opens at it
            double p = player.Position;
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item("Copy time  " + Fmt.Time(p, true), delegate { try { Clipboard.SetText(Fmt.Time(p)); } catch { } }));
            var t = player.Current;
            if (t != null && (t.Source == SourceKind.YouTube || t.Source == SourceKind.YouTubeMusic || Sources.IsUrl(t.Origin)))
            {
                string url = Sources.IsUrl(t.Location) ? t.Location : t.Origin;
                string stamped = url + (url.Contains("?") ? "&" : "?") + "t=" + (int)p + "s";
                m.Items.Add(Theme.Item("Copy link at this time", delegate { try { Clipboard.SetText(stamped); } catch { } }));
            }
            m.Items.Add(Theme.Item("Go to time...\tCtrl+G", delegate { go.Focus(); }));
            XTheme.Popup(this, m, e.Location);
        }

        protected override void PaintBackground(Graphics g)
        {
            g.Clear(BackColor);
            double d = player.Duration, p = player.State == PlayState.Stopped ? 0 : player.Position;
            string time = Fmt.Time(p) + " / " + (d > 0 ? Fmt.Time(d) : "--:--");
            Theme.Text_(g, time, Theme.UISmall, Theme.TextDim, timeRect, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        }

        public void FocusGoTo() { go.Focus(); go.SelectAll(); }
    }
}
