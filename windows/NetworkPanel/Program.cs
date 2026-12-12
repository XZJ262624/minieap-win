using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Direct csc builds otherwise inherit old .NET Framework TLS defaults.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace MiniEapPanel
{
    static class Program
    {
        static volatile bool stop;

        internal static Sample Example(string scenario)
        {
            var s = new Sample {
                Adapter = "Intel I226-V", Matched = true, Authentication = Auth.Accepted, Link = true,
                GatewayAddress = "192.0.2.1", Gateway = new Probe(Result.Ok, 1),
                Dns = new Probe(Result.Ok, 8), Web = Probe.HttpResult(200, 125),
                Down = 3355443, Up = 122880, Entry = "模拟模式，连接入口已禁用", AuthStamp = 1, Now = 45360001,
                Proxy = new ProxyInfo { Running = true, State = ProxyState.Owned },
                ViaProxy = Probe.HttpResult(200, 186), Secondary = Probe.HttpResult(200, 42), SameRound = true,
                Share = Sharing.FromPair("校园网上行", "有线下行", true, true), LinkBps = 1000000000,
                Echoes = 20, Jitter = 1.3, TodayIn = 9040906158L, TodayOut = 1352914700,
                TotalIn = 10100582111L, TotalOut = 1531853610,
                History = new double[] { 1,2,3,4,7,5,4,3,4,5,7,8,6,3,2,1,1,2,5,6,5,7,8,6,3,3,2,1,3,4,2,6,5,3,1,1,2,4,6,4 }
            };
            switch (scenario)
            {
                case "ok": break;
                case "offline":
                    s.Authentication = Auth.Off; s.Link = false; s.Matched = false;
                    s.Down = s.Up = -1; s.GatewayAddress = null;
                    s.Gateway = new Probe(Result.Missing); s.Dns = s.Web = s.Secondary = s.ViaProxy = new Probe(Result.Failed);
                    s.History = new double[0]; s.Echoes = 0; s.Jitter = -1; s.Share.Upstream = false; break;
                case "auth": s.Authentication = Auth.Connecting; s.Web = new Probe(Result.Pending); break;
                case "failed": s.Authentication = Auth.Rejected; break;
                case "unknown": s.Authentication = Auth.Unknown; s.Matched = false; break;
                case "dns": s.Dns = new Probe(Result.Timeout); s.Web = s.Secondary = s.ViaProxy = new Probe(Result.Failed); break;
                case "web": s.Web = s.Secondary = s.ViaProxy = new Probe(Result.Failed); break;
                case "403": s.Primary = Probe.HttpResult(403, 210); s.Web = s.Secondary; break;
                case "proxy": s.ViaProxy = Probe.WebFailure(System.Net.WebExceptionStatus.ConnectFailure); break;
                case "shared": s.Share.Downstream = false; break;
                case "loss": s.LostEchoes = 5; s.Jitter = 36.7; break;
                case "ping": s.Gateway = new Probe(Result.Timeout); break;
                case "wake": s.Authentication = Auth.Stale; s.Wake = 2; break;
                default: return null;
            }
            if (s.Primary == null) s.Primary = s.Web;
            s.Log = Archive.Demo(s.Time);
            s.Log.Days[29].Rx = s.TodayIn;
            s.Log.Days[29].Tx = s.TodayOut;
            s.Devices = DeviceList.Demo();
            s.Storage = "模拟数据";
            return s;
        }

        static int Usage()
        {
            Console.Error.WriteLine("NetworkPanel.exe [--local | --demo [ok|offline|auth|failed|unknown|dns|web|403|ping|wake|proxy|shared|loss]] [--snapshot] [--details|--proxy|--sharing|--stats|--history|--devices|--settings] [--no-save]");
            return 2;
        }

        [STAThread]
        static int Main(string[] args)
        {
            Mode mode = Mode.Live;
            if (args.Length == 4 && args[0] == "--tray-view")
            {
                int pid;
                if (!Int32.TryParse(args[2], out pid) || !Enum.TryParse(args[3], out mode) ||
                    !Enum.IsDefined(typeof(Mode), mode) || Console.IsInputRedirected || Console.IsOutputRedirected)
                    return Usage();
                try
                {
                    using (var viewer = new TrayLink(args[1], pid))
                        return Run(mode, null, false, '\0', viewer, null);
                }
                catch (Exception) { Console.Error.WriteLine("无法读取托盘数据，请从托盘重新打开面板。"); return 1; }
            }
            bool snapshot = false, save = true;
            char page = '\0';
            string scenario = "ok";
            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i] == "--local" && mode == Mode.Live) mode = Mode.Local;
                else if (args[i] == "--demo" && mode == Mode.Live)
                {
                    mode = Mode.Demo;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) scenario = args[++i];
                    if (Example(scenario) == null) return Usage();
                }
                else if (args[i] == "--snapshot") snapshot = true;
                else if (args[i] == "--no-save") save = false;
                else if (args[i] == "--details" && page == '\0') page = 'D';
                else if (args[i] == "--proxy" && page == '\0') page = 'V';
                else if (args[i] == "--sharing" && page == '\0') page = 'L';
                else if (args[i] == "--stats" && page == '\0') page = 'T';
                else if (args[i] == "--history" && page == '\0') page = 'H';
                else if (args[i] == "--devices" && page == '\0') page = 'E';
                else if (args[i] == "--settings" && page == '\0') page = 'S';
                else return Usage();
            }
            if (snapshot && mode == Mode.Live) mode = Mode.Local;
            if (snapshot)
            {
                var panel = new Panel(mode);
                var monitor = new Monitor(mode == Mode.Local);
                if (page != '\0') panel.Press(page);
                var sample = mode == Mode.Demo ? Example(scenario) : monitor.Collect(false, true);
                if (mode != Mode.Demo)
                {
                    sample.Entry = Connection.TaskAction(false);
                    using (var archive = new Journal(save ? Journal.Folder : null, false)) archive.Observe(sample, true);
                }
                panel.Update(sample);
                string text = String.Join(Environment.NewLine, panel.Render(72, 24)) + Environment.NewLine;
                if (!Console.IsOutputRedirected) Screen.Print(text);
                else
                {
                    byte[] data = Encoding.UTF8.GetBytes(text);
                    Console.OpenStandardOutput().Write(data, 0, data.Length);
                }
                return 0;
            }
            using (var instance = mode == Mode.Live ? new PanelInstance(mode, true) : null)
            {
                if (instance != null && !instance.First)
                {
                    instance.Request(Panel.PageKey(page));
                    return 0;
                }
                if (Console.IsInputRedirected || Console.IsOutputRedirected) return Usage();
                return Run(mode, scenario, save, page, null, instance);
            }
        }

        static int Run(Mode mode, string scenario, bool save, char page, TrayLink viewer, PanelInstance instance)
        {
            var panel = new Panel(mode, viewer != null);
            if (page != '\0') panel.Press(page);
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop = true; };
            using (var feed = viewer == null ? new Feed(mode, scenario, save) : null)
            using (var screen = new Screen())
            {
                Task<string> open = null;
                Task<string> measurement = null;
                int selection = 0;
                bool ready = viewer == null;
                bool refresh = false, dirty = true;
                while (!stop)
                {
                    if (viewer != null && viewer.Closed) break;
                    Page? request = instance == null ? null : instance.Take();
                    if (request.HasValue)
                    {
                        panel.SelectPage(request.Value);
                        TrayLink.FocusConsole();
                        dirty = true;
                    }
                    while (Console.KeyAvailable)
                    {
                        char key = Console.ReadKey(true).KeyChar;
                        if (!ready && Char.ToUpperInvariant(key) != 'Q') continue;
                        Action action = panel.Press(key);
                        if (action == Action.Quit) return 0;
                        if (action == Action.Refresh) refresh = true;
                        if (action == Action.Connect && mode == Mode.Live)
                            open = Task.Run(() => Connection.TaskAction(true));
                        if (action == Action.Proxy && mode == Mode.Live)
                            open = Task.Run(() => PopCatAction.Open(null));
                        if (action == Action.Export && mode == Mode.Live)
                        {
                            try
                            {
                                string folder = Report.Export(panel.Current, Journal.Folder);
                                panel.Feedback("导出完成  Exports\\" + Path.GetFileName(folder) + "  按 S 查路径");
                            }
                            catch (Exception) { panel.Feedback("导出未完成，请检查本机目录权限"); }
                        }
                        if (action == Action.CopyAddress || action == Action.CopySsh)
                        {
                            string copy = panel.Selected.Copy(action == Action.CopySsh);
                            if (copy == null || mode == Mode.Demo) panel.Feedback("当前目标不支持复制");
                            else try
                            {
                                System.Windows.Forms.Clipboard.SetText(copy);
                                panel.Feedback("已复制  " + copy);
                            }
                            catch (Exception) { panel.Feedback("剪贴板暂不可用"); }
                        }
                        if (action == Action.Measure && mode == Mode.Live && measurement == null)
                        {
                            Device target = panel.Selected;
                            measurement = Task.Run(() => DeviceBook.Measure(target));
                            panel.Feedback("正在测量所选设备...");
                        }
                        dirty = true;
                    }
                    if (open != null && open.IsCompleted)
                    {
                        panel.Opened(open.Result);
                        open = null;
                        dirty = refresh = true;
                    }
                    if (measurement != null && measurement.IsCompleted)
                    {
                        panel.Feedback(measurement.Result);
                        measurement = null;
                        dirty = true;
                    }
                    if (refresh)
                    {
                        if (viewer != null) viewer.RequestRefresh();
                        else feed.Refresh();
                        refresh = false;
                    }
                    if (viewer == null)
                    {
                        Sample sample = feed.Poll();
                        if (sample != null) { panel.Update(sample); dirty = true; }
                    }
                    else
                    {
                        TrayFrame frame = viewer.Read(mode);
                        if (frame != null)
                        {
                            if (frame.Selection != selection)
                            {
                                panel.SelectPage(frame.Page);
                                if (selection != 0) TrayLink.FocusConsole();
                                selection = frame.Selection;
                            }
                            if (frame.Data != null)
                            {
                                Sample sample = mode == Mode.Demo ? frame.Data : Feed.Current(frame.Data, Session.WakeTime());
                                ready = true;
                                panel.Update(sample);
                                if (sample == frame.Data) panel.ImportEvents(frame.Events);
                            }
                            dirty = true;
                        }
                    }
                    if (dirty || screen.Resized)
                    {
                        screen.Paint(panel);
                        dirty = false;
                    }
                    Thread.Sleep(50);
                }
            }
            return 0;
        }
    }

    // Write Unicode directly without changing the shared console code page.
    sealed class Screen : IDisposable
    {
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int number);
        [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr output, out uint mode);
        [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr output, uint mode);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern bool WriteConsoleW(IntPtr output, string text, int size, out int written, IntPtr reserved);
        static readonly IntPtr output = GetStdHandle(-11);
        readonly uint original;
        readonly bool vt;
        int width, height;
        public bool Resized { get { return width != Console.WindowWidth || height != Console.WindowHeight; } }

        public static void Print(string text)
        {
            int written;
            if (!WriteConsoleW(output, text, text.Length, out written, IntPtr.Zero) || written != text.Length)
                throw new IOException("Console output unavailable");
        }

        public Screen()
        {
            vt = GetConsoleMode(output, out original) && SetConsoleMode(output, original | 5);
            if (vt) Print("\x1b[?1049h\x1b[?25l");
        }

        public void Paint(Panel panel)
        {
            width = Console.WindowWidth;
            height = Console.WindowHeight;
            List<string> lines = panel.Render(width - 1, height);
            var frame = new StringBuilder("\x1b[H");
            for (int i = 0; i < lines.Count; ++i)
            {
                if (i > 0) frame.Append("\r\n");
                if (i == 0 || i == lines.Count - 1) frame.Append("\x1b[1;36m");
                else if (i == 1) frame.Append(panel.Warning ? "\x1b[33m" : "\x1b[32m");
                else if (lines[i].StartsWith("-- ")) frame.Append("\x1b[36m");
                else if (lines[i].StartsWith("---")) frame.Append("\x1b[90m");
                else if (lines[i].StartsWith("下载趋势")) frame.Append("\x1b[36m");
                frame.Append(lines[i]).Append("\x1b[0m\x1b[K");
            }
            if (vt) Print(frame.Append("\x1b[J").ToString());
            else
            {
                Console.SetCursorPosition(0, Console.WindowTop);
                for (int i = 0; i < Math.Min(height, 26); ++i)
                {
                    if (i > 0) Print("\r\n");
                    Print(Panel.Fit(i < lines.Count ? lines[i] : "", width - 1, true));
                }
            }
            panel.Painted(width - 1, height);
        }

        public void Dispose()
        {
            if (!vt) return;
            Print("\x1b[0m\x1b[?25h\x1b[?1049l");
            SetConsoleMode(output, original);
        }
    }
}
