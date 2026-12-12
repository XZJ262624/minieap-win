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

        static Sample Example(string scenario)
        {
            var s = new Sample {
                Adapter = "Intel I226-V", Matched = true, Authentication = Auth.Accepted, Link = true,
                GatewayAddress = "192.0.2.1", Gateway = new Probe(Result.Ok, 1),
                Dns = new Probe(Result.Ok, 8), Web = Probe.HttpResult(200, 125),
                Down = 3355443, Up = 122880, Entry = "模拟模式，连接入口已禁用", AuthStamp = 1
            };
            switch (scenario)
            {
                case "ok": break;
                case "offline":
                    s.Authentication = Auth.Off; s.Link = false; s.Matched = false;
                    s.Down = s.Up = -1; s.GatewayAddress = null;
                    s.Gateway = new Probe(Result.Missing); s.Dns = s.Web = new Probe(Result.Failed); break;
                case "auth": s.Authentication = Auth.Connecting; s.Web = new Probe(Result.Pending); break;
                case "failed": s.Authentication = Auth.Rejected; break;
                case "unknown": s.Authentication = Auth.Unknown; s.Matched = false; break;
                case "dns": s.Dns = new Probe(Result.Timeout); s.Web = new Probe(Result.Failed); break;
                case "web": s.Web = new Probe(Result.Failed); break;
                case "403": s.Web = Probe.HttpResult(403, 210); break;
                case "ping": s.Gateway = new Probe(Result.Timeout); break;
                case "wake": s.Authentication = Auth.Stale; s.Wake = 2; break;
                default: return null;
            }
            return s;
        }

        static int Usage()
        {
            Console.Error.WriteLine("NetworkPanel.exe [--local | --demo [ok|offline|auth|failed|unknown|dns|web|403|ping|wake]] [--snapshot] [--details]");
            return 2;
        }

        static int Main(string[] args)
        {
            Mode mode = Mode.Live;
            bool snapshot = false, details = false;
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
                else if (args[i] == "--details") details = true;
                else return Usage();
            }
            if (snapshot && mode == Mode.Live) mode = Mode.Local;
            var panel = new Panel(mode);
            var monitor = new Monitor(mode == Mode.Local);
            if (details) panel.Press('D');
            if (snapshot)
            {
                var sample = mode == Mode.Demo ? Example(scenario) : monitor.Collect(false);
                if (mode != Mode.Demo) sample.Entry = Connection.TaskAction(false);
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
            if (Console.IsInputRedirected || Console.IsOutputRedirected) return Usage();
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop = true; };
            using (var screen = new Screen())
            {
                Task<Sample> read = null;
                Task<string> open = null;
                string entry = null;
                long next = 0;
                bool refresh = false, dirty = true;
                while (!stop)
                {
                    while (Console.KeyAvailable)
                    {
                        Action action = panel.Press(Console.ReadKey(true).KeyChar);
                        if (action == Action.Quit) return 0;
                        if (action == Action.Refresh) refresh = true;
                        if (action == Action.Connect && mode == Mode.Live)
                            open = Task.Run(() => Connection.TaskAction(true));
                        dirty = true;
                    }
                    if (open != null && open.IsCompleted)
                    {
                        panel.Opened(open.Result);
                        open = null;
                        dirty = refresh = true;
                    }
                    long now = Session.GetTickCount64();
                    if (read != null && read.IsCompleted)
                    {
                        Sample s = read.Result;
                        if (mode != Mode.Demo && s.Wake != Session.WakeTime())
                        {
                            // Never paint a sample that was queued before sleep.
                            refresh = true;
                            s = new Sample { Authentication = Auth.Stale, Wake = Session.WakeTime() };
                        }
                        panel.Update(s);
                        read = null;
                        dirty = true;
                    }
                    if (read == null && (refresh || now >= next))
                    {
                        bool force = refresh;
                        read = Task.Run(() => {
                            if (mode == Mode.Demo) return Example(scenario);
                            try
                            {
                                if (entry == null || force) entry = Connection.TaskAction(false);
                                Sample s = monitor.Collect(force);
                                s.Entry = entry;
                                return s;
                            }
                            catch (Exception) { return new Sample { Authentication = Auth.Unavailable, Wake = Session.WakeTime() }; }
                        });
                        refresh = false;
                        next = now + 1000;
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
                else if (lines[i].StartsWith("---")) frame.Append("\x1b[90m");
                frame.Append(lines[i]).Append("\x1b[0m\x1b[K");
            }
            if (vt) Print(frame.Append("\x1b[J").ToString());
            else
            {
                Console.SetCursorPosition(0, Console.WindowTop);
                for (int i = 0; i < Math.Min(height, 18); ++i)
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
