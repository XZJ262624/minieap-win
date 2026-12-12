using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MiniEapPanel;

static class TrayTests
{
    [DllImport("kernel32.dll")]
    static extern bool GetExitCodeProcess(IntPtr process, out int code);

    static void Check(bool value, string reason)
    {
        if (!value) throw new Exception("FAIL: tray " + reason);
    }

    static Sample Example(string scenario, long now, long round)
    {
        var s = Program.Example(scenario);
        s.Now = now;
        s.AuthStamp = 100;
        s.PrimaryRound = s.SecondaryRound = round;
        s.Proxy.Pid = 111;
        s.Proxy.Port = 3128;
        return s;
    }

    static Alerts Ready()
    {
        var alerts = new Alerts();
        Check(alerts.Observe(Example("ok", 80000, 1)) == null, "no login notification");
        return alerts;
    }

    static void Appearance()
    {
        foreach (string scenario in new[] { "ok","offline","auth","failed","unknown","dns","web","403","ping","wake","proxy","shared","loss" })
        {
            TrayHealth health = TrayHealth.Evaluate(Program.Example(scenario));
            Check(health.Text.Length < 52, "tooltip");
            Light expected = scenario == "ok" || scenario == "ping" ? Light.Good :
                scenario == "failed" ? Light.Disconnected :
                new[] { "offline","auth","unknown","wake" }.Contains(scenario) ? Light.Waiting : Light.Attention;
            Check(health.Color == expected, "severity " + scenario);
        }
        var s = Example("ok", 50000, 1);
        s.Share.State = SharingState.ScopeMatch;
        s.Share.Downstream = false;
        Check(TrayHealth.Evaluate(s).Color == Light.Good, "unverified ICS is not a fault");
        Console.WriteLine("PASS: tray four indicators, 13 scenarios, unverified sharing and single ping");
    }

    static void Authentication()
    {
        Alerts a = Ready();
        for (int i = 0; i < 6; i++)
        {
            Notice n = a.Observe(Example("failed", 100000 + 1000*i, 2));
            Check((n != null) == (i == 2), "auth threshold and dedup");
        }
        foreach (var state in new[] { Auth.Stale, Auth.Unknown, Auth.Connecting, Auth.Accepted })
        {
            Sample old = Example("ok", 109000, 3);
            old.Authentication = state;
            Check(a.Observe(old) == null, "no recovery from external connectivity or old auth");
        }
        Sample fresh = Example("ok", 110000, 4);
        fresh.AuthStamp = 109900;
        Check(a.Observe(fresh).Recovered && a.Observe(fresh) == null, "fresh authentication recovery once");
        a = Ready();
        for (int i = 0; i < 6; ++i)
        {
            Sample down = Example("ok", 120000 + 1000*i, 2);
            down.Matched = i >= 3;
            down.Link = false;
            down.Authentication = Auth.Stale;
            Notice n = a.Observe(down);
            Check((n != null) == (i == 5), "matched link only");
        }
        fresh.Wake = 109000;
        fresh.Now = 112000;
        Check(a.Observe(fresh) == null && Feed.Current(fresh, 111000).Authentication == Auth.Stale &&
            Feed.Current(fresh, -1).Authentication == Auth.Stale, "drop pre-wake result and old recovery");
        a = Ready();
        for (int i = 0; i < 4; ++i)
        {
            Sample s = Example("failed", 130000 + i*1000, 3);
            s.Wake = 129000;
            Check(a.Observe(s) == null, "wake grace");
        }
        Console.WriteLine("PASS: tray auth/physical link, wait for fresh event, wake grace and invalidation");
    }

