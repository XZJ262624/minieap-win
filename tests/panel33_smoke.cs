using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Security.Principal;
using System.IO.MemoryMappedFiles;
using MiniEapPanel;
using Command = MiniEapPanel.Action;

static class Panel33Tests
{
    static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception("FAIL: V3.3 " + what);
    }

    static readonly DateTime Anchor = new DateTime(2026, 11, 29, 20, 0, 0);

    static Sample Fixture(int tick)
    {
        return new Sample {
            Now = 100000 + tick * 1000, Time = Anchor.AddSeconds(tick),
            Authentication = Auth.Accepted, AuthStamp = 50, Link = true, Matched = true,
            Gateway = new Probe(Result.Ok, 2), GatewayRound = 1000, TodayIn = 300 + tick, TodayOut = 200 + tick,
            TotalIn = tick, TotalOut = tick, DailySaved = true, Primary = Probe.HttpResult(200, 32),
            Secondary = Probe.HttpResult(200, 50), Web = new Probe(Result.Ok),
            Proxy = new ProxyInfo { State = ProxyState.Owned, Pid = 100, Port = 3128, Running = true },
            SameRound = true, ViaProxy = new Probe(Result.Ok)
        };
    }

    static string Folder()
    {
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "offline-" + Guid.NewGuid().ToString("N"));
    }

    static void Stats()
    {
        string folder = Folder();
        var path = Path.Combine(folder, "history-v33.json");
        using (var log = new Journal(folder, true))
        {
            log.Observe(Fixture(0), false);
            log.Observe(Fixture(1), false);
            log.Observe(Fixture(1), false);
            var s = Fixture(2);
            s.GatewayRound++;
            s.Gateway = new Probe(Result.Ok, 8);
            s.ViaProxy = new Probe(Result.Timeout);
            log.Observe(s, false);
            var day = log.Data.Days.Single();
            Check(day.Online == 2000 && day.Rx == 302 && day.Tx == 202, "absolute offsets, repeated frames");
            Check(day.Samples == 2 && day.Rtt == 10 && day.Delta == 6 && day.Changes == 1, "distinct pings");
            for (int i = 3; i <= 5; ++i)
            {
                s = Fixture(i);
                s.Authentication = Auth.Lost;
                s.ViaProxy = new Probe(Result.Timeout);
                s.GatewayRound = 1002;
                s.Gateway = new Probe(Result.Timeout);
                log.Observe(s, false);
            }
            Check(day.Samples == 3 && day.Timeouts == 1 && day.Loss == "33.3%", "gateway timeouts");
            Check(day.Drops == 1 && day.Offline == 2000 && day.ProxyErrors == 1, "one outage and proxy failure");
            log.Observe(Fixture(6), false);
            log.Observe(Fixture(50), false);
            Check(day.Online == 2000 && log.Data.Events.Count(e => e.Code == EventCode.ProxyOk) == 1, "unknown gaps");
            s = Fixture(51); s.Wake = 150000; s.Authentication = Auth.Stale;
            log.Observe(s, false);
            Check(day.Drops == 1 && day.Online == 2000, "wake barrier");
            s = Fixture(52); s.Time = Anchor.AddDays(1).Date; s.TodayIn = 17; s.TodayOut = 10;
            log.Observe(s, false);
            Check(log.Data.Days.Last().Rx == 17 && log.Data.Days.Last().Online == 0, "midnight");
            using (var concurrent = new Journal(folder, true))
                Check(concurrent.State.Contains("内存"), "writer ownership");
        }
        string stored = File.ReadAllText(path);
        Check(!stored.Contains("Address") && !stored.Contains("Adapter") && !stored.Contains("3128"), "no identifiers");
        using (var reopened = new Journal(folder, true))
        {
            Check(reopened.Data.Days.Count == 2 && reopened.Data.Days[0].Drops == 1, "round trip");
            for (int i = 1; i <= 32; ++i)
            {
                var s = Fixture(i*7);
                s.Time = Anchor.AddDays(i);
                reopened.Observe(s, false);
            }
            Check(reopened.Data.Days.Count == 30 && reopened.Data.Days[0].Day == Archive.Key(Anchor.AddDays(3)) &&
                reopened.Data.Events.All(e => String.CompareOrdinal(e.At, Archive.Key(Anchor.AddDays(3))) >= 0), "30 days");
        }
        File.WriteAllText(path, "{invalid");
        using (var log = new Journal(folder, true)) { log.Observe(Fixture(0), false); Check(log.State.Contains("内存"), "corruption"); }
        Check(File.ReadAllText(path) == "{invalid", "preserve corrupt source");
        string empty = Folder();
        using (var log = new Journal(empty, false)) log.Observe(Fixture(0), true);
        Check(!Directory.Exists(empty), "read-only mode no file");
        using (var log = new Journal(empty, true))
        {
            var a = Fixture(0); a.DailySaved = false;
            var b = Fixture(1); b.DailySaved = false; b.TotalIn = 500;
            log.Observe(a,false); log.Observe(b,false);
        }
        using (var log = new Journal(empty, true))
        {
            log.Observe(Fixture(0), false); log.Observe(Fixture(1),false);
            Check(log.Data.Days[0].Rx == 501, "smaller daily baseline after lock");
            log.Observe(new Sample { Authentication = Auth.Stale, Wake = 101000, Time = Anchor }, false);
            var a = Fixture(2); a.Wake = 101000; a.AuthStamp = 102000;
            log.Observe(a, false);
            Check(log.Data.Events.Count(e => e.Code == EventCode.Wake) == 1 &&
                log.Data.Events.Count(e => e.Code == EventCode.Monitoring) == 2, "queued pre-wake event");
        }
        Console.WriteLine("PASS: V3.1 day totals, wake/gaps, distinct pings, outages, proxy errors, 30 days and atomic persistence");
    }

    static void Reports()
    {
        Sample s = Program.Example("ok");
        s.Adapter = "SECRET-ADAPTER"; s.Entry = "SECRET-ENTRY"; s.Share.Target = "SECRET-HOST";
        string output = Report.Export(s, Folder());
        string[] csv = File.ReadAllLines(Path.Combine(output, "daily.csv"), Encoding.UTF8);
        string report = File.ReadAllText(Path.Combine(output, "diagnosis.txt"));
        Check(csv.Length == 31 && csv.All(line => line.Split(',').Length == 12), "CSV shape");
        string all = String.Join("", csv) + report;
        Check(report.Contains("代理请求恢复") && !all.Contains("SECRET") && !all.Contains("192.0.") &&
            !all.Contains("demo-a") && !all.Contains("02-00-00"), "redacted report");
        s.Log.Events[0].At = "=1+1";
        bool blocked = false;
        try { Report.Export(s, Folder()); } catch (InvalidDataException) { blocked = true; }
        Check(blocked, "invalid event blocked");
        Console.WriteLine("PASS: CSV and diagnosis, fixed fields, validation, no address, host, MAC, alias or entry");
    }

    static Device[] Inventory()
    {
        return DeviceBook.Parse(new[] { "IP | 设备 | MAC | 依据 | 日期",
            "10.99.0.10 | 板乙 | 02:00:00:00:00:10 | 设备树 | 2026-01-01",
            "10.99.0.2 | 板甲 | - | SSH 别名 fixture-a | 2026-01-01",
            "10.99.0.1 | 本机 | 02-00-00-00-00-01 | 本机 | 2026-01-01",
            "10.99.0.20 | 板丙 | - | SSH 别名 bad & calc | 2026-01-01",
            "bad row", "127.0.0.1 | invalid | - | - | -", "192.0.2.1 | invalid | - | - | -" });
    }

    static void Devices()
    {
        var ports = new[] { new DeviceBook.Port { Index = 8, Address = "10.99.0.1", Mac = "02-00-00-00-00-01", Mask = "255.255.255.0" } };
        var neighbor = new DeviceBook.Neighbor { Index = 8, Address = "10.99.0.2", State = 5, Mac = "02-00-00-00-00-02" };
        var wrong = new DeviceBook.Neighbor { Index = 9, Address = "10.99.0.10", State = 5, Mac = "02-00-00-00-00-12" };
        var book = new DeviceBook();
        DeviceList first = book.Resolve(Inventory(), ports, new[] { neighbor, wrong });
        Check(first.Items.Length == 4 && first.Items[0].State == Reach.Local && first.Items[1].State == Reach.Reachable &&
            first.Items[2].State == Reach.Unknown && first.Items[3].Alias == null, "scope, sort, aliases");
        Check(first.Items[1].Copy(true) == "ssh fixture-a" && first.Items[1].Copy(false) == "10.99.0.2" &&
            first.Items[0].Copy(true) == null && first.Items[3].Copy(true) == "ssh 10.99.0.20", "copy restrictions");
        wrong.Index = 8;
        neighbor.State = 4;
        DeviceList cache = book.Resolve(Inventory(), ports, new[] { neighbor, wrong });
        Check(cache.Items[1].State == Reach.Cached && cache.Items[2].State == Reach.Conflict &&
            cache.Items[2].Copy(true) == null, "stale cache vs MAC conflict");
        neighbor.State = 0;
        DeviceList down = book.Resolve(Inventory(), ports, new[] { neighbor });
        Check(down.Items[1].State == Reach.Unreachable, "unreachable evidence");
        using (var log = new Journal(null, false))
        {
            var s = Fixture(0); s.Devices = first; log.Observe(s, false);
            string last = s.Devices.Items[1].Last;
            s = Fixture(10); s.Devices = cache; log.Observe(s, false);
            Check(s.Devices.Items[1].Last == last && s.DeviceNotice == null, "cache not offline");
            s = Fixture(20); s.Devices = down; log.Observe(s, false);
            Check(s.DeviceNotice != null && s.Devices.Items[1].Last == last, "offline transition");
            s = Fixture(30); s.Devices = first; log.Observe(s, false);
            Check(s.DeviceNotice != null && s.Devices.Items[1].Last != last, "online transition");
        }
        neighbor.Mac = "02-00-00-00-99-02"; neighbor.State = 5;
        Check(book.Resolve(Inventory(), ports, new[] { neighbor }).Items[1].State == Reach.Conflict, "changed observation");
        Check(book.Resolve(Inventory(), new DeviceBook.Port[0], new[] { neighbor }).Items[1].State == Reach.NoInterface,
            "no trusted interface");
        var duplicate = DeviceBook.Parse(new[] { "IP", "10.99.0.2|A|-|-|-", "10.99.0.2|B|-|-|-" });
        var other = new DeviceBook.Port { Index = 9, Address = "10.99.0.2", Mask = "255.255.255.0", Mac = "02-00-00-00-01-01" };
        Check(book.Resolve(Inventory(), new[] { ports[0], other }, new DeviceBook.Neighbor[0]).Items[1].State ==
            Reach.Conflict, "local interface address overlap");
        Check(duplicate.Single().State == Reach.Conflict && !DeviceBook.SafeAlias("-oProxyCommand=foo"), "duplicates");
        Console.WriteLine("PASS: V3.3 fixture inventory, interface scope, MAC conflict, stale vs unreachable, events and safe clipboard text");
    }

    static void RecoveryLogic()
    {
        foreach (uint code in new uint[] { 0, 1, 2, 143, 259, 0xC000013A, 0x40010004 })
            Check(!ExitWatch.Abnormal(code, Auth.Accepted), "user exit and unknown errors");
        Check(ExitWatch.Abnormal(0xC0000409, Auth.Accepted) && ExitWatch.Abnormal(1, Auth.Lost) &&
            !ExitWatch.Abnormal(1, Auth.Rejected) && !ExitWatch.Abnormal(0xC0000409, Auth.Rejected), "evidence");
        var plan = new RecoveryPlan();
        var s = Fixture(0);
        plan.Observe(s, true, true, false, false);
        s.Authentication = Auth.Off;
        s.Proxy = new ProxyInfo { State = ProxyState.Absent, Running = false };
        plan.Observe(s, false, false, true, true);
        Check(!plan.Campus.Pending && !plan.Proxy.Pending, "opt out");
        plan.Observe(s, true, true, false, false);
        Check(!plan.Campus.Pending && !plan.Proxy.Pending, "no crash evidence");
        plan.Observe(s, true, true, true, true);
        Check(plan.Campus.Pending && plan.Proxy.Pending && !RecoveryPlan.ProxyReady(s), "arm both");
        var retry = plan.Campus;
        Check(!retry.Take(114999,true,false) && !retry.Take(115000,false,false) && !retry.Take(115000,true,true),
            "grace, cable and busy");
        Check(retry.Take(115000,true,false) && !retry.Take(115000,true,false) && !retry.Take(159999,true,false) &&
            retry.Take(160000,true,false) && !retry.Take(279999,true,false) && retry.Take(280000,true,false), "15/45/120");
        Check(!retry.Take(310000,true,false) && retry.Exhausted && retry.Attempts == 3, "circuit breaker");
        retry.Reset(); retry.Start(320000);
        Check(retry.Exhausted && !retry.Take(400000,true,false), "new PID cannot clear rolling limit");
        retry.Reset(); retry.Start(900000);
        Check(!retry.Exhausted && retry.Take(915000,true,false), "rolling budget expires");
        Check(LauncherSignal.Key("fixture", 21, 2000) != LauncherSignal.Key("fixture", 21, 2001) &&
            LauncherSignal.Key("fixture", 21, 2000) != LauncherSignal.Key("fixture", 22, 2000), "PID and creation binding");
        s.Authentication = Auth.Accepted;
        plan.Observe(s, true, true, false, false);
        Check(!plan.Campus.Exhausted && RecoveryPlan.ProxyReady(s), "campus before proxy");
        s.Web = new Probe(Result.Failed);
        Check(!RecoveryPlan.ProxyReady(s), "no proxy on failed connectivity");
        s.Wake = s.Now;
        Check(!plan.Observe(s,true,true,true,true) && !plan.Proxy.Pending, "sleep barrier");
        plan.Clear();
        Check(!plan.Campus.Pending && !plan.Proxy.Pending, "pause");
        var demo = new Panel(Mode.Demo);
        demo.Press('V'); demo.Press('P'); demo.Painted(80,25);
        Check(demo.Press('Y') == Command.None, "demo cannot run proxy task");
        var live = new Panel(Mode.Live);
        live.Press('V'); live.Press('P', 100, 0);
        Check(live.Press('Y', 150, 0) == Command.None, "queued proxy confirm");
        live.Press('P', 200, 0); live.Painted(80,25);
        Check(live.Press('Y', 250, 0) == Command.Proxy, "distinct proxy request");
        Console.WriteLine("PASS: V3.2 opt-ins, verified exit code, 15/45/120 retries, budget, wake, manual exit, proxy confirmation");
    }

    static void Views()
    {
        var s = Program.Example("ok");
        foreach (Mode mode in new[] { Mode.Live, Mode.Local, Mode.Demo })
        foreach (char key in "THES")
        {
            var p = new Panel(mode);
            p.Update(s); p.Press(key); p.Press('j'); p.Press('k');
            for (int w = 18; w <= 98; w += 4)
            for (int h = 2; h <= 28; ++h)
            {
                var rows = p.Render(w,h);
                Check(rows.Count <= h && rows.All(row => row.Sum(c => c < 128 || c >= '▁' && c <= '█' ? 1 : 2) <= w),
                    "new pages bounds " + key + " " + w + "x" + h);
            }
            if (key == 'E' && mode != Mode.Live) Check(p.Press('G') == Command.None, "no probe");
            if (key == 'T') Check((p.Press('X') == Command.Export) == (mode == Mode.Live), "export modes");
        }
        for (int i = 0; i < 1200; ++i) s.Log.Add(s.Time, EventCode.Wake);
        Check(s.Log.Events.Count == 1000, "bounded events");
        s.Devices.Items = Enumerable.Range(1,32).Select(i => new Device {
            Name = new string('板',80), Address = "10.99.0." + i, Last = "2026-11-28 08:30:15", Alias = new string('a',48) }).ToArray();
        using (var self = Process.GetCurrentProcess())
        using (var source = new TrayLink())
        using (var target = new TrayLink(source.Token, self.Id))
        {
            Check(source.Publish(new TrayFrame { Mode = Mode.Demo, Data = s, Page = Page.History, Selection = 1 }), "max frame");
            var copy = target.Read(Mode.Demo);
            Check(copy.Data.Log.Valid() && copy.Data.Log.Events.Count == 1000 && copy.Data.Devices.Items.Length == 32, "max frame read");
        }
        Console.WriteLine("PASS: 6804 new screen layouts, read-only actions, 30 days, 1000 events and 32 devices through tray link");
    }

    // Isolated child of a copy of Start-SCNUNET. Return a status value without
    // throwing, crashing, creating a network socket or executing a real task.
    internal static int Child(string path)
    {
        string folder = AppDomain.CurrentDomain.BaseDirectory;
        if (path != Path.Combine(folder, "empty.conf") || !Path.GetFileName(
            System.Reflection.Assembly.GetExecutingAssembly().Location).StartsWith("handoff-test-")) return 2;
        using (var self = Process.GetCurrentProcess())
        {
            File.WriteAllText(path + ".pid.tmp", self.Id.ToString());
            File.Move(path + ".pid.tmp", path + ".pid");
        }
        if (!SpinWait.SpinUntil(() => File.Exists(path + ".go"), 18000)) return 3;
        return unchecked((int)0xc0000409);
    }

    internal static void Handoff(string shell, string source)
    {
        string root = Directory.CreateDirectory(Folder()).FullName;
        string exe = Path.Combine(root, "handoff-test-" + Guid.NewGuid().ToString("N") + ".exe");
        string launcher = Path.Combine(root, "Start-SCNUNET.ps1");
        string config = Path.Combine(root, "empty.conf");
        File.WriteAllText(config, "");
        File.WriteAllText(Path.Combine(root, "SCNUNET.autoconnect"), "");
        File.Copy(System.Reflection.Assembly.GetExecutingAssembly().Location, exe);
        Check(!Connection.SupportsHandoff(root), "missing launcher preflight");
        File.Copy(source, launcher);
        Check(Connection.SupportsHandoff(root), "matching launcher preflight");
        var info = new ProcessStartInfo(shell, "-NoProfile -ExecutionPolicy Bypass -File \"" + launcher +
            "\" -MiniEapPath \"" + exe + "\" -ConfigPath \"" + config + "\" -PidFilePath \"" + config + ".dummy\"") {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using (var parent = Process.Start(info))
        using (var identity = WindowsIdentity.GetCurrent())
        try
        {
            Check(SpinWait.SpinUntil(() => File.Exists(config + ".pid"), 10000), "isolated child startup");
            using (var child = Process.GetProcessById(Int32.Parse(File.ReadAllText(config + ".pid"))))
            using (var watch = new ExitWatch())
            {
                string expected = LauncherSignal.Key(identity.User.Value, parent.Id, parent.StartTime.ToFileTimeUtc());
                long start = child.StartTime.ToFileTimeUtc();
                Check(LauncherSignal.Find(child.Id, start) == expected, "WMI parent identity");
                Check(LauncherSignal.Find(child.Id, start + 1) == null, "stale identity denied");
                using (var release = new EventWaitHandle(false, EventResetMode.AutoReset, expected))
                using (var map = MemoryMappedFile.CreateNew(@"Local\MiniEAP.Status.1." + child.Id + "." + start, 46))
                using (var view = map.CreateViewAccessor())
                {
                    view.Write(0, (Session.GetTickCount64() << 8) | (long)Auth.Accepted);
                    watch.Track(child.Id, start);
                    Check(watch.Pid == child.Id, "bound exit handle");
                    File.WriteAllText(config + ".go", "");
                    Check(child.WaitForExit(4000) && watch.Consume(0), "verified synthetic exit status");
                    release.Set();
                    Check(parent.WaitForExit(5000) && parent.ExitCode == unchecked((int)0xc0000409) && !release.WaitOne(0),
                        "exact launcher released, original code retained");
                }
            }
        }
        finally
        {
            File.WriteAllText(config + ".go", "");
            if (!parent.HasExited) { parent.StandardInput.Close(); parent.WaitForExit(5000); }
        }
        Console.WriteLine("PASS: " + Path.GetFileName(shell) + " mock crash, bound launcher handoff, no task or network");
    }

    internal static void Run()
    {
        Stats();
        Reports();
        Devices();
        RecoveryLogic();
        Views();
    }
}
