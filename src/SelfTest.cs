using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml;
using Aurelia;

namespace Xilonen
{
    /// xilonen.exe --selftest [--online]  ->  Xilonen-selftest.log next to the exe; exit code 0 = all passed.
    static class SelfTest
    {
        static readonly StringBuilder log = new StringBuilder();
        static int fails, passes;
        static string dir;

        static void Check(bool ok, string what, string detail = "")
        {
            if (ok) passes++; else fails++;
            log.AppendLine((ok ? "PASS  " : "FAIL  ") + what + (detail.Length > 0 ? "   [" + detail + "]" : ""));
        }

        static void Info(string s) { log.AppendLine("INFO  " + s); }

        static void Run(string name, Action a)
        {
            var sw = Stopwatch.StartNew();
            try { a(); }
            catch (Exception ex) { Check(false, name + " threw", ex.GetType().Name + ": " + ex.Message); }
            Info(name + " took " + sw.ElapsedMilliseconds + " ms");
        }

        public static int Run(bool online)
        {
            dir = Path.Combine(Path.GetTempPath(), "xilonen-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            log.AppendLine("Xilonen self-test  " + DateTime.Now.ToString("s") + "  " + Environment.OSVersion + "  " + (IntPtr.Size * 8) + "-bit  CLR " + Environment.Version);
            Run("json", TestJson);
            Run("sections/time", TestSections);
            Run("xlsx", TestXlsx);
            Run("xpl/m3u", TestXplM3u);
            Run("quote", TestQuote);
            Run("paths & download args", TestPaths);
            Run("ogg tags", TestOgg);
            Run("everything ipc parse", TestEverything);
            Run("dsp", TestDsp);
            Run("resampler", TestResampler);
            Run("media foundation", TestMf);
            Run("engine", TestEngine);
            if (online) Run("online", TestOnline);
            log.AppendLine();
            log.AppendLine(passes + " passed, " + fails + " failed");
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            try { File.WriteAllText(Path.Combine(exeDir, "Xilonen-selftest.log"), log.ToString(), Encoding.UTF8); } catch { }
            try { Directory.Delete(dir, true); } catch { }
            return fails == 0 ? 0 : 1;
        }

        // ---------------------------------------------------------------- pure logic

        static void TestJson()
        {
            var j = Json.Parse("{\"a\":1.5,\"b\":\"x\\\"y\\u00e9\\n\",\"c\":[1,{\"d\":true}],\"e\":null,\"f\":-2e3, \"g\" : [ ] }");
            Check(Json.N(j, "a") == 1.5, "json number");
            Check(Json.S(j, "b") == "x\"yé\n", "json escapes");
            var c = Json.A(j, "c");
            Check(c != null && c.Count == 2 && Json.B(c[1], "d"), "json nested");
            Check(Json.S(j, "e") == null && Json.N(j, "f") == -2000, "json null / exponent");
            Check(Json.A(j, "g") != null && Json.A(j, "g").Count == 0, "json empty array");
        }

        static void TestSections()
        {
            var l = new List<Section> { new Section { Name = "Intro", A = 0, B = 15.5 }, new Section { Name = "Drop; @ hard", A = 62.5, B = 90.25 } };
            var back = Section.Split(Section.Join(l));
            Check(back.Count == 2 && back[0].Name == "Intro" && Math.Abs(back[1].A - 62.5) < 0.01 && Math.Abs(back[1].B - 90.25) < 0.01, "sections round trip", Section.Join(l));
            Check(Fmt.ParseTime("1:02.50") == 62.5 && Fmt.ParseTime("75") == 75 && Fmt.ParseTime("1:00:01") == 3601 && Fmt.ParseTime("0:03,5") == 3.5, "time parse");
            Check(Fmt.Time(3723) == "1:02:03" && Fmt.Time(62.5, true) == "1:02.50", "time format", Fmt.Time(3723) + " " + Fmt.Time(62.5, true));
            Check(Sources.Detect("https://youtu.be/abc") == SourceKind.YouTube && Sources.Detect("https://music.youtube.com/watch?v=x") == SourceKind.YouTubeMusic &&
                  Sources.Detect("https://artist.bandcamp.com/track/x") == SourceKind.Bandcamp && Sources.Detect("https://example.com/a.mp3") == SourceKind.Stream &&
                  Sources.Detect("https://soundcloud.com/a/b") == SourceKind.SoundCloud && Sources.Detect("https://vimeo.com/1") == SourceKind.Web, "source detection");
        }

        static Playlist SamplePlaylist()
        {
            var pl = new Playlist { Name = "Mix ✓ «test»" };
            pl.Items.Add(new Track { Location = @"C:\Music\Björk\a song.flac", Source = SourceKind.Local, Title = "Ä song", Artist = "Björk", Album = "Début", Duration = 245.5, Origin = "https://www.youtube.com/watch?v=abcdefghijk" });
            pl.Items.Add(new Track { Location = "https://www.youtube.com/watch?v=dQw4w9WgXcQ", Source = SourceKind.YouTube, Title = "Vid & <tags> \"q\"", Artist = "Chan", Duration = 3723, IsVideo = true });
            pl.Items.Add(new Track { Location = "https://api.audius.co/v1/tracks/XXXXX/stream?app_name=Xilonen", Source = SourceKind.Audius, Title = "  spaced  ", Duration = 0 });
            return pl;
        }

        static void TestXlsx()
        {
            var pl = SamplePlaylist();
            var store = new SectionStore(Path.Combine(dir, "s1.tsv"));
            store.Merge(pl.Items[0].Location, new List<Section> { new Section { Name = "Intro", A = 1.25, B = 9.5 } });
            string path = Path.Combine(dir, "test.xlsx");
            PlaylistIO.SaveXlsx(path, new[] { pl, SamplePlaylist() }, store);
            // every part must be well-formed XML
            using (var z = ZipFile.OpenRead(path))
            {
                int parts = 0;
                foreach (var e in z.Entries)
                {
                    using (var s = e.Open()) { var d = new XmlDocument(); d.Load(s); parts++; }
                }
                Check(parts >= 8, "xlsx parts are well-formed XML", parts + " parts");
            }
            var store2 = new SectionStore(Path.Combine(dir, "s2.tsv"));
            var back = PlaylistIO.LoadXlsx(path, store2);
            Check(back.Count == 2, "xlsx sheets", back.Count.ToString());
            var b = back[0];
            Check(b.Name == pl.Name, "xlsx sheet name", b.Name);
            Check(b.Items.Count == 3, "xlsx rows", b.Items.Count.ToString());
            bool same = true;
            for (int i = 0; i < 3 && i < b.Items.Count; i++)
            {
                var x = pl.Items[i]; var y = b.Items[i];
                if (x.Location != y.Location || x.Source != y.Source || x.Artist != y.Artist || Math.Abs(x.Duration - y.Duration) > 0.6 || x.IsVideo != y.IsVideo) same = false;
            }
            Check(same, "xlsx values round trip");
            Check(b.Items[0].Origin == pl.Items[0].Origin && b.Items[1].Origin == "", "xlsx origin column", b.Items[0].Origin);
            Check(b.Items[1].Title == "Vid & <tags> \"q\"" && b.Items[0].Title == "Ä song", "xlsx escaping / unicode", b.Items[1].Title);
            var secs = store2.Get(pl.Items[0].Location);
            Check(secs != null && secs.Count == 1 && secs[0].Name == "Intro" && Math.Abs(secs[0].B - 9.5) < 0.01, "xlsx sections column");

            // a sheet as Excel itself writes it: shared strings, header in row 2, durations as text
            string ext = Path.Combine(dir, "excel-like.xlsx");
            WriteExcelLike(ext);
            var e2 = PlaylistIO.LoadXlsx(ext, store2);
            Check(e2.Count == 1 && e2[0].Items.Count == 2 && e2[0].Items[0].Title == "Song One" && Math.Abs(e2[0].Items[1].Duration - 222) < 0.01 &&
                  e2[0].Items[1].Source == SourceKind.SoundCloud, "xlsx import of shared-string sheet",
                  e2.Count > 0 ? e2[0].Items.Count + " items" : "none");
        }

        static void WriteExcelLike(string path)
        {
            using (var fs = new FileStream(path, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                Action<string, string> put = (n, c) => { var e = zip.CreateEntry(n); using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false))) w.Write(c); };
                put("[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                put("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Лист1\" sheetId=\"1\" r:id=\"rId7\"/></sheets></workbook>");
                put("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId7\" Type=\"x\" Target=\"/xl/worksheets/mysheet.xml\"/></Relationships>");
                put("xl/sharedStrings.xml", "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>My list</t></si><si><t>Name</t></si><si><t>URL</t></si>" +
                    "<si><r><t>Song </t></r><r><t>One</t></r></si><si><t>https://www.youtube.com/watch?v=abc</t></si><si><t>Song Two</t></si><si><t>https://soundcloud.com/a/b</t></si><si><t>3:42</t></si><si><t>Length</t></si></sst>");
                put("xl/worksheets/mysheet.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>" +
                    "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c></row>" +
                    "<row r=\"2\"><c r=\"A2\" t=\"s\"><v>1</v></c><c r=\"C2\" t=\"s\"><v>2</v></c><c r=\"D2\" t=\"s\"><v>8</v></c></row>" +
                    "<row r=\"3\"><c r=\"A3\" t=\"s\"><v>3</v></c><c r=\"C3\" t=\"s\"><v>4</v></c></row>" +
                    "<row r=\"5\"><c r=\"A5\" t=\"s\"><v>5</v></c><c r=\"C5\" t=\"s\"><v>6</v></c><c r=\"D5\" t=\"s\"><v>7</v></c></row>" +
                    "</sheetData></worksheet>");
            }
        }