    static void Network()
    {
        Alerts a = Ready();
        for (int i = 0; i < 30; ++i)
            Check(a.Observe(Example("web", 100000 + 1000*i, 2)) == null, "cached web failure");
        Sample half = Example("web", 130000, 2);
        half.PrimaryRound = 3;
        Check(a.Observe(half) == null, "single updated site");
        half.Primary = half.Secondary = new Probe(Result.Pending);
        Check(a.Observe(half) == null, "manual refresh pending");
        Check(!a.Observe(Example("web", 131000, 3)).Recovered, "two complete failed rounds");
        Check(a.Observe(Example("web", 146000, 4)) == null, "persistent failure");
        Sample codes = Example("403", 150000, 5);
        codes.Secondary = codes.Primary;
        Check(a.Observe(codes) == null, "site replies are inconclusive");
        Check(a.Observe(Example("403", 160000, 6)).Recovered, "second site recovered");
        a = Ready();
        Check(a.Observe(Example("web", 110000, 2)) == null, "first failure");
        Sample changed = Example("web", 125000, 3);
        changed.Generation = 1;
        Check(a.Observe(changed) == null, "reset on route change");
        Console.WriteLine("PASS: tray distinct HTTPS rounds, pending refresh, 403, recovery and changed network");

        a = Ready();
        Check(a.Observe(Example("proxy", 100000, 2)) == null, "proxy debounce");
        Check(a.Observe(Example("web", 115000, 3)) == null, "both paths failed");
        Sample p = Example("proxy", 130000, 4);
        Check(a.Observe(p) == null, "no comparison across failed direct round");
        p.SameRound = false;
        p.PrimaryRound = 5;
        Check(a.Observe(p) == null, "reject mismatched probes");
        p.SameRound = true; p.Proxy.Pid++;
        Check(a.Observe(p) == null, "new owner");
        p.PrimaryRound++; p.Proxy.Port++;
        Check(a.Observe(p) == null && a.Observe(p) == null, "new listener");
        p.PrimaryRound++;
        Check(a.Observe(p).Page == Page.Proxy && a.Observe(p) == null, "one proxy notification");
        p.PrimaryRound++;
        p.ViaProxy = Probe.HttpResult(407, 1);
        Check(a.Observe(p) == null, "407 not recovery");
        p.PrimaryRound++;
        p.ViaProxy = Probe.HttpResult(200, 1);
        Check(a.Observe(p).Recovered, "verified proxy recovery");
        Console.WriteLine("PASS: tray proxy comparison by round, PID, listener, HTTP status and recovery");
    }

    static void Ipc()
    {
        string name = @"Local\MiniEAP.Tests." + Guid.NewGuid().ToString("N");
        foreach (bool console in new[] { true, false })
        using (var first = new PanelInstance(Mode.Demo, console, name))
        using (var next = new PanelInstance(Mode.Demo, !console, name))
        {
            Check(first.First && !next.First && next.ConsoleRunning == console, "single collector");
            next.Request(Page.Proxy);
            next.Request(Page.Proxy);
            Check(first.Take() == Page.Proxy && !first.Take().HasValue, "coalesce activation");
        }
        string exe = @"C:\Example Path\NetworkTray.exe";
        Check(TraySettings.Command(exe) == "\"" + exe + "\"" &&
            TraySettings.Classify(null, exe) == StartupState.Off &&
            TraySettings.Classify(TraySettings.Command(exe), exe) == StartupState.On &&
            TraySettings.Classify(exe, exe) == StartupState.Conflict &&
            TraySettings.Classify(1, exe) == StartupState.Conflict, "Run command and value ownership");
        using (var self = Process.GetCurrentProcess())
        using (var owner = new TrayLink())
        using (var client = new TrayLink(owner.Token, self.Id))
        {
            Sample sample = Example("ok", 200000, 2);
            var f = new TrayFrame { Mode = Mode.Demo, Data = sample, Page = Page.Proxy,
                Selection = 2, Events = new[] { "中文" } };
            Check(owner.Publish(f), "write snapshot");
            var r = client.Read(Mode.Demo);
            Check(r.Page == f.Page && r.Data.Proxy.Pid == 0 && r.Data.Proxy.Port == 0 &&
                r.Events.Single() == "中文" && r.Data.Time.ToString("yyyyMMddHHmmss") == sample.Time.ToString("yyyyMMddHHmmss") &&
                r.Data.Link == true && r.Data.History.Length == sample.History.Length &&
                r.Data.TodayIn == sample.TodayIn && r.Data.Primary.HttpCode == 200 && client.Read(Mode.Demo) == null,
                "snapshot roundtrip, local clock, no PID or port");
            client.RequestRefresh(); client.RequestRefresh();
            Check(owner.TakeRefresh() && !owner.TakeRefresh(), "coalesce refresh");
            Check(owner.Publish(f), "second snapshot");
            bool blocked = false;
            try { client.Read(Mode.Live); } catch (InvalidDataException) { blocked = true; }
            Check(blocked, "read-only mode bound to snapshot");
        }
        Console.WriteLine("PASS: isolated tray instance, startup conflict policy, read-only bounded snapshots and refresh");
    }

