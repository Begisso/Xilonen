using System;
using System.Drawing;
using System.Windows.Forms;

namespace Aurelia
{
    /// What the vendored Aurelia EQ editor needs from its host application.
    /// (In Aurelia this was the Controller; in Xilonen it is the player's EQ state + playback engine.)
    interface IEqHost
    {
        EqState State { get; }
        int DisplayRange { get; set; }
        int AnalyzerMode { get; }
        Processor Dsp { get; }
        int SampleRate { get; }   // current processing rate, 0 when nothing is open
        bool Running { get; }     // audio is flowing through the processor
        void StateEdited();
        void MarkDirty();
    }

    /// One line of controls for the selected band (left) and the output gain (right).
    /// Ported from Aurelia's BottomBar.
    sealed class BandBar : WidgetHost
    {
        readonly IEqHost ctl;
        readonly EqView eq;
        readonly PowerToggle bandPower;
        readonly Button_ bandBtn, shapeBtn, delBtn;
        readonly Knob kFreq, kGain, kQ, kMS;
        readonly Segmented placement;
        readonly Widget[] bandWidgets;
        public readonly Knob Output;
        int bandEnd;

        public BandBar(IEqHost c, EqView e, Action outputEdited)
        {
            ctl = c; eq = e;
            BackColor = Theme.Bar;
            SetStyle(ControlStyles.Selectable, false); // keep keyboard focus on the EQ display (arrows, Del)

            bandPower = Add(new PowerToggle { Tip = "Enable / bypass band (double-click node)" });
            bandPower.Toggled = on => EditBand(b => b.Enabled = on);
            bandBtn = Add(new Button_ { DropArrow = true, Flat = true, Tip = "Pick a band" });
            bandBtn.Click = ShowBandList;
            shapeBtn = Add(new Button_ { DropArrow = true, Tip = "Filter shape (and slope for cuts)" });
            shapeBtn.Click = ShowShapeMenu;
            kFreq = Add(new Knob { Label = "FREQ", Min = EqView.FMin, Max = EqView.FMax, Log = true, Default = 1000, Format = Num.FormatFreq, Tip = "Frequency (10 Hz - 24 kHz)" });
            kFreq.Changed = v => EditBand(b => b.Freq = v);
            kGain = Add(new Knob { Label = "GAIN", Min = -Band.MaxGain, Max = Band.MaxGain, Bipolar = true, Default = 0, Format = Num.FormatDb, Tip = "Gain (±30 dB)" });
            kGain.Changed = v => EditBand(b => b.Gain = Math.Round(v, 2));
            kQ = Add(new Knob { Label = "Q", Min = Band.MinQ, Max = Band.MaxQ, Log = true, Default = 1, Format = Num.FormatQ, Tip = "Q / bandwidth (0.025 - 40); for cuts: resonance" });
            kQ.Changed = v => EditBand(b => b.Q = v);
            placement = Add(new Segmented { Options = new[] { "Stereo", "M/S" }, Tip = "Process this band on L/R together, or on Mid/Side" });
            placement.SelectedChanged = i => EditBand(b => b.MidSide = i == 1);
            kMS = Add(new Knob { Label = "MID · SIDE", Min = -1, Max = 1, Bipolar = true, Default = 0, Format = Num.FormatMS, Accent = Theme.Side,
                                 Tip = "Mid ← → Side. Centre = both. Double-click = centre, right-click = type (mid / side / -0.5 ...)" });
            kMS.Changed = v => EditBand(b => b.MS = Math.Round(v, 3));
            delBtn = Add(new Button_ { Icon = Glyph.Close, Flat = true, Tip = "Delete band (Del / Alt+click node)" });
            delBtn.Click = () => { if (eq.Selected >= 0) eq.DeleteBand(eq.Selected); };
            bandWidgets = new Widget[] { bandPower, bandBtn, shapeBtn, kFreq, kGain, kQ, placement, kMS, delBtn };
            foreach (var k in new[] { kFreq, kGain, kQ, kMS }) { k.Compact = true; k.KnobSize = Theme.S(30); }

            Output = Add(new Knob { Label = "OUTPUT", Min = -24, Max = 24, Default = 0, Bipolar = true, Compact = true, Format = Num.FormatDb, Tip = "EQ output gain (a limiter prevents clipping)" });
            Output.Changed = v => { ctl.State.OutputGain = Math.Round(v, 1); outputEdited?.Invoke(); };

            Height = Theme.S(58);
            eq.BandUiChanged = SyncBand;
            SyncBand();
            SyncOutput();
        }

        void EditBand(Action<Band> change)
        {
            var b = eq.SelectedBand;
            if (b == null) return;
            change(b);
            eq.BandsChanged();
        }

