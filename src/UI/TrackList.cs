using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// Owner-drawn, virtualised playlist view: only visible rows are painted, so 100k-item playlists stay smooth.
    sealed class TrackList : Control
    {
        Playlist list;
        List<int> view;                 // filtered indices (null = all)
        string filter = "";
        int top;                         // first visible view row
        int focus = -1, anchor = -1;
        int hover = -1;
        int rowH;
        bool dragArmed, dragging;
        Point downAt;
        int dropRow = -1;
        bool sbDrag;
        int sbGrab;

        public Func<Track> NowPlaying;
        public Func<bool> IsPaused;
        public SectionStore Sections;
        public event Action<Track> Activate;
        public event Action<Point> MenuRequested;
        public event Action<int, string[]> FilesDropped;
        public event Action<int, string> TextDropped;
        public event Action<int, List<Track>> TracksDropped;
        public event Action Edited;          // reorder / delete
        public event Action SelectionChanged;
        public event Action<Track> DownloadClicked;   // the row's download button (or a running download: cancel)
        Point mouse = new Point(-1, -1);

        Rectangle DlRect(Rectangle row, int durW) { return new Rectangle(row.Right - durW - Theme.S(6) - Theme.S(30), row.Y, Theme.S(28), row.Height); }

        public TrackList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Theme.Bg;
            rowH = Theme.S(26);
            AllowDrop = true;
            TabStop = true;
        }

        public Playlist List
        {
            get { return list; }
            set
            {
                if (list != null) { list.TopRow = top; list.Focus = focus; }
                list = value;
                filter = "";
                view = null;
                top = list != null ? Math.Max(0, list.TopRow) : 0;
                focus = list != null ? list.Focus : -1;
                anchor = focus;
                ClampTop();
                Invalidate();
            }
        }

        public string Filter
        {
            get { return filter; }
            set { filter = value ?? ""; RebuildView(); }
        }

        public void RebuildView()
        {
            if (list == null || filter.Trim().Length == 0) view = null;
            else
            {
                var terms = filter.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                view = new List<int>();
                for (int i = 0; i < list.Items.Count; i++)
                {
                    var t = list.Items[i];
                    string hay = (t.Line + " " + t.Album + " " + t.Location).ToLowerInvariant();
                    bool ok = true;
                    foreach (var term in terms) if (hay.IndexOf(term, StringComparison.Ordinal) < 0) { ok = false; break; }
                    if (ok) view.Add(i);
                }
            }
            ClampTop();
            Invalidate();
        }

        int Count { get { return list == null ? 0 : view != null ? view.Count : list.Items.Count; } }
        int ItemAt(int row) { return view != null ? view[row] : row; }
        Track TrackAt(int row) { return list.Items[ItemAt(row)]; }
        int RowOfItem(int item) { return view == null ? item : view.IndexOf(item); }

        int VisibleRows { get { return Math.Max(1, ClientSize.Height / rowH); } }
        Rectangle ScrollRect { get { return new Rectangle(ClientSize.Width - Theme.S(10), 0, Theme.S(10), ClientSize.Height); } }
        bool HasScroll { get { return Count > VisibleRows; } }

        void ClampTop()
        {
            int max = Math.Max(0, Count - VisibleRows);
            if (top > max) top = max;
            if (top < 0) top = 0;
        }

        public void EnsureVisible(int row)
        {
            if (row < 0) return;
            if (row < top) top = row;
            else if (row >= top + VisibleRows) top = row - VisibleRows + 1;
            ClampTop();
            Invalidate();
        }

        /// Scrolls to and focuses a track (e.g. the one playing).
        public void Reveal(Track t)
        {
            if (list == null || t == null) return;
            int item = list.Items.IndexOf(t);
            if (item < 0) return;
            int row = RowOfItem(item);
            if (row < 0) { Filter = ""; row = item; }
            focus = anchor = row;
            if (row < top || row >= top + VisibleRows) { top = row - VisibleRows / 3; ClampTop(); }
            Invalidate();
        }

        public List<Track> SelectedTracks()
        {
            var r = new List<Track>();
            if (list == null) return r;
            foreach (var t in list.Items) if (t.Sel) r.Add(t);
            if (r.Count == 0 && focus >= 0 && focus < Count) r.Add(TrackAt(focus));
            return r;
        }

        public int SelectedCount { get { int n = 0; if (list != null) foreach (var t in list.Items) if (t.Sel) n++; return n; } }

        public Track FocusedTrack { get { return list != null && focus >= 0 && focus < Count ? TrackAt(focus) : null; } }

        /// Insertion index (in the playlist) for new items: after the focused row, or at the end.
        public int InsertIndex { get { return list == null ? 0 : (focus >= 0 && focus < Count && view == null ? ItemAt(focus) + 1 : list.Items.Count); } }

        public void SelectAll() { if (list == null) return; foreach (var t in list.Items) t.Sel = true; Invalidate(); SelectionChanged?.Invoke(); }

        void ClearSel() { if (list != null) foreach (var t in list.Items) t.Sel = false; }

        public void SelectItems(IEnumerable<Track> tracks)
        {
            ClearSel();
            int first = -1;
            foreach (var t in tracks)
            {
                t.Sel = true;
                int i = list.Items.IndexOf(t);
                if (i >= 0 && (first < 0 || i < first)) first = i;
            }
            if (first >= 0) { focus = anchor = RowOfItem(first); EnsureVisible(focus); }
            Invalidate();
            SelectionChanged?.Invoke();
        }

        public void RemoveSelected()
        {
            if (list == null) return;
            var sel = SelectedTracks();
            if (sel.Count == 0) return;
            var set = new HashSet<Track>(sel);
            list.Items.RemoveAll(t => set.Contains(t));
            RebuildView();
            if (focus >= Count) focus = Count - 1;
            anchor = focus;
            if (focus >= 0) TrackAt(focus).Sel = true;
            Edited?.Invoke();
            Invalidate();
        }

        // ---------------------------------------------------------------- painting

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            if (list == null) return;
            int n = Count;
            int w = ClientSize.Width - (HasScroll ? Theme.S(12) : 0);
            if (n == 0)
            {
                string msg = filter.Length > 0 ? "No matches for \"" + filter + "\"" :
                    "Empty playlist\n\nDrop files, folders or links here  ·  search with Everything or online on the right\nCtrl+O open  ·  Ctrl+L add link  ·  Ctrl+I import Excel";
                TextRenderer.DrawText(g, msg, Theme.UI, new Rectangle(0, Theme.S(40), w, Theme.S(120)), Theme.TextFaint,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak);
                return;
            }
            var playing = NowPlaying?.Invoke();
            bool paused = IsPaused != null && IsPaused();
            int digits = Math.Max(2, n.ToString().Length);
            int numW = Theme.S(10) + digits * Theme.S(7);
            int badgeW = Theme.S(32), durW = Theme.S(52);
            int last = Math.Min(n, top + VisibleRows + 1);
            for (int row = top; row < last; row++)
            {
                var t = TrackAt(row);
                var r = new Rectangle(0, (row - top) * rowH, w, rowH);
                if (!r.IntersectsWith(e.ClipRectangle)) continue;
                Color bg = t.Sel ? (Focused ? XTheme.RowSelFocus : XTheme.RowSel) : row == hover ? XTheme.RowHover : (row & 1) == 1 ? XTheme.RowAlt : BackColor;
                using (var b = new SolidBrush(bg)) g.FillRectangle(b, r);
                if (row == focus && Focused) using (var p = new Pen(Theme.A(Theme.Accent, 120))) g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);

                bool isPlaying = t == playing;
                Color fg = t.Error != null ? XTheme.Error : isPlaying ? Theme.AccentHi : Theme.Text;
                var numR = new Rectangle(r.X + Theme.S(4), r.Y, numW - Theme.S(8), r.Height);
                if (isPlaying) XTheme.Glyph(g, paused ? Ic.Pause : Ic.Play, XTheme.GlyphSmall, Theme.Accent, numR);
                else Theme.Text_(g, (ItemAt(row) + 1).ToString(), Theme.UISmall, Theme.TextFaint, numR, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);

                int x = r.X + numW + Theme.S(4);
                XTheme.DrawBadge(g, t.Source, new Rectangle(x, r.Y + (rowH - Theme.S(14)) / 2, badgeW, Theme.S(14)));
                x += badgeW + Theme.S(8);
                int right = r.Right - durW - Theme.S(6);
                // download slot: button on hover, progress while running, a faint check once saved
                var dr = DlRect(r, durW);
                if (t.DlProgress >= 0 || t.DlQueued)
                    Theme.Text_(g, t.DlQueued ? "…" : ((int)(t.DlProgress * 100)) + "%", Theme.UISmall, Theme.Accent, dr, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                else if (!t.IsLocal && row == hover)
                {
                    bool hot = dr.Contains(mouse);
                    if (hot) { g.SmoothingMode = SmoothingMode.AntiAlias; Theme.FillRound(g, Theme.ControlHi, Rectangle.Inflate(dr, 0, -Theme.S(3)), Theme.SF(4)); }
                    XTheme.Glyph(g, Ic.Download, XTheme.GlyphSmall, hot ? Theme.AccentHi : Theme.TextDim, dr);
                }
                else if (t.IsLocal && t.Origin.Length > 0)
                    XTheme.Glyph(g, "\uE73E", XTheme.GlyphSmall, Theme.A(Theme.Side, 150), dr);
                right = dr.X - Theme.S(2);
                var secs = Sections != null ? Sections.Get(t.Location) : null;
                if (secs != null && secs.Count > 0)
                {
                    var sr = new Rectangle(right - Theme.S(26), r.Y, Theme.S(26), r.Height);
                    Theme.Text_(g, "⟲" + secs.Count, Theme.UISmall, Theme.Side, sr, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                    right -= Theme.S(30);
                }
                if (t.IsVideo)
                {
                    XTheme.Glyph(g, Ic.Video, XTheme.GlyphSmall, Theme.TextFaint, new Rectangle(right - Theme.S(20), r.Y, Theme.S(18), r.Height));
                    right -= Theme.S(22);
                }
                var tr = new Rectangle(x, r.Y, Math.Max(0, right - x), r.Height);
                if (string.IsNullOrEmpty(t.Artist))
                    Theme.Text_(g, t.DisplayTitle, Theme.UI, fg, tr, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                else
                {
                    // "Artist — Title" with the artist dimmed
                    string artist = t.Artist + "  —  ";
                    int aw = Math.Min(tr.Width / 2, TextRenderer.MeasureText(g, artist, Theme.UI, Size.Empty, TextFormatFlags.NoPadding).Width);
                    Theme.Text_(g, artist, Theme.UI, t.Error != null ? fg : isPlaying ? Theme.Accent : Theme.TextDim, new Rectangle(tr.X, tr.Y, aw, tr.Height),
                                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    Theme.Text_(g, t.DisplayTitle, Theme.UI, fg, new Rectangle(tr.X + aw, tr.Y, Math.Max(0, tr.Width - aw), tr.Height),
                                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
                string dur = t.Error != null ? "error" : t.Duration > 0 ? Fmt.Time(t.Duration) : "";
                Theme.Text_(g, dur, Theme.UISmall, t.Error != null ? XTheme.Error : Theme.TextDim, new Rectangle(r.Right - durW - Theme.S(6), r.Y, durW, r.Height),
                            TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }
            if (dragging && dropRow >= 0)
            {
                int y = (dropRow - top) * rowH;
                using (var p = new Pen(Theme.Accent, Theme.SF(2))) g.DrawLine(p, 0, y, w, y);
            }
            if (HasScroll)
            {
                var sr = ScrollRect;
                using (var b = new SolidBrush(Color.FromArgb(24, 25, 29))) g.FillRectangle(b, sr);
                var th = Thumb();
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Theme.FillRound(g, sbDrag ? Theme.AccentDim : Theme.ControlLine, new RectangleF(th.X + Theme.S(2), th.Y, th.Width - Theme.S(4), th.Height), Theme.SF(3));
            }
        }

        Rectangle Thumb()
        {
            var sr = ScrollRect;
            int n = Count, vis = VisibleRows;
            int h = Math.Max(Theme.S(24), sr.Height * vis / Math.Max(1, n));
            int range = Math.Max(1, n - vis);
            int y = (int)((sr.Height - h) * (top / (double)range));
            return new Rectangle(sr.X, y, sr.Width, h);
        }

        // ---------------------------------------------------------------- mouse

        int RowAt(int y) { int r = top + y / rowH; return r >= 0 && r < Count ? r : -1; }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            top -= e.Delta / 120 * 3;
            ClampTop();
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (list == null) return;
            if (HasScroll && ScrollRect.Contains(e.Location))
            {
                var th = Thumb();
                if (th.Contains(e.Location)) { sbDrag = true; sbGrab = e.Y - th.Y; Capture = true; }
                else { top += e.Y < th.Y ? -VisibleRows : VisibleRows; ClampTop(); }
                Invalidate();
                return;
            }
            int row = RowAt(e.Y);
            if (row >= 0 && e.Button == MouseButtons.Left && DlRect(new Rectangle(0, (row - top) * rowH, ClientSize.Width - (HasScroll ? Theme.S(12) : 0), rowH), Theme.S(52)).Contains(e.Location))
            {
                var dt = TrackAt(row);
                if (!dt.IsLocal || dt.Downloading) { DownloadClicked?.Invoke(dt); return; }
            }
            if (e.Button == MouseButtons.Right)
            {
                if (row >= 0 && !TrackAt(row).Sel) { ClearSel(); TrackAt(row).Sel = true; focus = anchor = row; SelectionChanged?.Invoke(); }
                Invalidate();
                MenuRequested?.Invoke(e.Location);
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            if (row < 0) { ClearSel(); focus = -1; Invalidate(); SelectionChanged?.Invoke(); return; }
            bool ctrl = (ModifierKeys & Keys.Control) != 0, shift = (ModifierKeys & Keys.Shift) != 0;
            var t = TrackAt(row);
            if (shift && anchor >= 0)
            {
                if (!ctrl) ClearSel();
                for (int i = Math.Min(anchor, row); i <= Math.Max(anchor, row); i++) TrackAt(i).Sel = true;
                focus = row;
            }
            else if (ctrl) { t.Sel = !t.Sel; focus = anchor = row; }
            else
            {
                if (!t.Sel) { ClearSel(); t.Sel = true; }
                else dragArmed = true; // click on a selection: maybe a drag, else collapse on mouse up
                focus = anchor = row;
            }
            dragArmed = dragArmed || (!ctrl && !shift);
            downAt = e.Location;
            Invalidate();
            SelectionChanged?.Invoke();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (sbDrag)
            {
                var sr = ScrollRect;
                var th = Thumb();
                int range = Math.Max(1, sr.Height - th.Height);
                top = (int)Math.Round((e.Y - sbGrab) / (double)range * Math.Max(0, Count - VisibleRows));
                ClampTop();
                Invalidate();
                return;
            }
            if (dragArmed && e.Button == MouseButtons.Left && view == null &&
                (Math.Abs(e.Y - downAt.Y) > SystemInformation.DragSize.Height || Math.Abs(e.X - downAt.X) > SystemInformation.DragSize.Width * 3))
            {
                dragArmed = false;
                var data = new DataObject();
                data.SetData(typeof(List<Track>), SelectedTracks());
                var sb = new StringBuilder();
                foreach (var t in SelectedTracks()) sb.AppendLine(t.Location);
                data.SetText(sb.ToString());
                dragging = true;
                try { DoDragDrop(data, DragDropEffects.Move | DragDropEffects.Copy); }
                finally { dragging = false; dropRow = -1; Invalidate(); }
                return;
            }
            int row = RowAt(e.Y);
            if (HasScroll && ScrollRect.Contains(e.Location)) row = -1;
            mouse = e.Location;
            if (row != hover) { hover = row; Invalidate(); }
            else if (row >= 0) Invalidate(new Rectangle(0, (row - top) * rowH, ClientSize.Width, rowH)); // download button hover
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != -1) { hover = -1; Invalidate(); } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (sbDrag) { sbDrag = false; Capture = false; Invalidate(); return; }
            if (dragArmed && e.Button == MouseButtons.Left && (ModifierKeys & (Keys.Control | Keys.Shift)) == 0)
            {
                int row = RowAt(e.Y);
                if (row >= 0) { ClearSel(); TrackAt(row).Sel = true; Invalidate(); SelectionChanged?.Invoke(); }
            }
            dragArmed = false;
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left || (HasScroll && ScrollRect.Contains(e.Location))) return;
            int row = RowAt(e.Y);
            if (row >= 0) Activate?.Invoke(TrackAt(row));
        }

        // ---------------------------------------------------------------- drag & drop

        int DropRowAt(Point screen)
        {
            var p = PointToClient(screen);
            int row = top + (p.Y + rowH / 2) / rowH;
            return Math.Max(0, Math.Min(Count, row));
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            if (list == null) { e.Effect = DragDropEffects.None; return; }
            if (e.Data.GetDataPresent(typeof(List<Track>))) e.Effect = dragging ? DragDropEffects.Move : DragDropEffects.Copy;
            else if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text)) e.Effect = DragDropEffects.Copy;
            else { e.Effect = DragDropEffects.None; return; }
            int r = DropRowAt(new Point(e.X, e.Y));
            var p = PointToClient(new Point(e.X, e.Y));
            if (p.Y < rowH && top > 0) { top--; Invalidate(); }
            else if (p.Y > ClientSize.Height - rowH && top < Count - VisibleRows) { top++; Invalidate(); }
            if (r != dropRow) { dropRow = r; Invalidate(); }
        }

        protected override void OnDragLeave(EventArgs e) { base.OnDragLeave(e); dropRow = -1; Invalidate(); }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            if (list == null) return;
            int row = DropRowAt(new Point(e.X, e.Y));
            int index = view == null ? row : list.Items.Count;
            dropRow = -1;
            if (e.Data.GetDataPresent(typeof(List<Track>)))
            {
                var tracks = (List<Track>)e.Data.GetData(typeof(List<Track>));
                if (dragging && view == null)
                {
                    // internal reorder
                    var set = new HashSet<Track>(tracks);
                    int before = 0;
                    for (int i = 0; i < index && i < list.Items.Count; i++) if (set.Contains(list.Items[i])) before++;
                    list.Items.RemoveAll(t => set.Contains(t));
                    index = Math.Max(0, Math.Min(list.Items.Count, index - before));
                    list.Items.InsertRange(index, tracks);
                    focus = anchor = index;
                    Edited?.Invoke();
                }
                else TracksDropped?.Invoke(index, tracks);
            }
            else if (e.Data.GetDataPresent(DataFormats.FileDrop)) FilesDropped?.Invoke(index, (string[])e.Data.GetData(DataFormats.FileDrop));
            else
            {
                string text = e.Data.GetData(DataFormats.UnicodeText) as string ?? e.Data.GetData(DataFormats.Text) as string;
                if (!string.IsNullOrEmpty(text)) TextDropped?.Invoke(index, text);
            }
            Invalidate();
        }

        // ---------------------------------------------------------------- keyboard

        protected override bool IsInputKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            return k == Keys.Up || k == Keys.Down || k == Keys.PageUp || k == Keys.PageDown || k == Keys.Home || k == Keys.End || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (list == null || Count == 0) return;
            int f = focus < 0 ? 0 : focus;
            switch (e.KeyCode)
            {
                case Keys.Up: f--; break;
                case Keys.Down: f++; break;
                case Keys.PageUp: f -= VisibleRows - 1; break;
                case Keys.PageDown: f += VisibleRows - 1; break;
                case Keys.Home: f = 0; break;
                case Keys.End: f = Count - 1; break;
                case Keys.Enter: if (focus >= 0) Activate?.Invoke(TrackAt(focus)); e.Handled = true; return;
                case Keys.Delete: RemoveSelected(); e.Handled = true; return;
                case Keys.A: if (e.Control) { SelectAll(); e.Handled = true; } return;
                default: return;
            }
            f = Math.Max(0, Math.Min(Count - 1, f));
            if (e.Shift && anchor >= 0)
            {
                ClearSel();
                for (int i = Math.Min(anchor, f); i <= Math.Max(anchor, f); i++) TrackAt(i).Sel = true;
            }
            else { ClearSel(); TrackAt(f).Sel = true; anchor = f; }
            focus = f;
            EnsureVisible(f);
            e.Handled = true;
            SelectionChanged?.Invoke();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnResize(EventArgs e) { base.OnResize(e); ClampTop(); }
    }
}
