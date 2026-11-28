using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// Segoe Fluent Icons / MDL2 code points.
    static class Ic
    {
        public const string Play = "\uE768", Pause = "\uE769", Stop = "\uE71A", Prev = "\uE892", Next = "\uE893";
        public const string Shuffle = "\uE8B1", RepeatAll = "\uE8EE", RepeatOne = "\uE8ED", Volume = "\uE767", Mute = "\uE74F";
        public const string Video = "\uE714", Eq = "\uE9E9", Search = "\uE721", Add = "\uE710", Folder = "\uE8B7", Save = "\uE74E";
        public const string Open = "\uE8E5", Mini = "\uE73F", Compact = "\uE73F", Expand = "\uE740", Menu = "\uE700", Close = "\uE711";
        public const string Gear = "\uE713", Link = "\uE71B", Globe = "\uE774", Download = "\uE896", Delete = "\uE74D", Refresh = "\uE72C";
        public const string More = "\uE712", Up = "\uE70E", Down = "\uE70D", Music = "\uE8D6", Loop = "\uE8EE", Bookmark = "\uE8EC";
        public const string Restore = "\uE923", Fullscreen = "\uE740", PopOut = "\uE8A7", ChevronDown = "\uE70D", ChevronUp = "\uE70E", Clear = "\uE894";
        public const string Library = "\uE8F1", List = "\uEA37", Filter = "\uE71C";
    }

    static class XTheme
    {
        public static Font GlyphSmall, GlyphMid, GlyphBig, TitleFont, SubFont, Mono, Badge;
        public static readonly Color RowAlt = Color.FromArgb(23, 24, 28);
        public static readonly Color RowSel = Color.FromArgb(52, 40, 28);
        public static readonly Color RowSelFocus = Color.FromArgb(70, 50, 30);
        public static readonly Color RowHover = Color.FromArgb(32, 33, 38);
        public static readonly Color Error = Color.FromArgb(255, 110, 100);
        public static readonly Color Coral = Color.FromArgb(226, 92, 84);
        static Bitmap logo;

        public static void Init()
        {
            string fam = Theme.HasIconFont ? Theme.Glyph.Name : "Segoe UI Symbol";
            GlyphSmall = new Font(fam, 9f);
            GlyphMid = new Font(fam, 11.5f);
            GlyphBig = new Font(fam, 15f);
            TitleFont = new Font("Segoe UI Semibold", 12f);
            SubFont = new Font("Segoe UI", 9f);
            Mono = new Font("Consolas", 9f);
            Badge = new Font("Segoe UI Semibold", 6.75f);
        }

        /// The 4-colour Xilonen cat (embedded PNG).
        public static Bitmap Logo
        {
            get
            {
                if (logo == null)
                {
                    try
                    {
                        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("xilonen.png"))
                            if (s != null) using (var b = new Bitmap(s)) logo = new Bitmap(b);
                    }
                    catch { }
                    if (logo == null) { logo = new Bitmap(64, 64); using (var g = Graphics.FromImage(logo)) g.Clear(Theme.Accent); }
                }
                return logo;
            }
        }

        public static Bitmap LogoAt(int size)
        {
            var b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(Logo, new Rectangle(0, 0, size, size));
            }
            return b;
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public static Icon IconAt(int size)
        {
            using (var b = LogoAt(size))
            {
                IntPtr h = b.GetHicon();
                using (var tmp = Icon.FromHandle(h))
                {
                    var ico = (Icon)tmp.Clone();
                    DestroyIcon(h);
                    return ico;
                }
            }
        }

        public static void Glyph(Graphics g, string glyph, Font f, Color c, Rectangle r)
        {
            TextRenderer.DrawText(g, glyph, f, r, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        public static Color SourceColor(SourceKind k)
        {
            switch (k)
            {
                case SourceKind.YouTube: return Color.FromArgb(235, 64, 64);
                case SourceKind.YouTubeMusic: return Color.FromArgb(255, 80, 110);
                case SourceKind.SoundCloud: return Color.FromArgb(255, 122, 30);
                case SourceKind.Bandcamp: return Color.FromArgb(70, 170, 200);
                case SourceKind.Audius: return Color.FromArgb(170, 90, 255);
                case SourceKind.Archive: return Color.FromArgb(170, 170, 180);
                case SourceKind.Niconico: return Color.FromArgb(200, 200, 200);
                case SourceKind.Bilibili: return Color.FromArgb(0, 174, 236);
                case SourceKind.Stream: case SourceKind.Web: return Color.FromArgb(120, 200, 140);
                default: return Theme.TextFaint;
            }
        }

        /// Small rounded source label ("YT", "SC", "FILE"...).
        public static void DrawBadge(Graphics g, SourceKind k, Rectangle r)
        {
            var c = SourceColor(k);
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRound(g, Theme.A(c, k == SourceKind.Local ? 26 : 40), r, Theme.SF(3));
            g.SmoothingMode = old;
            TextRenderer.DrawText(g, Sources.Badge(k), Badge, r, k == SourceKind.Local ? Theme.TextFaint : c,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        public static ContextMenuStrip Menu() { return Theme.Menu(); }

        public static ToolStripMenuItem Sub(string text)
        {
            var it = new ToolStripMenuItem(text);
            it.DropDown.Renderer = new DarkRenderer();
            ((ToolStripDropDownMenu)it.DropDown).ShowImageMargin = false;
            ((ToolStripDropDownMenu)it.DropDown).ShowCheckMargin = true;
            return it;
        }

        public static ToolStripMenuItem Check(string text, bool on, EventHandler click)
        {
            var it = Theme.Item(text, click);
            it.Checked = on;
            return it;
        }

        public static void Popup(Control owner, ContextMenuStrip m, Point at)
        {
            m.Closed += delegate { try { owner.BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); } catch { } };
            m.Show(owner, at);
        }
    }

    /// Owner-drawn icon (font glyph) button with optional label and toggle state.
    sealed class IconButton : Widget
    {
        public string Glyph = "", Text = "";
        public Font GlyphFont;
        public bool Active, Round, Primary;
        public Color? ActiveColor;
        public Action Click, RightClick;

        public override void OnUp(MouseEventArgs e, bool inside)
        {
            if (!inside) return;
            if (e.Button == MouseButtons.Left) Click?.Invoke();
        }

        public override void OnDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) RightClick?.Invoke();
        }

        public override void Paint(Graphics g)
        {
            var r = Bounds;
            bool en = Enabled;
            if (Primary)
            {
                var c = !en ? Theme.Control : (Pressed ? Theme.AccentDim : Hover ? Theme.AccentHi : Theme.Accent);
                using (var b = new SolidBrush(c)) g.FillEllipse(b, r.X + 0.5f, r.Y + 0.5f, r.Width - 1.5f, r.Height - 1.5f);
                XTheme.Glyph(g, Glyph, GlyphFont ?? XTheme.GlyphMid, Color.FromArgb(24, 22, 26), r);
                return;
            }
            if (Hover || Pressed || (Active && Text.Length > 0))
            {
                Color bg = Pressed ? Theme.ControlHi : Hover ? Theme.Control : Theme.AccentBg;
                if (Round) using (var b = new SolidBrush(bg)) g.FillEllipse(b, r.X, r.Y, r.Width - 1, r.Height - 1);
                else Theme.FillRound(g, bg, r, Theme.SF(5));
            }
            Color fg = !en ? Theme.TextFaint : Active ? (ActiveColor ?? Theme.Accent) : (Hover ? Theme.Text : Theme.TextDim);
            if (Text.Length == 0) { XTheme.Glyph(g, Glyph, GlyphFont ?? Theme.Glyph, fg, r); return; }
            int gs = Glyph.Length > 0 ? Theme.S(22) : 0;
            if (gs > 0) XTheme.Glyph(g, Glyph, GlyphFont ?? XTheme.GlyphSmall, fg, new Rectangle(r.X + Theme.S(4), r.Y, gs, r.Height));
            Theme.Text_(g, Text, Theme.UI, fg, new Rectangle(r.X + Theme.S(6) + gs, r.Y, r.Width - gs - Theme.S(10), r.Height),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    /// Seek bar with A/B loop markers, saved-section ticks and hover time.
    sealed class SeekBar : Widget
    {
        public double Duration, Position, A = -1, B = -1;
        public bool LoopOn, Live;
        public List<Section> Sections;
        public Action<double> Seek;
        public Action<double> MoveA, MoveB;
        public Action<Point, double> Menu;
        int drag;          // 0 none, 1 seek, 2 A, 3 B
        double dragValue = -1;
        int hoverX = -1;

        public override Cursor Cursor { get { return Cursors.Hand; } }

        Rectangle Track { get { return new Rectangle(Bounds.X + Theme.S(6), Bounds.Y + Bounds.Height / 2 - Theme.S(2), Bounds.Width - Theme.S(12), Theme.S(4)); } }

        double TimeAt(int x)
        {
            var t = Track;
            return Math.Max(0, Math.Min(1, (x - t.X) / (double)Math.Max(1, t.Width))) * Duration;
        }

        float XOf(double time)
        {
            var t = Track;
            return t.X + (float)(Duration > 0 ? Math.Max(0, Math.Min(1, time / Duration)) : 0) * t.Width;
        }

        public void MouseMoved(int x) { if (hoverX != x) { hoverX = x; Invalidate(); } }

        public override void OnDown(MouseEventArgs e)
        {
            if (Duration <= 0) return;
            if (e.Button == MouseButtons.Right) { Menu?.Invoke(e.Location, TimeAt(e.X)); return; }
            if (e.Button != MouseButtons.Left) return;
            float tol = Theme.SF(6);
            if (A >= 0 && Math.Abs(e.X - XOf(A)) <= tol && e.Y < Track.Y) drag = 2;
            else if (B >= 0 && Math.Abs(e.X - XOf(B)) <= tol && e.Y < Track.Y) drag = 3;
            else drag = 1;
            dragValue = TimeAt(e.X);
            Invalidate();
        }

        public override void OnDrag(MouseEventArgs e)
        {
            hoverX = e.X;
            if (drag == 0) return;
            dragValue = TimeAt(e.X);
            if (drag == 2) { A = Math.Min(dragValue, B > 0 ? B - 0.05 : dragValue); }
            else if (drag == 3) { B = Math.Max(dragValue, A + 0.05); }
            Invalidate();
        }

        public override void OnUp(MouseEventArgs e, bool inside)
        {
            if (drag == 1 && dragValue >= 0) Seek?.Invoke(dragValue);
            else if (drag == 2) MoveA?.Invoke(A);
            else if (drag == 3) MoveB?.Invoke(B);
            drag = 0; dragValue = -1;
            Invalidate();
        }

        public bool Dragging { get { return drag != 0; } }

        public override void Paint(Graphics g)
        {
            var t = Track;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRound(g, Theme.Control, t, t.Height / 2f);
            double pos = drag == 1 && dragValue >= 0 ? dragValue : Position;
            if (Duration > 0)
            {
                // loop region
                if (A >= 0)
                {
                    float xa = XOf(A), xb = B > A ? XOf(B) : xa;
                    using (var b = new SolidBrush(Theme.A(LoopOn ? Theme.Side : Theme.TextDim, LoopOn ? 70 : 40)))
                        g.FillRectangle(b, xa, t.Y - Theme.S(4), Math.Max(2, xb - xa), t.Height + Theme.S(8));
                }
                float px = XOf(pos);
                if (px > t.X) Theme.FillRound(g, Theme.Accent, new RectangleF(t.X, t.Y, px - t.X, t.Height), t.Height / 2f);
                // saved sections as ticks under the bar
                if (Sections != null)
                    using (var pen = new Pen(Theme.A(Theme.Side, 150), Theme.SF(2)))
                        foreach (var s in Sections)
                        {
                            float x1 = XOf(s.A), x2 = XOf(s.B);
                            g.DrawLine(pen, x1, t.Bottom + Theme.S(4), Math.Max(x1 + 2, x2), t.Bottom + Theme.S(4));
                        }
                if (A >= 0) Marker(g, XOf(A), "A", t);
                if (B >= 0) Marker(g, XOf(B), "B", t);
                if (Hover || drag != 0)
                {
                    float r = Theme.SF(6);
                    using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, px - r, t.Y + t.Height / 2f - r, r * 2, r * 2);
                }
                if ((Hover || drag != 0) && hoverX >= t.X - 4 && hoverX <= t.Right + 4)
                {
                    double ht = drag != 0 && dragValue >= 0 ? dragValue : TimeAt(hoverX);
                    string s = Fmt.Time(ht, drag == 2 || drag == 3);
                    var sz = TextRenderer.MeasureText(s, Theme.UISmall);
                    int bx = Math.Max(Bounds.X, Math.Min(Bounds.Right - sz.Width - Theme.S(8), hoverX - sz.Width / 2 - Theme.S(4)));
                    var br = new Rectangle(bx, Bounds.Y - Theme.S(16), sz.Width + Theme.S(8), Theme.S(16));
                    Theme.FillRound(g, Color.FromArgb(235, 14, 14, 16), br, Theme.SF(4));
                    Theme.TextC(g, s, Theme.UISmall, Theme.Text, br);
                }
            }
            else if (Live)
                Theme.Text_(g, "live", Theme.UITiny, Theme.TextFaint, t, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            g.SmoothingMode = old;
        }

        void Marker(Graphics g, float x, string label, Rectangle t)
        {
            var c = LoopOn ? Theme.Side : Theme.TextDim;
            using (var pen = new Pen(c, Theme.SF(2))) g.DrawLine(pen, x, t.Y - Theme.S(6), x, t.Bottom + Theme.S(2));
            var lr = new Rectangle((int)x - Theme.S(6), t.Y - Theme.S(17), Theme.S(12), Theme.S(11));
            Theme.FillRound(g, c, lr, Theme.SF(3));
            Theme.TextC(g, label, Theme.UITiny, Color.FromArgb(20, 20, 22), lr);
        }
    }

    sealed class VolumeSlider : Widget
    {
        public double Value = 0.8;
        public bool Muted;
        public Action<double> Changed;
        bool dragging;

        public override void OnDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { dragging = true; Set(e.X); } }
        public override void OnDrag(MouseEventArgs e) { if (dragging) Set(e.X); }
        public override void OnUp(MouseEventArgs e, bool inside) { dragging = false; }
        public override void OnWheel(int delta) { Value = Math.Max(0, Math.Min(1, Value + delta / 120.0 * 0.04)); Invalidate(); Changed?.Invoke(Value); }

        void Set(int x)
        {
            Value = Math.Max(0, Math.Min(1, (x - Bounds.X - Theme.S(4)) / (double)Math.Max(1, Bounds.Width - Theme.S(8))));
            Invalidate();
            Changed?.Invoke(Value);
        }

        public override void Paint(Graphics g)
        {
            var r = new Rectangle(Bounds.X + Theme.S(4), Bounds.Y + Bounds.Height / 2 - Theme.S(2), Bounds.Width - Theme.S(8), Theme.S(4));
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.FillRound(g, Theme.Control, r, r.Height / 2f);
            float w = (float)(r.Width * Value);
            if (w > 1) Theme.FillRound(g, Muted ? Theme.TextFaint : (Hover ? Theme.AccentHi : Theme.Accent), new RectangleF(r.X, r.Y, w, r.Height), r.Height / 2f);
            if (Hover || dragging)
            {
                float rr = Theme.SF(5.5);
                using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, r.X + w - rr, r.Y + r.Height / 2f - rr, rr * 2, rr * 2);
            }
            g.SmoothingMode = old;
        }
    }

    /// Dark single-line text box with a placeholder.
    sealed class DarkTextBox : TextBox
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        string cue = "";

        public DarkTextBox()
        {
            BorderStyle = BorderStyle.FixedSingle;
            BackColor = Theme.Control;
            ForeColor = Theme.Text;
            Font = Theme.UI;
        }

        public string Cue
        {
            get { return cue; }
            set { cue = value; if (IsHandleCreated) SendMessage(Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, cue); }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (cue.Length > 0) SendMessage(Handle, 0x1501, (IntPtr)1, cue);
        }
    }

    /// Thin draggable bar used to resize the EQ drawer / side panel.
    sealed class Grip : Control
    {
        public bool Vertical;          // true: drag left/right
        public Action<int> Dragged;    // delta pixels
        Point start;
        bool down;

        public Grip()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.BarLine;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Cursor = Vertical ? Cursors.SizeWE : Cursors.SizeNS; }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down = true; start = Cursor.Position; Capture = true; }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Capture = false; }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!down) return;
            var p = Cursor.Position;
            int d = Vertical ? p.X - start.X : p.Y - start.Y;
            if (d != 0) { start = p; Dragged?.Invoke(d); }
        }
        protected override void OnPaint(PaintEventArgs e) { e.Graphics.Clear(BackColor); }
    }
}