        static void TestXplM3u()
        {
            var pl = SamplePlaylist();
            pl.Items[0].Title = "tab\there\nnewline \\ slash";
            string p = Path.Combine(dir, "a.xpl");
            PlaylistIO.SaveXpl(pl, p);
            var b = PlaylistIO.LoadXpl(p);
            Check(b.Items.Count == 3 && b.Items[0].Title == pl.Items[0].Title && b.Name == pl.Name && b.Items[1].IsVideo && b.Items[0].Origin == pl.Items[0].Origin, "xpl round trip");
            string m = Path.Combine(dir, "a.m3u8");
            PlaylistIO.SaveM3u(pl, m);
            var c = PlaylistIO.LoadM3u(m);
            Check(c.Items.Count == 3 && c.Items[1].Location == pl.Items[1].Location && c.Items[1].Artist == "Chan" && Math.Abs(c.Items[1].Duration - 3723) < 1, "m3u round trip");
        }

        [DllImport("shell32.dll", SetLastError = true)] static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string cmd, out int n);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

        static void TestQuote()
        {
            var args = new[] { "plain", "with space", "quote\"inside", @"C:\path with\trailing\", "", "-headers", "Referer: x\r\nCookie: a=b; c=\"d\"\r\n", @"\\server\share\" };
            string cmd = "x.exe " + Proc.Join(args);
            int n;
            IntPtr argv = CommandLineToArgvW(cmd, out n);
            var got = new List<string>();
            for (int i = 1; i < n; i++) got.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)));
            LocalFree(argv);
            bool ok = got.Count == args.Length;
            for (int i = 0; ok && i < args.Length; i++) ok = got[i] == args[i];
            Check(ok, "command-line quoting round trip", cmd);
        }

        // ---------------------------------------------------------------- "Illegal characters in path" can't happen

        static void TestPaths()
        {
            Check(Fs.Ext(@"C:\a\b|c.mp3") == ".mp3" && Fs.Stem("x/y\"z<1>.flac") == "y\"z<1>" && Fs.Name(@"a\b|c") == "b|c" &&
                  Fs.Ext("noext") == "" && Fs.Ext(@"C:\dir.v1\file") == "" && Fs.Ext(null) == "" && Fs.Stem(".hidden") == ".hidden", "path helpers (|, \", <, >)");

            var t = Track.FromPath(@"C:\Music\Doom(2016)-Chain gun|remix <live>.mp3");
            Check(t.DisplayTitle == "Doom(2016)-Chain gun|remix <live>" && !t.IsVideo, "track with characters Windows APIs reject", t.DisplayTitle);
            Tags.Read(t); // must not throw (runs on the tag thread)
            Check(t.MetaLoaded, "tags on an impossible path don't throw");

            // an Excel row whose path contains such characters still imports
            string x = Path.Combine(dir, "weird.xlsx");
            var sh = new Xlsx.Sheet { Name = "W" };
            sh.Rows.Add(new object[] { "Title", "Location" });
            sh.Rows.Add(new object[] { "Odd", @"C:\Music\a|b"".mp3" });
            sh.Rows.Add(new object[] { "Fine", "https://www.youtube.com/watch?v=abcdefghijk" });
            Xlsx.Write(x, new[] { sh });
            var lists = PlaylistIO.LoadXlsx(x, new SectionStore(Path.Combine(dir, "s3.tsv")));
            Check(lists.Count == 1 && lists[0].Items.Count == 2, "import keeps rows with odd characters", lists.Count > 0 ? lists[0].Items.Count + " rows" : "none");

            // the yt-dlp command line: its template contains '|' and must reach yt-dlp untouched
            string folder = @"C:\Users\Some One\Music\Xilonen ✓";
            string url = "https://www.youtube.com/watch?v=abcdefghijk";
            var a = Downloads.YtDlpArgs(folder, url, false, true, 1080, false);
            int o = a.IndexOf("-o");
            string tpl = o >= 0 && o + 1 < a.Count ? a[o + 1] : "";
            Check(tpl == folder + @"\%(artist,creator,uploader,channel|Unknown)s - %(track,title)s [%(id)s].%(ext)s" && a[a.Count - 1] == url &&
                  a.Contains("--embed-thumbnail"), "download template (nice name)", tpl);
            var b = Downloads.YtDlpArgs(folder + "\\", url, true, true, 720, true);
            o = b.IndexOf("-o");
            Check(b[o + 1] == folder + @"\%(id)s.%(ext)s" && !b.Contains("--embed-thumbnail") && b.Contains("--merge-output-format"), "download template (plain retry)", b[o + 1]);
            string cmd = Proc.Join(a);
            Check(cmd.Contains("|Unknown"), "template survives quoting");
        }

        // ---------------------------------------------------------------- ogg / opus tags

        static byte[] OggPage(int type, long granule, int serial, int seq, byte[] packet)
        {
            var lace = new List<byte>();
            int len = packet.Length;
            while (len >= 255) { lace.Add(255); len -= 255; }
            lace.Add((byte)len);
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("OggS")); w.Write((byte)0); w.Write((byte)type); w.Write(granule); w.Write(serial); w.Write(seq); w.Write(0);
            w.Write((byte)lace.Count); w.Write(lace.ToArray()); w.Write(packet);
            return ms.ToArray();
        }

        static void TestOgg()
        {
            var head = new MemoryStream();
            var hw = new BinaryWriter(head);
            hw.Write(Encoding.ASCII.GetBytes("OpusHead")); hw.Write((byte)1); hw.Write((byte)2); hw.Write((ushort)312); hw.Write(48000); hw.Write((short)0); hw.Write((byte)0);
            var tags = new MemoryStream();
            var tw = new BinaryWriter(tags);
            tw.Write(Encoding.ASCII.GetBytes("OpusTags"));
            var vendor = Encoding.UTF8.GetBytes("xilonen-test");
            tw.Write(vendor.Length); tw.Write(vendor);
            var c = new[] { "TITLE=Test Ünïcode", "artist=Xilonen", "ALBUM=Cats", "METADATA_BLOCK_PICTURE=" + new string('A', 600) };
            tw.Write(c.Length);
            foreach (var s in c) { var b = Encoding.UTF8.GetBytes(s); tw.Write(b.Length); tw.Write(b); }
            string path = Path.Combine(dir, "t.opus");
            using (var fs = new FileStream(path, FileMode.Create))
            {
                var p1 = OggPage(2, 0, 4321, 0, head.ToArray());
                var p2 = OggPage(0, 0, 4321, 1, tags.ToArray());
                var p3 = OggPage(4, 312 + 48000L * 5, 4321, 2, new byte[] { 0xF8 });
                fs.Write(p1, 0, p1.Length); fs.Write(p2, 0, p2.Length); fs.Write(p3, 0, p3.Length);
            }
            var t = Track.FromPath(path);
            Tags.Read(t);
            Check(t.Title == "Test Ünïcode" && t.Artist == "Xilonen" && t.Album == "Cats", "opus tags", t.Title + " / " + t.Artist + " / " + t.Album);
            Check(Math.Abs(t.Duration - 5.0) < 0.01, "opus duration", t.Duration.ToString("0.000"));
        }

        // ---------------------------------------------------------------- web parsers

        static void TestEverything()
        {
            // EVERYTHING_IPC_LISTW with one folder and two files
            var strings = new[] { "Music", @"D:\", "a.flac", @"D:\Music", "b.mp3", @"D:\Music\Sub" };
            int header = 28, items = 3 * 12;
            var offsets = new List<int>();
            int pos = header + items;
            var data = new MemoryStream();
            foreach (var s in strings) { offsets.Add(pos); var b = Encoding.Unicode.GetBytes(s + "\0"); data.Write(b, 0, b.Length); pos += b.Length; }
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(1); w.Write(2); w.Write(3); w.Write(1); w.Write(2); w.Write(3); w.Write(0);
            w.Write(1); w.Write(offsets[0]); w.Write(offsets[1]);
            w.Write(0); w.Write(offsets[2]); w.Write(offsets[3]);
            w.Write(0); w.Write(offsets[4]); w.Write(offsets[5]);
            w.Write(data.ToArray());
            var bytes = ms.ToArray();
            IntPtr p = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, p, bytes.Length);
                var r = EverythingClient.ParseList(p, bytes.Length);
                Check(r.Count == 2 && r[0].Track.Location == @"D:\Music\a.flac" && r[1].Track.Location == @"D:\Music\Sub\b.mp3", "everything reply parse",
                      string.Join(", ", r.ConvertAll(x => x.Track.Location)));
            }
            finally { Marshal.FreeHGlobal(p); }
            Info("Everything running: " + EverythingClient.IsRunning + ", installed at: " + (EverythingClient.FindInstall() ?? "not found"));

            // Menu > Tools > Install Everything: the newest stable portable x64 zip from voidtools' downloads page
            string page = "<a href=\"/Everything-1.4.1.1026.x64.zip\">old</a> <a href=\"/Everything-1.4.1.1032.x64.en-US.zip\">lang</a>"
                        + "<a href=\"/Everything-1.4.1.1032.x64.zip\">new</a> <a href=\"/Everything-1.4.1.1032.x64.Lite.zip\">lite</a>"
                        + "<a href=\"/Everything-1.4.1.1032.x64-Setup.exe\">setup</a> <a href=\"/Everything-1.5.0.1400a.x64.zip\">alpha</a>"
                        + "<a href=\"/Everything-1.4.1.1032.x86.zip\">x86</a>";
            string zip = Tools.ParseEverythingZip(page);
            Check(zip == "https://www.voidtools.com/Everything-1.4.1.1032.x64.zip", "everything download link: newest stable portable x64", zip ?? "null");
            Check(Tools.ParseEverythingZip("<html>no links</html>") == null && Tools.ParseEverythingZip(null) == null, "everything download link: none -> fallback");
            Check(Tools.Names(new[] { Tools.Kind.YtDlp, Tools.Kind.Ffmpeg, Tools.Kind.Everything }) == "yt-dlp, ffmpeg and Everything"
                  && Tools.Names(new[] { Tools.Kind.Deno }) == "Deno", "tool names list");
        }

        // ---------------------------------------------------------------- DSP

        static double Rms(float[] a, int from, int n) { double s = 0; for (int i = from; i < from + n; i++) s += a[i] * a[i]; return Math.Sqrt(s / n); }

        static void TestDsp()
        {
            int fs = 48000, n = fs / 2;
            var dsp = new Processor();
            dsp.Configure(fs);
            var st = new EqState();
            st.Bands.Add(new Band { Type = FilterType.Bell, Freq = 1000, Gain = 6, Q = 1 });
            dsp.Apply(new DspSnapshot(st, true));
            var L = new float[n]; var R = new float[n];
            for (int i = 0; i < n; i++) L[i] = R[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / fs));
            dsp.Process(L, R, n);
            double ratio = Rms(L, n / 2, n / 2) / (0.1 / Math.Sqrt(2));
            Check(Math.Abs(ratio - 2.0) < 0.1, "Aurelia DSP +6 dB bell", ratio.ToString("0.000"));
            dsp.Apply(new DspSnapshot(st, false));
            for (int i = 0; i < n; i++) L[i] = R[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / fs));
            dsp.Process(L, R, n);
            for (int i = 0; i < n; i++) L[i] = R[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 1000 * i / fs));
            dsp.Process(L, R, n);
            ratio = Rms(L, n / 2, n / 2) / (0.1 / Math.Sqrt(2));
            Check(Math.Abs(ratio - 1.0) < 0.01, "Aurelia DSP bypass is transparent", ratio.ToString("0.0000"));
        }

        static int Crossings(float[] inter, int ch, int from, int frames)
        {
            int c = 0;
            for (int i = from + 1; i < from + frames; i++) if ((inter[(i - 1) * 2 + ch] < 0) != (inter[i * 2 + ch] < 0)) c++;
            return c;
        }

        static void TestResampler()
        {
            int inRate = 44100, outRate = 48000, n = inRate;
            var src = new float[n * 2];
            for (int i = 0; i < n; i++) { src[2 * i] = (float)Math.Sin(2 * Math.PI * 1000 * i / inRate); src[2 * i + 1] = src[2 * i]; }
            var rs = new Resampler(inRate, outRate);
            var dst = new float[(outRate + 100) * 2];
            int made = 0;
            for (int off = 0; off < n; off += 4410)
            {
                rs.Push(src, off, Math.Min(4410, n - off));
                made += rs.Pull(dst, made, outRate + 100 - made);
            }
            Check(Math.Abs(made - outRate) < 20, "resampler length", made.ToString());
            double hz = Crossings(dst, 0, 0, Math.Min(made, outRate)) / 2.0 * outRate / Math.Min(made, outRate);
            Check(Math.Abs(hz - 1000) < 3, "resampler pitch", hz.ToString("0.0") + " Hz");
        }

        // ---------------------------------------------------------------- Media Foundation + engine

        static void WriteWav(string path, int rate, double seconds, double fL, double fR, double amp)
        {
            int n = (int)(rate * seconds);
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 4); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data")); w.Write(n * 4);
                for (int i = 0; i < n; i++)
                {
                    w.Write((short)(amp * 32767 * Math.Sin(2 * Math.PI * fL * i / rate)));
                    w.Write((short)(amp * 32767 * Math.Sin(2 * Math.PI * fR * i / rate)));
                }
            }
        }

        static void TestMf()
        {
            string wav = Path.Combine(dir, "tone.wav");
            WriteWav(wav, 44100, 3.0, 440, 880, 0.5);
            using (var dec = new MfDecoder(wav, 48000, 0))
            {
                Check(Math.Abs(dec.Duration - 3.0) < 0.01, "MF duration", dec.Duration.ToString("0.000"));
                Info("MF info: " + dec.Info);
                var buf = new float[48000 * 2 * 4];
                int total = 0, n;
                var chunk = new float[4096 * 2];
                while ((n = dec.Read(chunk, 4096)) > 0) { Array.Copy(chunk, 0, buf, total * 2, n * 2); total += n; }
                Check(Math.Abs(total - 144000) < 200, "MF decode length @48k", total.ToString());
                double hzL = Crossings(buf, 0, 48000, 48000) / 2.0, hzR = Crossings(buf, 1, 48000, 48000) / 2.0;
                Check(Math.Abs(hzL - 440) < 2 && Math.Abs(hzR - 880) < 2, "MF stereo channels / pitch", hzL + " / " + hzR + " Hz");
                double peak = 0;
                for (int i = 0; i < 48000; i++) peak = Math.Max(peak, Math.Abs(buf[(48000 + i) * 2]));
                Check(Math.Abs(peak - 0.5) < 0.02, "MF level", peak.ToString("0.000"));

                // sample-accurate seek: after Seek(1.5) the first samples continue the sine at t = 1.5 s
                dec.Seek(1.5);
                n = dec.Read(chunk, 2400);
                double maxErr = 0;
                for (int i = 8; i < 400; i++)
                {
                    double t = 1.5 + i / 48000.0;
                    maxErr = Math.Max(maxErr, Math.Abs(chunk[i * 2] - 0.5 * Math.Sin(2 * Math.PI * 440 * t)));
                }
                Check(n == 2400 && maxErr < 0.03, "MF sample-accurate seek", "max error " + maxErr.ToString("0.0000"));
                Check(Math.Abs(dec.Position - 1.55) < 0.001, "MF position after seek", dec.Position.ToString("0.0000"));
            }
        }

        static void TestEngine()
        {
            string a = Path.Combine(dir, "a.wav"), b = Path.Combine(dir, "b.wav");
            WriteWav(a, 44100, 2.0, 440, 440, 0.3);
            WriteWav(b, 48000, 1.5, 660, 660, 0.3);
            var eng = new PlaybackEngine("") { Muted = true }; // silent: real device, zero output
            eng.Start();
            int rate = eng.WaitReady(4000);
            Info("engine device: " + eng.DeviceName + " @ " + eng.SampleRate + " Hz, status " + eng.Status);
            if (eng.SampleRate == 0) { Info("no audio device - engine test skipped"); eng.Shutdown(); return; }
            try
            {
                object tA = "A", tB = "B";
                eng.Open(OpenMta(a, rate), tA, 0);
                Thread.Sleep(300);
                Info("engine after 300 ms: " + eng.DebugState());
                Check(WaitFor(() => ReferenceEquals(eng.HeardToken, tA) && eng.Position > 0.3, 3000), "engine plays", eng.DebugState());
                eng.SetNext(new PendingTrack { Decoder = OpenMta(b, rate), Token = tB });
                Check(WaitFor(() => ReferenceEquals(eng.HeardToken, tB), 4000), "gapless switch to next track");
                double justAfter = eng.Position;
                Check(justAfter < 0.6, "next track starts at 0", justAfter.ToString("0.00"));
                Check(WaitFor(() => eng.Ended, 4000), "end reached");

                // A-B loop
                object tC = "C";
                eng.Open(OpenMta(a, rate), tC, 0);
                eng.SetLoop(true, 0.5, 1.0);
                var sw = Stopwatch.StartNew();
                double min = 99, max = -1, prev = 0; int wraps = 0;
                while (sw.ElapsedMilliseconds < 3000)
                {
                    Thread.Sleep(15);
                    if (!ReferenceEquals(eng.HeardToken, tC)) continue;
                    double p = eng.Position;
                    if (sw.ElapsedMilliseconds > 1300) { min = Math.Min(min, p); max = Math.Max(max, p); if (p < prev - 0.2) wraps++; }
                    prev = p;
                }
                Check(min >= 0.45 && max <= 1.06 && wraps >= 2, "A-B loop holds", "range " + min.ToString("0.00") + "-" + max.ToString("0.00") + ", wraps " + wraps);
                Check(!eng.Ended, "loop never ends");

                // seek
                eng.SetLoop(false, -1, -1);
                eng.Seek(1.6);
                Check(WaitFor(() => eng.Position >= 1.6 && eng.Position < 1.9, 1000), "seek", eng.Position.ToString("0.00"));

                // 1. pause / resume with fade-out & full buffer (0-amp WAV so Muted = false stays silent)
                string sil = Path.Combine(dir, "silent.wav");
                WriteWav(sil, 48000, 4.0, 440, 440, 0);
                object tSil = "SIL";
                eng.Muted = false;
                eng.Volume = 0.5f;
                eng.Open(OpenMta(sil, rate), tSil, 0);
                Check(WaitFor(() => ReferenceEquals(eng.HeardToken, tSil) && eng.Position > 0.25, 3000), "silent track starts", eng.DebugState());
                bool prOk = true;
                for (int i = 0; i < 5; i++)
                {
                    eng.IsPaused = true;
                    if (!WaitFor(() => !eng.Active, 1000)) { prOk = false; Info("pause wait failed at " + i + ": " + eng.DebugState()); break; }
                    double p0 = eng.Position;
                    eng.IsPaused = false;
                    if (!WaitFor(() => eng.Active && eng.Position >= p0 + 0.15, 2000)) { prOk = false; Info("resume wait failed at " + i + " from " + p0.ToString("0.000") + ": " + eng.DebugState()); break; }
                }
                Check(prOk, "pause / resume cycles (unmuted fade)", eng.DebugState());

                // 2. pause -> seek -> resume
                eng.IsPaused = true;
                WaitFor(() => !eng.Active, 1000);
                eng.Seek(1.5);
                Thread.Sleep(80);
                eng.IsPaused = false;
                Check(WaitFor(() => eng.Active && eng.Position >= 1.65, 2000), "pause -> seek -> resume", eng.DebugState());

                // 3. pause -> open new track -> resume
                eng.IsPaused = true;
                WaitFor(() => !eng.Active, 1000);
                eng.Muted = true;
                object tNew = "NEW";
                eng.Open(OpenMta(b, rate), tNew, 0);
                Thread.Sleep(80);
                eng.IsPaused = false;
                Check(WaitFor(() => ReferenceEquals(eng.HeardToken, tNew) && eng.Position > 0.2, 2000), "pause -> open -> resume", eng.DebugState());

                // 4. short track (< 1024 frames)
                string tiny = Path.Combine(dir, "tiny.wav");
                WriteWav(tiny, 48000, 0.015, 440, 440, 0);
                object tShort = "SHORT";
                eng.Open(OpenMta(tiny, rate), tShort, 0);
                Check(WaitFor(() => eng.Ended && ReferenceEquals(eng.EndedToken, tShort), 3000), "short track (< 1024 frames) ends", eng.DebugState());

                // 5. rapid seek stability
                string three = Path.Combine(dir, "three.wav");
                WriteWav(three, 48000, 3.0, 440, 440, 0);
                object tRap = "RAPID";
                eng.Open(OpenMta(three, rate), tRap, 0);
                Check(WaitFor(() => ReferenceEquals(eng.HeardToken, tRap) && eng.Position > 0.15, 2000), "rapid seek setup", eng.DebugState());
                for (int i = 0; i < 5; i++) { eng.Seek(0.4 + i * 0.25); Thread.Sleep(15); }
                Check(WaitFor(() => !eng.Ended && eng.Position >= 1.55, 2000), "rapid seek advances past target", eng.DebugState());

                Info("underruns: " + eng.Underruns);
            }
            finally { eng.Shutdown(); }
        }

        /// Like the player: decoders are created on MTA (thread-pool) threads, never on the STA UI thread.
        static IAudioDecoder OpenMta(string path, int rate) { return System.Threading.Tasks.Task.Run(() => Decoders.Open(path, rate, null, 0, false)).Result; }

        static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(10); }
            return cond();
        }

        // ---------------------------------------------------------------- live services (no external tools)

        static void TestOnline()
        {
            var ct = CancellationToken.None;
            try
            {
                var au = Online.Search(Provider.Audius, "jazz", 5, ct, null);
                Check(au.Count > 0 && au[0].Track.Location.Contains("/stream"), "audius search", au.Count + " results, first: " + (au.Count > 0 ? au[0].Track.Line : ""));
            }
            catch (Exception ex) { Check(false, "audius search", ex.Message); }
            try
            {
                var ia = Online.Search(Provider.Archive, "jazz", 5, ct, null);
                Check(ia.Count > 0 && ia[0].IsCollection, "archive search", ia.Count + " results");
                if (ia.Count > 0)
                {
                    var tracks = Online.Expand(ia[0].Track.Location, ct);
                    Check(tracks.Count > 0 && tracks[0].Location.StartsWith("https://archive.org/download/"), "archive expand", tracks.Count + " files, first " + (tracks.Count > 0 ? tracks[0].Location : ""));
                }
            }
            catch (Exception ex) { Check(false, "archive", ex.Message); }
            try
            {
                var many = Online.Search(Provider.Audius, "jazz", 50, ct, null);
                Check(many.Count > 25, "audius returns the requested amount", many.Count + " results");
            }
            catch (Exception ex) { Check(false, "audius 50", ex.Message); }
            try
            {
                string warn = null;
                var all = Online.Search(Provider.AllOnline, "jazz", 20, ct, w => warn = w);
                var keys = new HashSet<string>();
                bool dup = false;
                foreach (var r in all) if (!keys.Add(r.Track.Location)) dup = true;
                Check(all.Count > 10 && !dup, "all online (no yt-dlp here: Audius + Archive)", all.Count + " results; " + (warn ?? "no warnings"));
            }
            catch (Exception ex) { Check(false, "all online", ex.Message); }
            try
            {
                string link = Tools.ParseEverythingZip(Net.GetString(Tools.EverythingPage, ct));
                Check(link != null, "voidtools downloads page lists a portable x64 zip", link ?? "none found (the fallback build would be used)");
            }
            catch (Exception ex) { Check(false, "voidtools downloads page", ex.Message); }
            // the real install path (look-up, download, unpack, swap) into a throwaway tools folder next to the exe, like the
            // real one: antivirus treats that drive differently from %TEMP% (ESET locks fresh exes there). The exe is not run.
            var prev = Tools.Current;
            string toolsDir = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "selftest-tools-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            try
            {
                var tl = new Tools(toolsDir);
                var sw = Stopwatch.StartNew();
                var failed = tl.InstallMany(new[] { Tools.Kind.Everything }, null, ct).Result;
                string exe = Path.Combine(toolsDir, "everything", "Everything.exe");
                Check(failed.Count == 0 && File.Exists(exe) && new FileInfo(exe).Length > 500000, "install portable Everything into a tools folder next to the exe",
                      failed.Count > 0 ? failed[Tools.Kind.Everything] : Fmt.Size(File.Exists(exe) ? new FileInfo(exe).Length : 0) + " in " + sw.ElapsedMilliseconds + " ms");
            }
            catch (Exception ex) { Check(false, "install portable Everything", ex.GetBaseException().Message); }
            finally
            {
                Tools.Current = prev;
                for (int i = 0; i < 40 && Directory.Exists(toolsDir); i++) { try { Directory.Delete(toolsDir, true); } catch { Thread.Sleep(250); } }
            }
        }
    }
}
