using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Xilonen
{
    /// voidtools Everything search over its WM_COPYDATA IPC (no es.exe / SDK DLL needed).
    /// Must be created and used on the UI thread (replies arrive as window messages).
    sealed class EverythingClient : NativeWindow, IDisposable
    {
        const int WM_COPYDATA = 0x004A;
        const int COPYDATA_QUERYW = 2;          // EVERYTHING_IPC_COPYDATAQUERYW
        const int FLAG_FOLDER = 1;
        static readonly string[] WindowClasses = { "EVERYTHING_TASKBAR_NOTIFICATION", "EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)" };

        [StructLayout(LayoutKind.Sequential)]
        struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, ref COPYDATASTRUCT cds);
        [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, int msg, int action, IntPtr info);

        int replyId = 0x58494C00; // "XIL\0"
        TaskCompletionSource<List<SearchResult>> pending;
        int pendingId;

        public EverythingClient()
        {
            CreateHandle(new CreateParams { Caption = "Xilonen Everything IPC" });
            try { ChangeWindowMessageFilterEx(Handle, WM_COPYDATA, 1, IntPtr.Zero); } catch { } // Everything usually runs elevated
        }

        public static IntPtr FindEverything()
        {
            foreach (var c in WindowClasses)
            {
                IntPtr h = FindWindow(c, null);
                if (h != IntPtr.Zero) return h;
            }
            return IntPtr.Zero;
        }

        public static bool IsRunning { get { return FindEverything() != IntPtr.Zero; } }

        public static string FindInstall()
        {
            var candidates = new List<string>();
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Everything", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Everything" })
                {
                    try
                    {
                        using (var k = hive.OpenSubKey(key))
                        {
                            string loc = k?.GetValue("InstallLocation") as string;
                            if (!string.IsNullOrEmpty(loc)) candidates.Add(Path.Combine(loc, "Everything.exe"));
                            string icon = k?.GetValue("DisplayIcon") as string;
                            if (!string.IsNullOrEmpty(icon)) candidates.Add(icon.Trim('"').Split(',')[0]);
                        }
                    }
                    catch { }
                }
            }
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything", "Everything.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Everything", "Everything.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Everything", "Everything.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Everything 1.5a", "Everything64.exe"));
            string tools = Tools.Current?.Dir; // portable copy from Menu > Tools (last: an installed Everything wins)
            if (tools != null) candidates.Add(Path.Combine(tools, "everything", "Everything.exe"));
            foreach (var c in candidates) if (File.Exists(c)) return c;
            return null;
        }

        public static bool Start()
        {
            string exe = FindInstall();
            if (exe == null) return false;
            try { Process.Start(new ProcessStartInfo(exe, "-startup") { UseShellExecute = true }); return true; }
            catch { return false; }
        }

        /// Sends the query; the reply arrives asynchronously as WM_COPYDATA.
        public Task<List<SearchResult>> Query(string text, int max, CancellationToken ct)
        {
            IntPtr ev = FindEverything();
            if (ev == IntPtr.Zero) throw new InvalidOperationException("Everything is not running");
            pending?.TrySetCanceled();
            var tcs = new TaskCompletionSource<List<SearchResult>>();
            pending = tcs;
            pendingId = ++replyId;

            // EVERYTHING_IPC_QUERYW: reply_hwnd, reply_copydata_message, search_flags, offset, max_results, WCHAR search[]
            int strBytes = (text.Length + 1) * 2;
            int size = 20 + strBytes;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buf, 0, unchecked((int)Handle.ToInt64())); // HWNDs are 32-bit significant even on x64
                Marshal.WriteInt32(buf, 4, pendingId);
                Marshal.WriteInt32(buf, 8, 0);
                Marshal.WriteInt32(buf, 12, 0);
                Marshal.WriteInt32(buf, 16, max);
                var chars = (text + "\0").ToCharArray();
                Marshal.Copy(chars, 0, buf + 20, chars.Length);
                var cds = new COPYDATASTRUCT { dwData = (IntPtr)COPYDATA_QUERYW, cbData = size, lpData = buf };
                IntPtr ok = SendMessage(ev, WM_COPYDATA, Handle, ref cds);
                if (ok == IntPtr.Zero) { pending = null; throw new InvalidOperationException("Everything rejected the query"); }
            }
            finally { Marshal.FreeHGlobal(buf); }

            ct.Register(() => tcs.TrySetCanceled());
            var timeout = new System.Windows.Forms.Timer { Interval = 10000 };
            timeout.Tick += delegate { timeout.Dispose(); tcs.TrySetException(new TimeoutException("Everything did not answer (is its database still loading?)")); };
            timeout.Start();
            tcs.Task.ContinueWith(_ => { try { timeout.Dispose(); } catch { } }, TaskScheduler.FromCurrentSynchronizationContext());
            return tcs.Task;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_COPYDATA)
            {
                var cds = (COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(COPYDATASTRUCT));
                if (pending != null && cds.dwData.ToInt64() == pendingId)
                {
                    var tcs = pending;
                    pending = null;
                    try { tcs.TrySetResult(ParseList(cds.lpData, cds.cbData)); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                }
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        /// EVERYTHING_IPC_LISTW: totfolders, totfiles, totitems, numfolders, numfiles, numitems, offset, items[{flags, filename_offset, path_offset}]
        internal static List<SearchResult> ParseList(IntPtr p, int size)
        {
            var list = new List<SearchResult>();
            if (p == IntPtr.Zero || size < 28) return list;
            int numItems = Marshal.ReadInt32(p, 20);
            for (int i = 0; i < numItems; i++)
            {
                int o = 28 + i * 12;
                if (o + 12 > size) break;
                int flags = Marshal.ReadInt32(p, o);
                if ((flags & FLAG_FOLDER) != 0) continue;
                int nameOff = Marshal.ReadInt32(p, o + 4), pathOff = Marshal.ReadInt32(p, o + 8);
                if (nameOff <= 0 || nameOff >= size || pathOff <= 0 || pathOff >= size) continue;
                string name = Marshal.PtrToStringUni(p + nameOff), dir = Marshal.PtrToStringUni(p + pathOff);
                string full = Path.Combine(dir, name);
                var t = Track.FromPath(full);
                list.Add(new SearchResult { Track = t, Info = dir });
            }
            return list;
        }

        public void Dispose() { pending?.TrySetCanceled(); DestroyHandle(); }
    }

    /// Fallback when Everything isn't available: a simple in-memory index of the library folders.
    sealed class LocalIndex
    {
        readonly object gate = new object();
        List<string> files;
        Task scanning;
        public int Count { get { lock (gate) return files != null ? files.Count : 0; } }
        public bool Ready { get { lock (gate) return files != null; } }

        public Task EnsureScanned(IList<string> folders, bool rescan)
        {
            lock (gate)
            {
                if (!rescan && (files != null || scanning != null)) return scanning ?? Task.FromResult(0);
                var dirs = new List<string>(folders);
                scanning = Task.Run(() =>
                {
                    var found = new List<string>();
                    foreach (var d in dirs) Walk(d, found, 0);
                    lock (gate) { files = found; scanning = null; }
                });
                return scanning;
            }
        }

        static void Walk(string dir, List<string> found, int depth)
        {
            if (depth > 24) return;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                    if (Media.IsMediaExt(Path.GetExtension(f))) found.Add(f);
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    try { if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                    Walk(d, found, depth + 1);
                }
            }
            catch { }
        }

        public List<SearchResult> Search(string q, int max, bool withVideo)
        {
            var terms = q.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var result = new List<SearchResult>();
            List<string> snapshot;
            lock (gate) snapshot = files;
            if (snapshot == null) return result;
            foreach (var f in snapshot)
            {
                if (!withVideo && Media.IsVideoExt(Path.GetExtension(f))) continue;
                string low = f.ToLowerInvariant();
                bool all = true;
                foreach (var t in terms) if (low.IndexOf(t, StringComparison.Ordinal) < 0) { all = false; break; }
                if (!all) continue;
                result.Add(new SearchResult { Track = Track.FromPath(f), Info = Path.GetDirectoryName(f) });
                if (result.Count >= max) break;
            }
            return result;
        }
    }
}
