// Xilonen logo tool: background removal + 4-colour simplification + icon export.
// Build & run with tools\make-logo.ps1 (compiled the same way as the app).
//
//   LogoTool analyze <source.png>
//   LogoTool make    <source.png> <outDir>
//
// Output: xilonen.png (1024 px master, exactly 4 opaque colours + transparent background,
// anti-aliased only along the silhouette), xilonen.ico (16..256), preview.png (checkerboard).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

static class LogoTool
{
    // The four logo colours.
    public static readonly Color Ink = Color.FromArgb(24, 22, 26);        // outline, stripes, pupils
    public static readonly Color Amber = Color.FromArgb(240, 138, 36);    // fur
    public static readonly Color Cream = Color.FromArgb(247, 242, 233);   // muzzle, chest, eye shine
    public static readonly Color Coral = Color.FromArgb(226, 92, 84);     // ears, nose, brow marks
    static readonly Color[] Palette = { Ink, Amber, Cream, Coral };

    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "analyze") { Analyze(args[1]); return 0; }
        if (args.Length >= 3 && args[0] == "make") { Make(args[1], args[2]); return 0; }
        Console.WriteLine("usage: LogoTool analyze <png> | make <png> <outDir>");
        return 1;
    }

    // ------------------------------------------------------------------ pixels

    sealed class Img
    {
        public int W, H;
        public int[] Px; // ARGB
        public Img(int w, int h) { W = w; H = h; Px = new int[w * h]; }

        public static Img Load(Bitmap src)
        {
            var img = new Img(src.Width, src.Height);
            using (var b = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(b)) { g.Clear(Color.White); g.DrawImageUnscaled(src, 0, 0); }
                var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                Marshal.Copy(d.Scan0, img.Px, 0, img.Px.Length);
                b.UnlockBits(d);
            }
            return img;
        }

        /// Raw 32bpp ARGB copy of a 32bpp bitmap (keeps alpha).
        public static Img Load32(Bitmap b)
        {
            var img = new Img(b.Width, b.Height);
            var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(d.Scan0, img.Px, 0, img.Px.Length);
            b.UnlockBits(d);
            return img;
        }

        public void Store(Bitmap b)
        {
            var d = b.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(Px, 0, d.Scan0, Px.Length);
            b.UnlockBits(d);
        }

        public Bitmap ToBitmap()
        {
            var b = new Bitmap(W, H, PixelFormat.Format32bppArgb);
            var d = b.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(Px, 0, d.Scan0, Px.Length);
            b.UnlockBits(d);
            return b;
        }
    }

    static Bitmap Resize(Image src, int w, int h)
    {
        var b = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(b))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Color.Transparent);
            using (var ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
        }
        return b;
    }

    // ------------------------------------------------------------------ colour maths

    static void Lab(int argb, out double L, out double A, out double B)
    {
        double r = Lin(((argb >> 16) & 255) / 255.0), g = Lin(((argb >> 8) & 255) / 255.0), b = Lin((argb & 255) / 255.0);
        double x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047;
        double y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        double z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883;
        x = F(x); y = F(y); z = F(z);
        L = 116 * y - 16; A = 500 * (x - y); B = 200 * (y - z);
    }
    static double Lin(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    static double F(double t) => t > 0.008856 ? Math.Pow(t, 1 / 3.0) : 7.787 * t + 16 / 116.0;

    static int Lum(int argb) => (((argb >> 16) & 255) * 299 + ((argb >> 8) & 255) * 587 + (argb & 255) * 114) / 1000;

    static bool IsBackgroundish(int argb)
    {
        int r = (argb >> 16) & 255, g = (argb >> 8) & 255, b = argb & 255;
        int mn = Math.Min(r, Math.Min(g, b)), mx = Math.Max(r, Math.Max(g, b));
        return mn > 222 && mx - mn < 26;
    }

    /// Nearest palette entry in Lab, with a hue rule so the green irises read as amber cat eyes
    /// and the pale blue eye tint / grey fur shading fold into cream.
    static int Classify(int argb)
    {
        Lab(argb, out double L, out double a, out double bb);
        double chroma = Math.Sqrt(a * a + bb * bb);
        if (L < 30) return 0;                                   // ink
        if (a < -8 && bb > 10 && L < 92) return 1;              // green iris -> amber
        if (chroma < 14 && L > 62) return 2;                    // greys / pale blue -> cream
        int best = 0; double bd = double.MaxValue;
        for (int i = 0; i < Palette.Length; i++)
        {
            Lab(Palette[i].ToArgb(), out double pl, out double pa, out double pb);
            double wl = i == 0 ? 1.15 : 1.0;                    // keep mid-browns out of the ink
            double d = wl * (L - pl) * (L - pl) + (a - pa) * (a - pa) + (bb - pb) * (bb - pb);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    // ------------------------------------------------------------------ analyze

    static void Analyze(string path)
    {
        using (var bmp = (Bitmap)Image.FromFile(path))
        {
            var img = Img.Load(bmp);
            Console.WriteLine($"{img.W}x{img.H}");
            var hist = new Dictionary<int, int>();
            foreach (int p in img.Px)
            {
                if (IsBackgroundish(p)) continue;
                int q = ((p >> 16) & 0xF0) << 16 | ((p >> 8) & 0xF0) << 8 | (p & 0xF0);
                hist.TryGetValue(q, out int n); hist[q] = n + 1;
            }
            foreach (var kv in hist.OrderByDescending(k => k.Value).Take(40))
                Console.WriteLine($"#{kv.Key:X6}  {kv.Value,7}  -> {Classify(kv.Key | unchecked((int)0xFF000000))}");
        }
    }

    // ------------------------------------------------------------------ make

    static void Make(string path, string outDir)
    {
        Directory.CreateDirectory(outDir);
        Img src;
        using (var orig = (Bitmap)Image.FromFile(path))
        using (var up = Resize(orig, orig.Width * 2, orig.Height * 2)) // work at 2x so the flat regions get smooth borders
            src = Img.Load(up);
        int W = src.W, H = src.H, N = W * H;

        // 1. background = near-white region connected to the image border
        var bg = new bool[N];
        var q = new Queue<int>();
        for (int x = 0; x < W; x++) { Seed(x, 0); Seed(x, H - 1); }
        for (int y = 0; y < H; y++) { Seed(0, y); Seed(W - 1, y); }
        void Seed(int x, int y) { int i = y * W + x; if (!bg[i] && IsBackgroundish(src.Px[i])) { bg[i] = true; q.Enqueue(i); } }
        while (q.Count > 0)
        {
            int i = q.Dequeue(), x = i % W, y = i / W;
            if (x > 0) Seed(x - 1, y);
            if (x < W - 1) Seed(x + 1, y);
            if (y > 0) Seed(x, y - 1);
            if (y < H - 1) Seed(x, y + 1);
        }

        // distance (in px, chessboard, capped) from the background, for the silhouette fringe
        var dist = new byte[N];
        for (int i = 0; i < N; i++) dist[i] = bg[i] ? (byte)0 : (byte)255;
        for (int pass = 0; pass < 4; pass++)
            for (int y = 1; y < H - 1; y++)
                for (int x = 1; x < W - 1; x++)
                {
                    int i = y * W + x;
                    if (dist[i] <= pass) continue;
                    if (dist[i - 1] == pass || dist[i + 1] == pass || dist[i - W] == pass || dist[i + W] == pass ||
                        dist[i - W - 1] == pass || dist[i - W + 1] == pass || dist[i + W - 1] == pass || dist[i + W + 1] == pass)
                        dist[i] = (byte)(pass + 1);
                }

        // 2. classify into the palette
        var cls = new sbyte[N];
        for (int i = 0; i < N; i++) cls[i] = bg[i] ? (sbyte)-1 : (sbyte)Classify(src.Px[i]);

        // 3. despeckle: two passes of a 3x3 majority vote for pixels that disagree with almost all neighbours
        for (int pass = 0; pass < 2; pass++)
        {
            var copy = (sbyte[])cls.Clone();
            var votes = new int[5];
            for (int y = 1; y < H - 1; y++)
                for (int x = 1; x < W - 1; x++)
                {
                    int i = y * W + x;
                    if (copy[i] < 0) continue;
                    Array.Clear(votes, 0, 5);
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                            if (dx != 0 || dy != 0) votes[copy[i + dy * W + dx] + 1]++;
                    if (votes[copy[i] + 1] >= 2) continue;
                    int best = copy[i], bv = 0;
                    for (int c = 1; c < 5; c++) if (votes[c] > bv) { bv = votes[c]; best = c - 1; }
                    if (best >= 0) cls[i] = (sbyte)best;
                }
        }

        // 4. compose: interior pixels are pure palette colours; the 2-px fringe next to the background
        //    is ink with alpha taken from darkness, which anti-aliases the outline and whiskers.
        var outImg = new Img(W, H);
        int inkArgb = Ink.ToArgb() & 0xFFFFFF;
        int minX = W, minY = H, maxX = 0, maxY = 0;
        for (int i = 0; i < N; i++)
        {
            if (cls[i] < 0) { outImg.Px[i] = 0; continue; }
            int argb;
            if (dist[i] <= 2 && cls[i] != 0 || (dist[i] <= 1))
            {
                int lum = Lum(src.Px[i]);
                int alpha = Math.Max(0, Math.Min(255, (int)((255 - lum) * 255.0 / (255 - 30))));
                if (dist[i] <= 1 || alpha < 250) { argb = (alpha << 24) | inkArgb; }
                else argb = Palette[cls[i]].ToArgb();
                if (alpha < 8) { outImg.Px[i] = 0; continue; }
            }
            else argb = Palette[cls[i]].ToArgb();
            outImg.Px[i] = argb;
            int x = i % W, y = i / W;
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
        }

        // 5. crop to a centred square with a small margin, export master + icons + preview
        int side = Math.Max(maxX - minX, maxY - minY) + 1;
        int margin = side / 40;
        side += margin * 2;
        int cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        var crop = new Rectangle(cx - side / 2, cy - side / 2, side, side);
        using (var full = outImg.ToBitmap())
        using (var sq = new Bitmap(side, side, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(sq))
            {
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(full, new Rectangle(0, 0, side, side), crop, GraphicsUnit.Pixel);
            }
            using (var master = Resize(sq, 1024, 1024))
            {
                Requantize(master); // resampling smears interior edges: snap opaque pixels back onto the palette
                master.Save(Path.Combine(outDir, "xilonen.png"), ImageFormat.Png);
                SaveIco(master, Path.Combine(outDir, "xilonen.ico"));
                Preview(master, Path.Combine(outDir, "preview.png"));
                Console.WriteLine("colours (opaque): " + CountOpaqueColours(master));
            }
        }
    }

    static void Requantize(Bitmap b)
    {
        var img = Img.Load32(b);
        int inkArgb = Ink.ToArgb() & 0xFFFFFF;
        for (int i = 0; i < img.Px.Length; i++)
        {
            int p = img.Px[i];
            int a = (p >> 24) & 255;
            if (a == 0) continue;
            if (a < 250) { img.Px[i] = (a << 24) | inkArgb; continue; } // fringe stays ink
            img.Px[i] = Palette[Nearest(p)].ToArgb();
        }
        img.Store(b);
    }

    static int Nearest(int argb)
    {
        Lab(argb, out double L, out double a, out double bb);
        int best = 0; double bd = double.MaxValue;
        for (int i = 0; i < Palette.Length; i++)
        {
            Lab(Palette[i].ToArgb(), out double pl, out double pa, out double pb);
            double d = (L - pl) * (L - pl) + (a - pa) * (a - pa) + (bb - pb) * (bb - pb);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    static string CountOpaqueColours(Bitmap b)
    {
        var img = Img.Load32(b);
        var set = new HashSet<int>();
        foreach (int p in img.Px) if (((p >> 24) & 255) == 255) set.Add(p);
        return set.Count + " [" + string.Join(", ", set.Select(c => "#" + (c & 0xFFFFFF).ToString("X6"))) + "]";
    }

    static void Preview(Bitmap master, string path)
    {
        int s = 512;
        using (var pv = new Bitmap(s * 2 + 30, s + 20 + 140))
        using (var g = Graphics.FromImage(pv))
        {
            g.Clear(Color.FromArgb(19, 20, 23));
            for (int y = 0; y < s; y += 16)
                for (int x = 0; x < s; x += 16)
                    using (var br = new SolidBrush(((x + y) / 16 % 2 == 0) ? Color.FromArgb(200, 200, 200) : Color.White))
                        g.FillRectangle(br, 10 + x, 10 + y, 16, 16);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(master, new Rectangle(10, 10, s, s));
            g.DrawImage(master, new Rectangle(s + 20, 10, s, s));
            int xx = 10;
            foreach (int sz in new[] { 16, 24, 32, 48, 64, 128 })
            {
                using (var ic = Resize(master, sz, sz)) g.DrawImageUnscaled(ic, xx, s + 20);
                xx += sz + 12;
            }
            pv.Save(path, ImageFormat.Png);
        }
    }

    static void SaveIco(Bitmap master, string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var pngs = new List<byte[]>();
        foreach (int sz in sizes)
            using (var b = Resize(master, sz, sz))
            using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); pngs.Add(ms.ToArray()); }
        using (var fs = new FileStream(path, FileMode.Create))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(pngs[i].Length); w.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) w.Write(p);
        }
    }

}