    static void ProbeTiming()
    {
        var slot = new Probe.Slot();
        int calls = 0;
        using (var done = new ManualResetEventSlim())
        {
            Func<Probe> test = () => {
                Interlocked.Increment(ref calls);
                done.Wait(5000);
                return Probe.HttpResult(200, 12);
            };
            slot.Poll(test, 100, false, pairedStart: true);
            Check(slot.Launched && slot.Poll(test, 15100, false, pairedStart: true).State == Result.Timeout &&
                !slot.Launched, "busy proxy skips round");
            done.Set();
            Check(SpinWait.SpinUntil(() => slot.Finished, 1200), "late proxy fixture");
            slot.Poll(test, 16000, true, pairedStart: false);
            Check(!slot.Launched && calls == 1, "no unpaired retries");
            slot.Poll(test, 30100, false, pairedStart: true);
            Check(slot.Launched && SpinWait.SpinUntil(() => slot.Finished, 1200), "join fresh pair");
            Check(slot.Poll(test, 30200, false, pairedStart: false).State == Result.Ok &&
                slot.ResultStart == 30100 && calls == 2, "recovered same round");
        }
        Console.WriteLine("PASS: slow mock proxy skips overlapping request and rejoins the next direct round");
    }

    // Test-only WinForms message pump. No shell icon, balloons, real settings or network.
    internal static int Host()
    {
        Application.EnableVisualStyles();
        using (var activation = new PanelInstance(Mode.Demo, false, @"Local\MiniEAP.Tests." + Guid.NewGuid().ToString("N")))
        using (var tray = new TrayContext(Mode.Demo, "dns", false, activation, false))
        using (var timeout = new System.Windows.Forms.Timer { Interval = 100 })
        {
            Task<string> stop = Task.Run(() => Console.ReadLine());
            var clock = Stopwatch.StartNew();
            bool ready = false;
            int child = 0;
            long checkAt = 0;
            timeout.Tick += delegate {
                if (!ready && tray.Status.Contains("外网探测异常"))
                {
                    Console.WriteLine(tray.ViewArguments);
                    ready = true;
                }
                if (stop.IsCompleted && stop.Result == "open")
                {
                    activation.Request(Page.Proxy);
                    checkAt = clock.ElapsedMilliseconds + 1000;
                    stop = Task.Run(() => Console.ReadLine());
                }
                if (checkAt > 0 && clock.ElapsedMilliseconds >= checkAt)
                {
                    if (child == 0 && tray.ViewerId != 0)
                    {
                        child = tray.ViewerId;
                        activation.Request(Page.Sharing);
                        checkAt = clock.ElapsedMilliseconds + 750;
                    }
                    else
                    {
                        Console.WriteLine(child == tray.ViewerId ? child : 0);
                        checkAt = 0;
                    }
                }
                if (clock.ElapsedMilliseconds >= 40000 || stop.IsCompleted) tray.ExitThread();
            };
            timeout.Start();
            Application.Run(tray);
            return ready ? 0 : 1;
        }
    }

    static void Windows()
    {
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        string driver = Path.Combine(dir, "panel-console-driver.exe");
        var info = new ProcessStartInfo(Path.Combine(dir, "panel-tests.exe"), "--tray-host") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        using (Process host = Process.Start(info))
        try
        {
            Task<string> line = host.StandardOutput.ReadLineAsync();
            Check(line.Wait(10000) && line.Result != null && line.Result.StartsWith("--tray-view "), "demo message pump");
            string view = "\\\"" + Path.Combine(dir, "NetworkPanel.exe") + "\\\" " + line.Result;
            foreach (string key in new[] { "Q", "Ctrl+C" })
            {
                var start = new ProcessStartInfo(driver, "--tray-panel \"" + view + "\" " + key) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
                };
                using (var child = Process.Start(start))
                {
                    Check(child.WaitForExit(14000), "viewer timeout");
                    Console.Write(child.StandardOutput.ReadToEnd());
                    Check(child.ExitCode == 0 && !host.HasExited, "hide/reopen " + key + " " +
                        child.ExitCode + " " + child.StandardError.ReadToEnd());
                }
            }
            host.StandardInput.WriteLine("open");
            var reused = host.StandardOutput.ReadLineAsync();
            Check(reused.Wait(7000) && !String.IsNullOrEmpty(reused.Result) && reused.Result != "0",
                "tray opens and reuses one hidden viewer");
            using (var viewer = Process.GetProcessById(Int32.Parse(reused.Result)))
            {
                IntPtr handle = viewer.Handle;
                int code;
                Check(!viewer.HasExited, "viewer attached");
                host.StandardInput.WriteLine("stop");
                Check(host.WaitForExit(5000) && host.ExitCode == 0 && viewer.WaitForExit(5000) &&
                    GetExitCodeProcess(handle, out code) && code == 0, "viewer exits on owner shutdown");
            }
        }
        finally { if (!host.HasExited) host.StandardInput.Close(); }
        Console.WriteLine("PASS: real hidden tray message loop, Q/Ctrl+C, viewer launch, reuse and clean shutdown");
    }

    internal static void Run()
    {
        Appearance();
        Authentication();
        Network();
        ProbeTiming();
        Ipc();
        Windows();
    }
}
