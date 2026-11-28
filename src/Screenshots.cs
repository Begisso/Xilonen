using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Aurelia;

namespace Xilonen
{
    /// xilonen.exe --screenshot <dir>: renders the windows off-screen with demo content into PNGs (throwaway profile, muted).
    static class Screenshots
    {
        public static int Run(string outDir)
        {
            Directory.CreateDirectory(outDir);
            string data = Path.Combine(Path.GetTempPath(), "xilonen-shot-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var cfg = Settings.LoadFrom(data);
            cfg.Resume = false; cfg.MediaKeys = false; cfg.TrayIcon = false; cfg.EqVisible = true; cfg.Muted = true; cfg.Volume = 0.7;
            cfg.SideWidth = 430;
            cfg.Eq.Bands.Add(new Band { Type = FilterType.LowCut, Freq = 28, Slope = 24, Q = 0.7071 });
            cfg.Eq.Bands.Add(new Band { Type = FilterType.Bell, Freq = 140, Gain = 4, Q = 1.2 });
            cfg.Eq.Bands.Add(new Band { Type = FilterType.Notch, Freq = 3150, Q = 6 });
            cfg.Eq.Bands.Add(new Band { Type = FilterType.HighShelf, Freq = 9000, Gain = 3.5, Q = 0.7071, MidSide = true, MS = 1 });
            Online.Cfg = cfg;

            // demo media: two short tones so the player really runs (muted)
            Directory.CreateDirectory(cfg.PlaylistDir);
            string media = Path.Combine(data, "media");
            Directory.CreateDirectory(media);
            string w1 = Path.Combine(media, "01 Natlan Sunrise.wav"), w2 = Path.Combine(media, "02 Obsidian Path.wav");
            Tone(w1, 90, 220); Tone(w2, 60, 330);
            var pl = new Playlist { Name = "Mixed", Id = "pl-demo1" };
            pl.Items.Add(new Track { Location = w1, Source = SourceKind.Local, Title = "Natlan Sunrise", Artist = "Demo Artist", Album = "Demo Album", Duration = 90, MetaLoaded = true });
            pl.Items.Add(new Track { Location = w2, Source = SourceKind.Local, Title = "Obsidian Path", Artist = "Demo Artist", Album = "Demo Album", Duration = 60, MetaLoaded = true });
            pl.Items.Add(new Track { Location = "https://www.youtube.com/watch?v=xxxxxxxxxxx", Source = SourceKind.YouTube, Title = "Live Set", Artist = "Example Channel", Duration = 2712, IsVideo = true, MetaLoaded = true });
            pl.Items.Add(new Track { Location = "https://soundcloud.com/example/track", Source = SourceKind.SoundCloud, Title = "Night Drive", Artist = "Example Artist", Duration = 245, MetaLoaded = true });
            pl.Items.Add(new Track { Location = "https://example.bandcamp.com/track/x", Source = SourceKind.Bandcamp, Title = "Open Road", Artist = "Example Band", Duration = 434, MetaLoaded = true });
            pl.Items.Add(new Track { Location = "https://api.audius.co/v1/tracks/XXXXX/stream?app_name=Xilonen", Source = SourceKind.Audius, Title = "Remix", Artist = "Example Producer", Duration = 204, MetaLoaded = true });
            pl.Items.Add(new Track { Location = "https://archive.org/download/example-item/track01.mp3", Source = SourceKind.Archive, Title = "Track 01", Artist = "Example Archive", Album = "Example Item", Duration = 498, MetaLoaded = true });
            pl.Items.Add(new Track { Location = @"D:\Music\Missing\Track.flac", Source = SourceKind.Local, Title = "Missing file", Artist = "Example", Album = "Example", Duration = 215, MetaLoaded = true, Error = "File not found" });
            PlaylistIO.SaveXpl(pl, Path.Combine(cfg.PlaylistDir, pl.Id + ".xpl"));
            var pl2 = new Playlist { Name = "Practice loops", Id = "pl-demo2" };
            PlaylistIO.SaveXpl(pl2, Path.Combine(cfg.PlaylistDir, pl2.Id + ".xpl"));
            cfg.PlaylistOrder = "pl-demo1|pl-demo2";
            File.WriteAllText(Path.Combine(data, "sections.tsv"), w1 + "\tIntro@0:00.00-0:12.50; Chorus@0:41.20-1:02.80\n", new UTF8Encoding(false));

            var tools = new Tools(cfg.ToolsDir);
            var player = new Player(cfg, tools);
            var form = new MainForm(player);
            form.ShowInTaskbar = false;
            form.StartPosition = FormStartPosition.Manual;
            form.Bounds = new Rectangle(-9000, 40, Theme.S(1240), Theme.S(800));
            form.Start(new string[0]);
            form.Show();
            form.Location = new Point(-9000, 40);

            var results = new System.Collections.Generic.List<SearchResult>();
            foreach (var t in pl.Items)
                if (!t.IsLocal) results.Add(new SearchResult { Track = t.Clone(), Info = t.Artist + "  ·  " + Sources.Name(t.Source) });
            results.Add(new SearchResult { Track = new Track { Location = "https://archive.org/details/example-item", Source = SourceKind.Archive, Title = "Example Item", Artist = "Example Archive" }, IsCollection = true, Info = "Item  ·  Example Archive  ·  2005" });
            form.Search.Results.SetItems(results);
            form.Search.Query.Text = "cats";

            int step = 0;
            var timer = new Timer { Interval = 1500 };
            timer.Tick += delegate
            {
                step++;
                try
                {
                    switch (step)
                    {
                        case 1:
                            player.Play(player.Library.Lists[0], 0);
                            break;
                        case 2:
                            player.Seek(30);
                            player.SetA(41.2); player.SetB(62.8);
                            break;
                        case 3:
                            form.Bar.TickPosition();
                            Capture(form, Path.Combine(outDir, "xilonen-full.png"));
                            form.SelectSideTabForShot(1);
                            break;
                        case 4:
                            Capture(form, Path.Combine(outDir, "xilonen-sections.png"));
                            form.SelectSideTabForShot(0);
                            player.Library.Lists[0].Items[3].DlProgress = 0.42; // a running download
                            form.ShowVideoForShot();
                            break;
                        case 5:
                            Capture(form, Path.Combine(outDir, "xilonen-video.png"));
                            SendKeys(form, Keys.Control | Keys.K);
                            break;
                        case 6:
                            Capture(form, Path.Combine(outDir, "xilonen-compact.png"));
                            SendKeys(form, Keys.Control | Keys.K);
                            SendKeys(form, Keys.Control | Keys.M);
                            form.Mini.Location = new Point(-9000, 900);
                            break;
                        case 7:
                            Capture(form.Mini, Path.Combine(outDir, "xilonen-mini.png"));
                            File.WriteAllText(Path.Combine(outDir, "xilonen-shot.txt"),
                                "state " + player.State + "  pos " + player.Position.ToString("0.00") + "  rate " + player.Engine.SampleRate + "  device " + player.Engine.DeviceName +
                                "  info " + player.Engine.HeardInfo + "  loop " + player.LoopA + "-" + player.LoopB + " " + player.LoopOn);
                            timer.Stop();
                            form.ExitApp();
                            try { Directory.Delete(data, true); } catch { }
                            break;
                    }
                }
                catch (Exception ex)
                {
                    File.WriteAllText(Path.Combine(outDir, "xilonen-shot-error.txt"), ex.ToString());
                    timer.Stop();
                    form.ExitApp();
                }
            };
            timer.Start();
            Application.Run(new ApplicationContext());
            return 0;
        }

        static void SendKeys(Form f, Keys k)
        {
            var m = Message.Create(f.Handle, 0x100, (IntPtr)(int)(k & Keys.KeyCode), IntPtr.Zero);
            typeof(Form).GetMethod("ProcessCmdKey", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .Invoke(f, new object[] { m, k });
        }

        static void Capture(Control f, string path)
        {
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        static void Tone(string path, double seconds, double hz)
        {
            int rate = 44100, n = (int)(rate * seconds);
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 4); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write(n * 4);
                for (int i = 0; i < n; i++)
                {
                    short v = (short)(3000 * Math.Sin(2 * Math.PI * hz * i / rate) * (0.6 + 0.4 * Math.Sin(2 * Math.PI * 0.5 * i / rate)));
                    w.Write(v); w.Write(v);
                }
            }
        }
    }
}
