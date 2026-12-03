using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Aurelia;

[assembly: AssemblyTitle("Xilonen")]
[assembly: AssemblyProduct("Xilonen")]
[assembly: AssemblyDescription("Xilonen - music player with the Aurelia parametric EQ, Everything and online search")]
[assembly: AssemblyCopyright("")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace Xilonen
{
    static class Program
    {
        const string MutexName = @"Local\Xilonen.SingleInstance.7c41d2e9";
        const string WakeName = @"Local\Xilonen.Wake.7c41d2e9";
        static string ArgsFile { get { return Path.Combine(Path.GetTempPath(), "Xilonen.args." + Environment.UserName + ".txt"); } }

        [STAThread]
        static int Main(string[] args)
        {
            string shotDir = null, dataDir = null;
            bool selftest = false, online = false;
            var files = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string low = a.ToLowerInvariant();
                if (low == "--selftest") selftest = true;
                else if (low == "--online") online = true;
                else if (low == "--screenshot" && i + 1 < args.Length) shotDir = args[++i];
                else if (low == "--data" && i + 1 < args.Length) dataDir = args[++i];
                else if (!low.StartsWith("--")) files.Add(a);
            }

            try { Win32.SetProcessDPIAware(); } catch { }
            float scale = 1f;
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f; } catch { }
            Theme.Init(scale);
            XTheme.Init();
            Net.Init();

            if (selftest) return SelfTest.Run(online);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }

            if (shotDir != null) return Screenshots.Run(shotDir);

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // hand the files to the running instance and wake it
                    try
                    {
                        if (files.Count > 0) File.AppendAllLines(ArgsFile, files, Encoding.UTF8);
                        using (var ev = EventWaitHandle.OpenExisting(WakeName)) ev.Set();
                    }
                    catch { }
                    return 0;
                }
                var wake = new EventWaitHandle(false, EventResetMode.AutoReset, WakeName);
                try { File.Delete(ArgsFile); } catch { }

                var cfg = dataDir != null ? Settings.LoadFrom(dataDir) : Settings.Load();
                Net.Proxy = cfg.Proxy;
                Online.Cfg = cfg;
                var tools = new Tools(cfg.ToolsDir);
                var player = new Player(cfg, tools);

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => Log(cfg, e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(cfg, e.ExceptionObject as Exception);

                var form = new MainForm(player);
                form.Start(files.ToArray());
                form.Show();

                var listener = new Thread(() =>
                {
                    while (true)
                    {
                        wake.WaitOne();
                        string[] extra = new string[0];
                        try { if (File.Exists(ArgsFile)) { extra = File.ReadAllLines(ArgsFile, Encoding.UTF8); File.Delete(ArgsFile); } } catch { }
                        try
                        {
                            form.BeginInvoke((MethodInvoker)delegate
                            {
                                if (extra.Length > 0) form.OpenArgs(extra);
                                else form.ShowFromTray();
                            });
                        }
                        catch { return; }
                    }
                }) { IsBackground = true, Name = "Xilonen instance listener" };
                listener.Start();

                Application.Run(new ApplicationContext());
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        public static void Log(Settings cfg, Exception ex)
        {
            if (ex == null) return;
            try
            {
                string path = Path.Combine(cfg.Dir, "Xilonen.log");
                File.AppendAllText(path, DateTime.Now.ToString("s") + "  " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
    }
}