        void SyncBand()
        {
            var b = eq.SelectedBand;
            bool vis = b != null;
            foreach (var w in bandWidgets) w.Visible = vis;
            if (vis)
            {
                int n = eq.Selected + 1;
                bandPower.On = b.Enabled;
                bandBtn.Text = "Band " + n;
                bandBtn.TextColor = eq.BandColor(b);
                bandBtn.Tip = "Band " + n + " of " + ctl.State.Bands.Count + " (max " + EqState.MaxBands + "). Click to pick another.";
                shapeBtn.Text = Band.TypeNames[(int)b.Type] + (b.HasSlope ? "  " + b.Slope + " dB/oct" : "");
                kFreq.Value = Math.Max(EqView.FMin, Math.Min(EqView.FMax, b.Freq));
                kGain.Value = b.Gain;
                kGain.Enabled = b.HasGain;
                kQ.Value = b.Q;
                kQ.Default = b.HasSlope || b.Type == FilterType.LowShelf || b.Type == FilterType.HighShelf ? 0.7071 : 1;
                kQ.Enabled = !(b.HasSlope && b.Slope == 6);
                placement.Selected = b.MidSide ? 1 : 0;
                kMS.Value = b.MS;
                kMS.Enabled = b.MidSide;
            }
            Invalidate();
        }

        public void SyncOutput()
        {
            Output.Value = ctl.State.OutputGain;
            Invalidate();
        }

        void ShowBandList()
        {
            var m = Theme.Menu();
            var bands = ctl.State.Bands;
            for (int i = 0; i < bands.Count; i++)
            {
                int idx = i;
                var b = bands[i];
                var it = Theme.Item((i + 1) + "   " + Band.TypeNames[(int)b.Type] + "   " + b.Describe() + (b.Enabled ? "" : "   (off)"), delegate { eq.SelectBand(idx); });
                it.Checked = i == eq.Selected;
                m.Items.Add(it);
            }
            PopupAbove(m, bandBtn);
        }

        void ShowShapeMenu()
        {
            var b = eq.SelectedBand;
            if (b == null) return;
            var m = Theme.Menu();
            eq.AddShapeItems(m.Items);
            if (b.HasSlope) { m.Items.Add(new ToolStripSeparator()); eq.AddSlopeItems(m.Items); }
            PopupAbove(m, shapeBtn);
        }

        void PopupAbove(ContextMenuStrip m, Widget anchor)
        {
            m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };
            m.Show(this, new Point(anchor.Bounds.X, anchor.Bounds.Y - Theme.S(2)), ToolStripDropDownDirection.AboveRight);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Output == null) return;
            int mid = Height / 2, x = Theme.S(14);
            bandPower.Bounds = new Rectangle(x, mid - Theme.S(13), Theme.S(26), Theme.S(26)); x += Theme.S(32);
            bandBtn.Bounds = new Rectangle(x, mid - Theme.S(14), Theme.S(84), Theme.S(28)); x += Theme.S(90);
            shapeBtn.Bounds = new Rectangle(x, mid - Theme.S(14), Theme.S(150), Theme.S(28)); x += Theme.S(164);
            kFreq.Bounds = new Rectangle(x, mid - Theme.S(20), Theme.S(96), Theme.S(40)); x += Theme.S(100);
            kGain.Bounds = new Rectangle(x, mid - Theme.S(20), Theme.S(94), Theme.S(40)); x += Theme.S(98);
            kQ.Bounds = new Rectangle(x, mid - Theme.S(20), Theme.S(78), Theme.S(40)); x += Theme.S(90);
            placement.Bounds = new Rectangle(x, mid - Theme.S(13), Theme.S(96), Theme.S(26)); x += Theme.S(104);
            kMS.Bounds = new Rectangle(x, mid - Theme.S(20), Theme.S(92), Theme.S(40)); x += Theme.S(96);
            delBtn.Bounds = new Rectangle(x, mid - Theme.S(13), Theme.S(26), Theme.S(26)); x += Theme.S(26);
            bandEnd = x;
            Output.Bounds = new Rectangle(Width - Theme.S(124), mid - Theme.S(20), Theme.S(110), Theme.S(40));
            // narrow window: the Mid/Side controls give way to the output knob
            bool roomy = Output.Bounds.X > bandEnd + Theme.S(8);
            if (eq.SelectedBand != null) { placement.Visible = roomy; kMS.Visible = roomy; }
            Invalidate();
        }

        protected override void PaintBackground(Graphics g)
        {
            g.Clear(Theme.Bar);
            using (var pen = new Pen(Theme.BarLine)) g.DrawLine(pen, 0, 0, Width, 0);
            var b = eq.SelectedBand;
            if (b != null)
            {
                using (var br = new SolidBrush(eq.BandColor(b))) g.FillRectangle(br, Theme.S(14), 0, Math.Min(bandEnd, Output.Bounds.X - Theme.S(8)) - Theme.S(14), Theme.S(2));
            }
            else
            {
                Theme.Text_(g, "Click a band node to edit it  ·  double-click the graph to add one", Theme.UI, Theme.TextFaint,
                            new Rectangle(Theme.S(16), 0, Math.Max(0, Output.Bounds.X - Theme.S(32)), Height),
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
    }
}
