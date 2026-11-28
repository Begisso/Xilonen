using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// Horizontal tabs (playlists, side panel pages).
    sealed class TabStrip : WidgetHost
    {
        public readonly List<string> Tabs = new List<string>();
        public int Selected;
        public bool ShowAdd, ShowMenu;
        public Action<int> SelectedChanged, DoubleClicked, MiddleClicked;
        public Action<int, Point> TabMenu;
        public Action AddClick;
        public Action<Point> MenuClick;
        readonly List<Rectangle> rects = new List<Rectangle>();
        Rectangle addRect, menuRect;
        int hot = -1;
        int scroll;

        public TabStrip()
        {
            BackColor = Theme.Bar;
            Height = Theme.S(32);
        }

        void Measure()
        {
            rects.Clear();
            using (var g = CreateGraphics())
            {
                int x = Theme.S(8) - scroll;
                foreach (var t in Tabs)
                {
                    int w = Math.Min(Theme.S(220), TextRenderer.MeasureText(g, t, Theme.UI).Width + Theme.S(22));
                    rects.Add(new Rectangle(x, Theme.S(4), w, Height - Theme.S(4)));
                    x += w + Theme.S(2);
                }
                int bs = Height - Theme.S(8);
                addRect = ShowAdd ? new Rectangle(x + Theme.S(2), Theme.S(4), bs, bs) : Rectangle.Empty;
                menuRect = ShowMenu ? new Rectangle(Width - bs - Theme.S(6), Theme.S(4), bs, bs) : Rectangle.Empty;
            }
        }

        public void Changed() { Measure(); Invalidate(); }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Measure(); }

        int HitTab(Point p) { for (int i = 0; i < rects.Count; i++) if (rects[i].Contains(p) && (menuRect.IsEmpty || p.X < menuRect.X)) return i; return -1; }

        protected override void HostMouseDown(MouseEventArgs e)
        {
            if (!menuRect.IsEmpty && menuRect.Contains(e.Location)) { MenuClick?.Invoke(new Point(menuRect.Right, menuRect.Bottom)); return; }
            if (!addRect.IsEmpty && addRect.Contains(e.Location)) { AddClick?.Invoke(); return; }
            int i = HitTab(e.Location);
            if (i < 0) return;
            if (e.Button == MouseButtons.Middle) { MiddleClicked?.Invoke(i); return; }
            if (i != Selected && e.Button != MouseButtons.Middle) { Selected = i; Invalidate(); SelectedChanged?.Invoke(i); }
            if (e.Button == MouseButtons.Right) TabMenu?.Invoke(i, e.Location);
        }

        protected override void HostDoubleClick(MouseEventArgs e) { int i = HitTab(e.Location); if (i >= 0) DoubleClicked?.Invoke(i); }

        protected override void HostMouseMove(MouseEventArgs e)
        {
            int h = HitTab(e.Location);
            if (h != hot) { hot = h; Invalidate(); }
            Cursor = h >= 0 || addRect.Contains(e.Location) || menuRect.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
        }

        protected override void HostWheel(MouseEventArgs e)
        {
            int total = rects.Count > 0 ? rects[rects.Count - 1].Right + scroll + Theme.S(60) : 0;
            scroll = Math.Max(0, Math.Min(Math.Max(0, total - Width), scroll - e.Delta / 2));
            Measure(); Invalidate();
        }

        protected override void PaintBackground(Graphics g)
        {
            g.Clear(BackColor);
            using (var pen = new Pen(Theme.BarLine)) g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (!menuRect.IsEmpty && r.X > menuRect.X) break;
                bool sel = i == Selected;
                if (sel || i == hot)
                {
                    using (var path = new GraphicsPath())
                    {
                        float rad = Theme.SF(5);
                        path.AddArc(r.X, r.Y, rad * 2, rad * 2, 180, 90);
                        path.AddArc(r.Right - rad * 2, r.Y, rad * 2, rad * 2, 270, 90);
                        path.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
                        path.CloseFigure();
                        using (var b = new SolidBrush(sel ? Theme.Bg : Theme.Control)) g.FillPath(b, path);
                    }
                    if (sel) using (var p = new Pen(Theme.Accent, Theme.SF(2))) g.DrawLine(p, r.X + Theme.S(6), r.Y + 1, r.Right - Theme.S(6), r.Y + 1);
                }
                Theme.Text_(g, Tabs[i], Theme.UI, sel ? Theme.Text : Theme.TextDim, new Rectangle(r.X + Theme.S(10), r.Y, r.Width - Theme.S(16), r.Height),
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            if (!addRect.IsEmpty) XTheme.Glyph(g, Ic.Add, XTheme.GlyphSmall, Theme.TextDim, addRect);
            if (!menuRect.IsEmpty)
            {
                using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, menuRect.X - Theme.S(6), 0, Width - menuRect.X + Theme.S(6), Height - 1);
                XTheme.Glyph(g, Ic.More, XTheme.GlyphSmall, Theme.TextDim, menuRect);
            }
        }
    }

    /// Playlist tabs + filter + list + footer.
    sealed class PlaylistPanel : Control
    {
        public readonly TabStrip Tabs = new TabStrip { Dock = DockStyle.Top, ShowAdd = true, ShowMenu = true };
        public readonly TrackList List = new TrackList { Dock = DockStyle.Fill };
        public readonly DarkTextBox FilterBox = new DarkTextBox { Dock = DockStyle.Fill, Cue = "Filter this playlist  (Ctrl+F)" };
        readonly Panel filterRow = new Panel { Dock = DockStyle.Top };
        readonly Label footer = new Label { Dock = DockStyle.Bottom, TextAlign = ContentAlignment.MiddleLeft };

        public PlaylistPanel()
        {
            BackColor = Theme.Bg;
            filterRow.Height = Theme.S(30);
            filterRow.Padding = new Padding(Theme.S(8), Theme.S(4), Theme.S(8), Theme.S(4));
            filterRow.BackColor = Theme.Bg;
            filterRow.Controls.Add(FilterBox);
            footer.Height = Theme.S(22);
            footer.BackColor = Theme.Bar;
            footer.ForeColor = Theme.TextFaint;
            footer.Font = Theme.UISmall;
            footer.Padding = new Padding(Theme.S(10), 0, 0, 0);
            Controls.Add(List);
            Controls.Add(filterRow);
            Controls.Add(Tabs);
            Controls.Add(footer);
            FilterBox.TextChanged += delegate { List.Filter = FilterBox.Text; UpdateFooter(); };
            FilterBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape) { FilterBox.Text = ""; List.Focus(); e.Handled = e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Enter) { List.Focus(); e.Handled = e.SuppressKeyPress = true; }
            };
            List.SelectionChanged += UpdateFooter;
        }

        public void UpdateFooter()
        {
            var pl = List.List;
            if (pl == null) { footer.Text = ""; return; }
            double total = 0; int unknown = 0, online = 0;
            foreach (var t in pl.Items) { if (t.Duration > 0) total += t.Duration; else unknown++; if (!t.IsLocal) online++; }
            int sel = List.SelectedCount;
            footer.Text = pl.Items.Count + " tracks  ·  " + Fmt.Time(total) + (unknown > 0 ? "+" : "") + (online > 0 ? "  ·  " + online + " online" : "") +
                          (sel > 1 ? "  ·  " + sel + " selected" : "");
        }
    }

    /// A-B fine tuning and the saved sections of the current track.
    sealed class SectionsPanel : WidgetHost
    {
        readonly Player player;
        readonly IconButton aMinus, aPlus, bMinus, bPlus, loopBtn, clearBtn, saveBtn, setA, setB;
        readonly List<Rectangle> rows = new List<Rectangle>();
        int hot = -1;
        Rectangle header;
        public Action SaveClick;

        public SectionsPanel(Player p)
        {
            player = p;
            BackColor = Theme.Bg;
            setA = Add(new IconButton { Text = "Set A", Glyph = "", Tip = "Loop start at the current position ([)" });
            setA.Click = () => player.SetA();
            aMinus = Add(new IconButton { Glyph = "−", Tip = "A earlier by 50 ms (Shift: 500 ms)" });
            aMinus.Click = () => player.NudgeLoop(true, -Step());
            aPlus = Add(new IconButton { Glyph = "+", Tip = "A later by 50 ms (Shift: 500 ms)" });
            aPlus.Click = () => player.NudgeLoop(true, Step());
            setB = Add(new IconButton { Text = "Set B", Glyph = "", Tip = "Loop end at the current position and loop (])" });
            setB.Click = () => player.SetB();
            bMinus = Add(new IconButton { Glyph = "−", Tip = "B earlier by 50 ms (Shift: 500 ms)" });
            bMinus.Click = () => player.NudgeLoop(false, -Step());
            bPlus = Add(new IconButton { Glyph = "+", Tip = "B later by 50 ms (Shift: 500 ms)" });
            bPlus.Click = () => player.NudgeLoop(false, Step());
            loopBtn = Add(new IconButton { Glyph = Ic.Loop, Text = "Loop", Tip = "Repeat the A-B region (L)" });
            loopBtn.Click = () => player.ToggleLoop();
            clearBtn = Add(new IconButton { Glyph = Ic.Clear, Text = "Clear", Tip = "Remove A and B" });
            clearBtn.Click = () => player.ClearLoop();
            saveBtn = Add(new IconButton { Glyph = Ic.Bookmark, Text = "Save section", Tip = "Keep this A-B region with a name (Ctrl+B)" });
            saveBtn.Click = () => SaveClick?.Invoke();
            foreach (var b in new[] { aMinus, aPlus, bMinus, bPlus }) b.GlyphFont = XTheme.TitleFont;
        }

        static double Step() { return (ModifierKeys & Keys.Shift) != 0 ? 0.5 : 0.05; }

        public void Sync()
        {
            bool has = player.Current != null;
            foreach (var w in Widgets) w.Enabled = has;
            loopBtn.Active = player.LoopOn;
            loopBtn.ActiveColor = Theme.Side;
            saveBtn.Enabled = has && player.LoopA >= 0 && player.LoopB > player.LoopA;
            aMinus.Enabled = aPlus.Enabled = has && player.LoopA >= 0;
            bMinus.Enabled = bPlus.Enabled = has && player.LoopB >= 0;
            Relayout();
            Invalidate();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Relayout(); }

        void Relayout()
        {
            if (saveBtn == null) return;
            int x = Theme.S(12), y = Theme.S(46), bh = Theme.S(28), w = Width - Theme.S(24);
            header = new Rectangle(x, Theme.S(8), w, Theme.S(34));
            setA.Bounds = new Rectangle(x, y, Theme.S(62), bh);
            aMinus.Bounds = new Rectangle(x + Theme.S(150), y, bh, bh);
            aPlus.Bounds = new Rectangle(x + Theme.S(180), y, bh, bh);
            y += bh + Theme.S(4);
            setB.Bounds = new Rectangle(x, y, Theme.S(62), bh);
            bMinus.Bounds = new Rectangle(x + Theme.S(150), y, bh, bh);
            bPlus.Bounds = new Rectangle(x + Theme.S(180), y, bh, bh);
            y += bh + Theme.S(8);
            loopBtn.Bounds = new Rectangle(x, y, Theme.S(76), bh);
            clearBtn.Bounds = new Rectangle(x + Theme.S(80), y, Theme.S(80), bh);
            saveBtn.Bounds = new Rectangle(x + Theme.S(164), y, Theme.S(130), bh);
            y += bh + Theme.S(18);
            rows.Clear();
            var secs = player.CurrentSections;
            if (secs != null)
                for (int i = 0; i < secs.Count; i++) rows.Add(new Rectangle(x, y + Theme.S(22) + i * Theme.S(30), w, Theme.S(28)));
            Invalidate();
        }

        int RowAt(Point p) { for (int i = 0; i < rows.Count; i++) if (rows[i].Contains(p)) return i; return -1; }

        protected override void HostMouseMove(MouseEventArgs e)
        {
            int h = RowAt(e.Location);
            if (h != hot) { hot = h; Invalidate(); }
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void HostMouseDown(MouseEventArgs e)
        {
            int i = RowAt(e.Location);
            var secs = player.CurrentSections;
            if (i < 0 || secs == null || i >= secs.Count) return;
            var s = secs[i];
            if (e.Button == MouseButtons.Left) { player.PlaySection(s); return; }
            if (e.Button != MouseButtons.Right) return;
            var m = XTheme.Menu();
            m.Items.Add(Theme.Item("Loop this section", delegate { player.PlaySection(s); }));
            m.Items.Add(Theme.Item("Load as A-B (don't jump)", delegate { player.LoopA = s.A; player.LoopB = s.B; player.LoopOn = false; player.ToggleLoop(); }));
            m.Items.Add(Theme.Item("Rename...", delegate
            {
                string n = InputBox.Ask(FindForm(), "Rename section", "Name:", s.Name);
                if (!string.IsNullOrWhiteSpace(n)) { s.Name = n.Trim(); player.Sections.Dirty = true; Sync(); }
            }));
            m.Items.Add(Theme.Item("Update to current A-B", delegate
            {
                if (player.LoopA >= 0 && player.LoopB > player.LoopA) { s.A = player.LoopA; s.B = player.LoopB; player.Sections.Dirty = true; Sync(); }
            }));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Delete", delegate { player.DeleteSection(s); }));
            XTheme.Popup(this, m, e.Location);
        }

        protected override void PaintBackground(Graphics g)
        {
            g.Clear(BackColor);
            var t = player.Current;
            Theme.Text_(g, t != null ? t.Line : "Nothing playing", Theme.UIBold, Theme.Text, new Rectangle(header.X, header.Y, header.Width, Theme.S(18)),
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            Theme.Text_(g, "Repeat any part of a track: set A and B (also by dragging the markers on the seek bar or right-clicking it).",
                        Theme.UISmall, Theme.TextFaint, new Rectangle(header.X, header.Y + Theme.S(18), header.Width, Theme.S(16)), TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            int vx = setA.Bounds.Right + Theme.S(10);
            Theme.Text_(g, player.LoopA >= 0 ? Fmt.Time(player.LoopA, true) : "—", XTheme.Mono, player.LoopA >= 0 ? Theme.Side : Theme.TextFaint,
                        new Rectangle(vx, setA.Bounds.Y, aMinus.Bounds.X - vx, setA.Bounds.Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            Theme.Text_(g, player.LoopB >= 0 ? Fmt.Time(player.LoopB, true) : "—", XTheme.Mono, player.LoopB >= 0 ? Theme.Side : Theme.TextFaint,
                        new Rectangle(vx, setB.Bounds.Y, bMinus.Bounds.X - vx, setB.Bounds.Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            if (player.LoopA >= 0 && player.LoopB > player.LoopA)
                Theme.Text_(g, "length " + (player.LoopB - player.LoopA).ToString("0.00") + " s", Theme.UISmall, Theme.TextDim,
                            new Rectangle(bPlus.Bounds.Right + Theme.S(12), setA.Bounds.Y, Theme.S(140), setA.Bounds.Height * 2), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);

            var secs = player.CurrentSections;
            int ly = saveBtn.Bounds.Bottom + Theme.S(18);
            Theme.Text_(g, "SAVED SECTIONS" + (secs != null && secs.Count > 0 ? "  ·  click to loop, right-click for more" : ""), Theme.UITiny, Theme.TextFaint,
                        new Rectangle(header.X, ly, header.Width, Theme.S(16)), TextFormatFlags.Left);
            if (secs == null || secs.Count == 0)
            {
                Theme.Text_(g, t == null ? "" : "None yet for this track.", Theme.UI, Theme.TextFaint, new Rectangle(header.X, ly + Theme.S(22), header.Width, Theme.S(20)), TextFormatFlags.Left);
                return;
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < rows.Count && i < secs.Count; i++)
            {
                var r = rows[i];
                var s = secs[i];
                bool active = player.LoopOn && Math.Abs(player.LoopA - s.A) < 0.01 && Math.Abs(player.LoopB - s.B) < 0.01;
                Theme.FillRound(g, active ? Theme.A(Theme.Side, 40) : i == hot ? Theme.Control : XTheme.RowAlt, r, Theme.SF(5));
                XTheme.Glyph(g, Ic.Loop, XTheme.GlyphSmall, active ? Theme.Side : Theme.TextFaint, new Rectangle(r.X + Theme.S(4), r.Y, Theme.S(22), r.Height));
                Theme.Text_(g, s.Name, Theme.UI, Theme.Text, new Rectangle(r.X + Theme.S(30), r.Y, r.Width - Theme.S(200), r.Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                Theme.Text_(g, Fmt.Time(s.A, true) + " – " + Fmt.Time(s.B, true), XTheme.Mono, Theme.TextDim, new Rectangle(r.Right - Theme.S(170), r.Y, Theme.S(162), r.Height),
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }
        }
    }

    /// The Aurelia EQ drawer: power + presets strip, the curve editor and the band bar.
    sealed class EqPanel : Control
    {
        readonly Player player;
        public readonly EqView View;
        public readonly BandBar Bands;
        readonly WidgetHost strip;
        readonly PowerToggle power;
        readonly Button_ presetBtn, analyzerBtn, saveBtn;
        readonly IconButton prevPreset, nextPreset, importBtn, closeBtn;
        public readonly Grip Grip = new Grip { Dock = DockStyle.Top };
        public Action CloseClick;

        public EqPanel(Player p)
        {
            player = p;
            BackColor = Theme.Bg;
            View = new EqView(p) { Dock = DockStyle.Fill };
            Bands = new BandBar(p, View, () => { ((IEqHost)player).StateEdited(); RefreshStrip(); }) { Dock = DockStyle.Bottom };
            View.Edited = RefreshStrip;
            strip = new WidgetHost { Dock = DockStyle.Top, Height = Theme.S(40), BackColor = Theme.Bar };
            power = strip.Add(new PowerToggle { On = p.Cfg.EqPower, Tip = "Aurelia EQ on / bypass" });
            power.Toggled = on => { player.SetEqPower(on); RefreshStrip(); };
            prevPreset = strip.Add(new IconButton { Glyph = "\uE76B", Tip = "Previous preset" });
            prevPreset.Click = () => Step(-1);
            presetBtn = strip.Add(new Button_ { DropArrow = true, Tip = "Presets (shared format with Aurelia.ini)" });
            presetBtn.Click = () => PresetMenu(new Point(presetBtn.Bounds.X, presetBtn.Bounds.Bottom + 2));
            nextPreset = strip.Add(new IconButton { Glyph = "\uE76C", Tip = "Next preset" });
            nextPreset.Click = () => Step(1);
            saveBtn = strip.Add(new Button_ { Text = "Save", Tip = "Save preset" });
            saveBtn.Click = () => SavePreset(false);
            analyzerBtn = strip.Add(new Button_ { DropArrow = true, Flat = true, Tip = "Spectrum analyzer" });
            analyzerBtn.Click = () => AnalyzerMenu(new Point(analyzerBtn.Bounds.X, analyzerBtn.Bounds.Bottom + 2));
            importBtn = strip.Add(new IconButton { Glyph = Ic.Download, Text = "Aurelia presets", Tip = "Import presets from Aurelia.ini" });
            importBtn.Click = () => ImportAurelia(true);
            closeBtn = strip.Add(new IconButton { Glyph = Ic.ChevronDown, Tip = "Hide the EQ (E)" });
            closeBtn.Click = () => CloseClick?.Invoke();
            strip.Resize += delegate { LayoutStrip(); };
            strip.Paint += (s, e) =>
            {
                Theme.Text_(e.Graphics, "Aurelia EQ", Theme.UIBold, p.Cfg.EqPower ? Theme.AccentHi : Theme.TextFaint,
                            new Rectangle(Theme.S(48), 0, Theme.S(90), strip.Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            };
            Grip.Height = Theme.S(4);
            Controls.Add(View);
            Controls.Add(Bands);
            Controls.Add(strip);
            Controls.Add(Grip);
            player.PresetsChanged += RefreshStrip;
            player.EqReplaced += () => { View.StateReplaced(); Bands.SyncOutput(); RefreshStrip(); };
            RefreshStrip();
        }

        void LayoutStrip()
        {
            int h = strip.Height, bh = Theme.S(28), y = (h - bh) / 2;
            power.Bounds = new Rectangle(Theme.S(12), (h - Theme.S(26)) / 2, Theme.S(26), Theme.S(26));
            int x = Theme.S(140);
            prevPreset.Bounds = new Rectangle(x, y, Theme.S(26), bh); x += Theme.S(28);
            presetBtn.Bounds = new Rectangle(x, y, Theme.S(220), bh); x += Theme.S(222);
            nextPreset.Bounds = new Rectangle(x, y, Theme.S(26), bh); x += Theme.S(30);
            saveBtn.Bounds = new Rectangle(x, y, Theme.S(56), bh);
            closeBtn.Bounds = new Rectangle(strip.Width - Theme.S(40), y, Theme.S(30), bh);
            importBtn.Bounds = new Rectangle(closeBtn.Bounds.X - Theme.S(150), y, Theme.S(144), bh);
            analyzerBtn.Bounds = new Rectangle(importBtn.Bounds.X - Theme.S(152), y, Theme.S(146), bh);
            bool room = analyzerBtn.Bounds.X > saveBtn.Bounds.Right + Theme.S(6);
            analyzerBtn.Visible = room;
            importBtn.Visible = importBtn.Bounds.X > saveBtn.Bounds.Right + Theme.S(6);
            strip.Invalidate();
        }

        public void RefreshStrip()
        {
            var c = player.Cfg;
            power.On = c.EqPower;
            string name = c.PresetName;
            if (string.IsNullOrEmpty(name)) presetBtn.Text = c.Eq.Bands.Count == 0 ? "Flat" : "Unsaved";
            else presetBtn.Text = name + (player.PresetModified ? "  •" : "");
            string[] modes = { "Off", "Pre", "Post", "Pre + Post" };
            analyzerBtn.Text = "Analyzer: " + modes[c.AnalyzerMode];
            strip.Invalidate();
        }

        void Step(int d)
        {
            var names = new List<string>(player.Cfg.Presets.Keys);
            if (names.Count == 0) return;
            int i = names.FindIndex(n => string.Equals(n, player.Cfg.PresetName, StringComparison.OrdinalIgnoreCase));
            i = i < 0 ? (d > 0 ? 0 : names.Count - 1) : (i + d + names.Count) % names.Count;
            player.LoadPreset(names[i]);
        }

        void PresetMenu(Point at)
        {
            var m = XTheme.Menu();
            if (player.Cfg.Presets.Count == 0) { var none = new ToolStripMenuItem("No saved presets yet") { Enabled = false }; m.Items.Add(none); }
            foreach (var n in player.Cfg.Presets.Keys)
            {
                string name = n;
                m.Items.Add(XTheme.Check(n, string.Equals(n, player.Cfg.PresetName, StringComparison.OrdinalIgnoreCase), delegate { player.LoadPreset(name); }));
            }
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Save as new preset...", delegate { SavePreset(true); }));
            string cur = player.Cfg.PresetName;
            if (!string.IsNullOrEmpty(cur) && player.Cfg.Presets.ContainsKey(cur))
            {
                var ow = Theme.Item("Save changes to \"" + cur + "\"", delegate { player.SavePreset(cur); });
                ow.Enabled = player.PresetModified;
                m.Items.Add(ow);
                m.Items.Add(Theme.Item("Rename \"" + cur + "\"...", delegate
                {
                    string n = InputBox.Ask(FindForm(), "Rename preset", "New name:", cur);
                    if (string.IsNullOrEmpty(n)) return;
                    var st = player.Cfg.Presets[cur];
                    player.Cfg.Presets.Remove(cur);
                    player.Cfg.Presets[Settings.CleanName(n)] = st;
                    player.Cfg.PresetName = Settings.CleanName(n);
                    player.SettingsDirty = true;
                    RefreshStrip();
                }));
                m.Items.Add(Theme.Item("Delete \"" + cur + "\"", delegate { player.DeletePreset(cur); }));
            }
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Theme.Item("Import presets from Aurelia.ini...", delegate { ImportAurelia(true); }));
            m.Items.Add(Theme.Item("Reset to flat", delegate { player.ResetEq(); }));
            XTheme.Popup(strip, m, at);
        }

        void SavePreset(bool asNew)
        {
            string cur = player.Cfg.PresetName;
            if (!asNew && !string.IsNullOrEmpty(cur) && player.Cfg.Presets.ContainsKey(cur)) { player.SavePreset(cur); return; }
            string n = InputBox.Ask(FindForm(), "Save preset", "Preset name:", string.IsNullOrEmpty(cur) ? "My preset" : cur + " 2");
            if (string.IsNullOrEmpty(n)) return;
            n = Settings.CleanName(n);
            if (n.Length == 0) return;
            if (player.Cfg.Presets.ContainsKey(n) &&
                MessageBox.Show(FindForm(), "Replace the existing preset \"" + n + "\"?", "Xilonen", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            player.SavePreset(n);
        }

        void AnalyzerMenu(Point at)
        {
            var m = XTheme.Menu();
            string[] modes = { "Off", "Pre (input)", "Post (output)", "Pre + Post" };
            for (int i = 0; i < 4; i++)
            {
                int mode = i;
                m.Items.Add(XTheme.Check(modes[i], player.Cfg.AnalyzerMode == i, delegate { player.Cfg.AnalyzerMode = mode; player.SettingsDirty = true; RefreshStrip(); View.Invalidate(); }));
            }
            XTheme.Popup(strip, m, at);
        }

        public void ImportAurelia(bool ask)
        {
            string path = Player.FindAureliaIni();
            if (ask)
            {
                using (var dlg = new OpenFileDialog { Title = "Import Aurelia presets", Filter = "Aurelia settings (Aurelia.ini)|*.ini|All files|*.*" })
                {
                    if (path != null) { dlg.InitialDirectory = System.IO.Path.GetDirectoryName(path); dlg.FileName = System.IO.Path.GetFileName(path); }
                    if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                    path = dlg.FileName;
                }
            }
            if (path == null) return;
            try
            {
                int n = player.ImportAurelia(path);
                if (ask) MessageBox.Show(FindForm(), n == 0 ? "No new presets found." : "Imported " + n + " preset" + (n == 1 ? "" : "s") + " from Aurelia.", "Xilonen",
                                         MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { if (ask) MessageBox.Show(FindForm(), "Couldn't read " + path + ":\n" + ex.Message, "Xilonen", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
    }

    /// One line at the bottom: messages / format info (left), output device (right).
    sealed class StatusBar : WidgetHost
    {
        public string Left_ = "", Right_ = "";
        public double Progress = -1;       // tool download progress
        public bool Warn;
        readonly Button_ outBtn;
        public Action<Point> OutputClick;

        public StatusBar()
        {
            BackColor = Theme.Bar;
            Height = Theme.S(24);
            outBtn = Add(new Button_ { Flat = true, Icon = Glyph.Speaker, DropArrow = true, Tip = "Output device" });
            outBtn.Click = () => OutputClick?.Invoke(new Point(outBtn.Bounds.X, outBtn.Bounds.Y));
        }

        public void SetDevice(string name) { if (outBtn.Text != name) { outBtn.Text = name; OnResize(EventArgs.Empty); } }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (outBtn == null) return;
            int w;
            using (var g = CreateGraphics()) w = Math.Min(Theme.S(320), TextRenderer.MeasureText(g, outBtn.Text, Theme.UI).Width + Theme.S(58));
            outBtn.Bounds = new Rectangle(Width - w - Theme.S(6), Theme.S(1), w, Height - Theme.S(2));
            Invalidate();
        }

        protected override void PaintBackground(Graphics g)
        {
            g.Clear(Theme.Bar);
            using (var pen = new Pen(Theme.BarLine)) g.DrawLine(pen, 0, 0, Width, 0);
            int right = outBtn.Bounds.X - Theme.S(10);
            if (Progress >= 0)
            {
                var pr = new Rectangle(Theme.S(10), Height / 2 - Theme.S(3), Theme.S(120), Theme.S(6));
                Theme.FillRound(g, Theme.Control, pr, Theme.SF(3));
                if (Progress > 0) Theme.FillRound(g, Theme.Accent, new RectangleF(pr.X, pr.Y, (float)(pr.Width * Math.Min(1, Progress)), pr.Height), Theme.SF(3));
            }
            int x = Progress >= 0 ? Theme.S(140) : Theme.S(10);
            Theme.Text_(g, Left_, Theme.UISmall, Warn ? Theme.Warn : Theme.TextDim, new Rectangle(x, 0, Math.Max(0, right - x - Theme.S(200)), Height),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Theme.Text_(g, Right_, Theme.UISmall, Theme.TextFaint, new Rectangle(right - Theme.S(320), 0, Theme.S(320), Height),
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }
}
