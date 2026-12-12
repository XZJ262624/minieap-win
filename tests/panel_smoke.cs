using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MiniEapPanel;
using Command = MiniEapPanel.Action;

static class PanelTests
{
    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("FAIL: " + label);
    }

    static void Mapping(string exe)
    {
        var info = new ProcessStartInfo(exe, "--panel") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using (var child = Process.Start(info))
        {
            try
            {
                foreach (var expected in new[] { Auth.Connecting, Auth.Accepted, Auth.Lost, Auth.Rejected, Auth.Unknown })
                {
                    string text;
                    do {
                        Task<string> line = child.StandardOutput.ReadLineAsync();
                        Check(line.Wait(15000) && line.Result != null, "waiting for " + expected);
                        text = line.Result;
                    } while (text != "PANEL_READY");
                    Session s = Session.Read(child);
                    Check(s.State == expected && s.Stamp > 0, "expected " + expected + " got " + s.State);
                    Check(s.Adapter == new Guid("00000000-0000-0000-0000-000000000001"), "interface GUID");
                    Check(s.Effective(0, 0) == expected && s.Effective(s.Stamp, 0) == Auth.Stale &&
                        s.Effective(0, s.Stamp + 1) == Auth.Stale, "wake and disconnect barrier");
                    var panel = new Panel(Mode.Live);
                    Check(panel.Press('q') == Command.Quit && Session.Read(child).State == expected,
                        "closing the panel must not stop the client");
                    child.StandardInput.WriteLine();
                }
                Check(child.WaitForExit(5000) && child.ExitCode == 0, "offline packet test exited");
                Check(Session.Read(child).State != Auth.Accepted, "no old success after exit");
            }
            finally { if (!child.HasExited) child.Kill(); }
        }
        Console.WriteLine("PASS: offline EAP -> native x64 mapping -> panel, identity, success, lost, rejected, deferred, exit");
    }

    static void Controls()
    {
        string action = @"-NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""C:\Test Dir\Open-SCNUNET.ps1"" -LauncherPath ""C:\Test Dir\Start-SCNUNET.ps1""";
        Check(Connection.LauncherFolder(action) == @"C:\Test Dir", "ordinary launcher");
        Check(Connection.LauncherFolder(action + " -Resume") == null &&
            Connection.LauncherFolder(action.Replace(@"Dir\Start", @"Other\Start")) == null, "reject resume / foreign script");

        foreach (Mode mode in new[] { Mode.Local, Mode.Demo })
        {
            var view = new Panel(mode);
            Check(view.Press('C') == Command.None && view.Press('Y') == Command.None, "read-only");
        }
        var p = new Panel(Mode.Live);
        Check(p.Press('y') == Command.None && p.Press('r') == Command.Refresh, "no implied consent");
        p.Press('C');
        Check(p.Press('Y') == Command.None, "queued CY must not bypass prompt");
        p.Press('C');
        p.Painted(18, 30);
        Check(p.Press('Y') == Command.None, "unreadable prompt");
        p.Press('C', 8000, 100);
        p.Painted(72, 24);
        Check(p.Press('Y', 12000, 10500) == Command.None, "wake cancels Y before next update");
        p.Press('C', 8000, 100);
        p.Painted(72, 24);
        Check(p.Press('Y', 23000, 100) == Command.None, "confirmation timeout");
        foreach (char other in new[] { 'n', '\r', ' ', 'C', 'D' })
        {
            Check(p.Press('c') == Command.None && p.Render(72,24)[1].Contains("直接认证"), "warning");
            p.Painted(72,24);
            Check(p.Press(other) == Command.None && p.Press('y') == Command.None, "cancel");
        }
        p.Update(new Sample { Entry = Connection.Automatic });
        p.Press('C');
        Check(p.Render(72,24)[1].Contains("已开启自动认证"), "installed marker");
        p.Painted(72,24);
        Check(p.Press('y') == Command.Connect, "explicit confirm");
        p.Press('C');
        Check(p.Press('Y') == Command.None, "coalesce requests");
        p.Opened("模拟完成");
        p.Update(new Sample { Link = false });
        Check(p.Render(72,24)[1].Contains("检查网线"), "fault supersedes transient notice");
        p.Press('C');
        Check(p.Press('q') == Command.Quit, "quit during confirmation");
        Console.WriteLine("PASS: ordinary task only, read-only modes, separate confirmation, coalescing, Q");
    }

    static void Display()
    {
        Check(Session.WakeTime() >= 0 && Session.WakeTime() <= Session.GetTickCount64(), "wake clock");
        using (var self = Process.GetCurrentProcess()) Check(Session.Read(self).State == Auth.Unknown, "legacy client");
        var monitor = new MiniEapPanel.Monitor(true);
        var auth = new Session { Adapter = Guid.NewGuid(), State = Auth.Accepted, Stamp = 5 };
        Check(monitor.Observe(auth, 10, 1, true) == Auth.Accepted && monitor.Observe(auth, 20, 1, null) == Auth.Stale &&
            monitor.Observe(auth, 30, 1, true) == Auth.Stale, "adapter disappearance invalidates old success");
        auth.Stamp = 35;
        Check(monitor.Observe(auth, 40, 1, true) == Auth.Accepted, "new exchange after reconnect");
        var p = new Panel(Mode.Live);
        var now = new Sample { Authentication = Auth.Unknown, Link = true, Adapter = "A\x1b[31m",
            Gateway = new Probe(Result.Timeout), Web = new Probe(Result.Ok) };
        p.Update(now);
        var text = String.Join("\n", p.Render(72,24));
        Check(text.Contains("运行中，认证状态未知") && text.Contains("系统网络可用") &&
            !text.Contains("已认证") && !text.Contains("\x1b"), "separate system path, safe output");
        now = new Sample { Authentication = Auth.Accepted, AuthStamp = 10, Link = true,
            Gateway = new Probe(Result.Timeout), Web = new Probe(Result.Ok), Dns = new Probe(Result.Ok) };
        p.Update(now);
        Check(p.Render(72,24)[1].Contains("复查") && !p.Render(72,24)[1].Contains("掉线"), "ping is inconclusive");
        p.Update(new Sample { Authentication = Auth.Stale, Link = true, Wake = 20 });
        text = String.Join("\n", p.Render(72,24));
        Check(text.Contains("睡眠恢复") && text.Contains("待复查"), "sleep");
        p.Update(new Sample { Authentication = Auth.Accepted, Dns = new Probe(Result.Timeout), Wake = 20 });
        Check(p.Render(72,24)[1].Contains("域名解析超时"), "DNS failure");
        p.Update(new Sample { Authentication = Auth.Accepted, Dns = new Probe(Result.Ok), Wake = 20 });
        Check(String.Join("\n", p.Render(72,24)).Contains("域名解析恢复"), "recovery");
        p.Press('D');
        Check(String.Join("\n", p.Render(72,24)).Contains("系统选路"), "diagnostic");
        for (int width = 15; width < 105; ++width)
            for (int height = 2; height <= 25; ++height)
            {
                var lines = p.Render(width, height);
                Check(lines.Count <= height && lines.All(line => line.Sum(c => c < 128 ? 1 : 2) <= width),
                    "terminal bounds");
            }
        Check(!String.Join("\n", p.Render(45,24)).Contains("下载"), "compact mode");
        Console.WriteLine("PASS: no mapping, stale timestamps, diagnostics, recovery events, control characters and 2160 layouts");
    }

    static void WebDiagnostics()
    {
        // Request construction only. Never connect to the public site in this suite.
        var request = Probe.CreateRequest();
        Check(request.Method == "HEAD" && request.RequestUri.Scheme == "https" &&
            request.UserAgent.StartsWith("MiniEAP-NetworkPanel/") && !request.AllowAutoRedirect &&
            request.Proxy == null, "identified direct HTTPS request");
        var p = new Panel(Mode.Live);
        p.Press('D');
        var s = new Sample { Authentication = Auth.Unknown, Link = true, Dns = new Probe(Result.Ok) };
        foreach (int code in new[] { 403, 405, 429, 503, 200, 302 })
        {
            s.Web = Probe.HttpResult(code, 85);
            p.Update(s);
            string text = String.Join("\n", p.Render(72, 24));
            Check(text.Contains("HTTP " + code) && text.Contains("85 ms") && text.Contains("认证状态未知") &&
                !text.Contains("已认证"), "site response must not establish authentication");
            Check((code < 400) == text.Contains("系统网络可用") &&
                (code >= 400) == text.Contains("站点返回 HTTP"), "distinguish site result from general connectivity");
        }
        foreach (var status in new[] { WebExceptionStatus.Timeout, WebExceptionStatus.NameResolutionFailure,
            WebExceptionStatus.ConnectFailure, WebExceptionStatus.SecureChannelFailure, WebExceptionStatus.TrustFailure })
        {
            s.Web = Probe.WebFailure(status);
            p.Update(s);
            string hint = p.Render(72, 24)[1];
            Check(!hint.Contains("系统网络可用") && !hint.Contains("HTTP ") &&
                hint.Contains(status == WebExceptionStatus.Timeout ? "超时" :
                    status == WebExceptionStatus.TrustFailure ? "证书" :
                    status == WebExceptionStatus.SecureChannelFailure ? "TLS" :
                    status == WebExceptionStatus.ConnectFailure ? "连接站点" : "站点解析"), "transport: " + status);
        }
        Console.WriteLine("PASS: identified HEAD, HTTP 200/302/403/405/429/503, timeout, DNS, connection and TLS errors");
    }

    static void Connections()
    {
        Func<int,int> never = port => { throw new Exception("unexpected lookup"); };
        var ids = new[] { 42 };
        Check(ProxyInfo.Classify(new int[0], true, false, "localhost:3128", never).State == ProxyState.Absent,
            "other proxy without PopCat");
        Check(ProxyInfo.Classify(ids, false, false, "localhost:3128", never).State == ProxyState.Disabled &&
            ProxyInfo.Classify(ids, true, true, "localhost:3128", never).State == ProxyState.Automatic, "no PAC");
        foreach (string host in new[] { "192.0.2.1:80", "user@localhost:80", "http=localhost:80", "localhost:70000",
            "localhost:0", "https=127.0.0.1:443;https=127.0.0.1:80", "localhost:3128/test" })
            Check(ProxyInfo.Classify(ids, true, false, host, never).State == ProxyState.Other, "unsupported proxy");
        string setting = "http=localhost:8080;https=127.0.0.1:3128";
        Check(ProxyInfo.Classify(ids, true, false, setting, p => 0).State == ProxyState.NoListener &&
            ProxyInfo.Classify(ids, true, false, setting, p => 43).State == ProxyState.Other, "ownership");
        ProxyInfo owned = ProxyInfo.Classify(ids, true, false, setting, p => 42);
        Check(owned.State == ProxyState.Owned && owned.Port == 3128, "owned local HTTPS proxy");
        var request = Probe.CreateRequest(Probe.Site, owned.Port);
        Check(request.Proxy.GetProxy(request.RequestUri).Host == "127.0.0.1" &&
            request.Proxy.GetProxy(request.RequestUri).Port == 3128 && request.Proxy.Credentials == null &&
            !request.UseDefaultCredentials && !request.AllowAutoRedirect, "no automatic credentials or redirection");
        var s = new Sample { Proxy = owned, Authentication = Auth.Unknown, Web = Probe.HttpResult(200, 87),
            Dns = new Probe(Result.Ok), ViaProxy = Probe.HttpResult(407, 53) };
        s.Primary = s.Web;
        var panel = new Panel(Mode.Local);
        panel.Update(s);
        Check(panel.Render(72,24)[1].Contains("身份验证"), "proxy auth classification");
        s.ViaProxy = Probe.WebFailure(WebExceptionStatus.ConnectFailure);
        Check(!panel.Render(72,24)[1].Contains("代理请求异常"), "no cross-round alert");
        s.SameRound = true;
        Check(panel.Render(72,24)[1].Contains("代理请求异常"), "proxy failure while direct succeeds");
        Check(panel.Press('V') == Command.None && String.Join("\n",panel.Render(72,24)).Contains("代理诊断"), "V view");
        Check(Sharing.FromPair(null, null, null, null).State == SharingState.Off &&
            Sharing.FromPair(null, "LAN", null, true).State == SharingState.Incomplete, "missing shared pair");
        s.Share = Sharing.FromPair("WAN","LAN", true,false);
        Check(panel.Press('L') == Command.None && String.Join("\n",panel.Render(72,24)).Contains("下行断开"), "L view");
        s.Share = Sharing.Restricted("LAN", true);
        string scope = String.Join("\n",panel.Render(72,24));
        Check(scope.Contains("候选下行") && scope.Contains("待核实") && !scope.Contains("共享已开启") &&
            Sharing.Restricted(null, null).State == SharingState.ServiceOnly, "scope is evidence, not proof of ICS");
        Check(panel.Press((char)27) == Command.None && String.Join("\n",panel.Render(72,24)).Contains("网络质量"), "Esc home");
        Console.WriteLine("PASS: proxy process / endpoint ownership, no PAC, loopback restrictions, 407, ICS pair, V/L/Esc");
    }

    static void SimulatedProbes()
    {
        var bad = Probe.HttpResult(403, 85);
        var good = Probe.HttpResult(200, 61);
        var pending = new Probe(Result.Pending);
        Check(Checks.Combine(bad, good) == good && Checks.Combine(good, bad) == good &&
            Checks.Combine(bad, pending).State == Result.Pending &&
            Checks.Combine(bad, new Probe(Result.Timeout)) == bad, "site independence");
        var checks = new Checks();
        var slot = new Probe.Slot();
        slot.Poll(() => good, 0, false, 3000);
        Check(SpinWait.SpinUntil(() => slot.Finished, 1000) &&
            slot.Poll(() => bad, 3000, false, 3000) == good, "deliver a completed round before replacement");
        int calls = 0, proxy = 0;
        Func<Probe> direct = () => { Interlocked.Increment(ref calls); return good; };
        Func<string,int,Probe> web = (site, port) => {
            if (port != 0) { Interlocked.Increment(ref proxy); return bad; }
            Interlocked.Increment(ref calls);
            return site == Probe.Site ? bad : good;
        };
        var s = new Sample { Now = 300, Proxy = new ProxyInfo { Pid = 12, State = ProxyState.Owned, Port = 3128 } };
        checks.Poll(s, true, true, IPAddress.Loopback, direct, ip => direct(), web);
        Check(s.Web.State == Result.Disabled && s.ViaProxy.State == Result.Disabled && calls == 0 && proxy == 0, "local no probes");
        Check(SpinWait.SpinUntil(() => {
            checks.Poll(s, false, false, IPAddress.Loopback, direct, ip => direct(), web);
            return s.Web == good && s.Primary == bad && s.ViaProxy == bad && s.Dns == good && s.Echoes == 1;
        }, 2000), "mock gateway/DNS/dual HTTPS/explicit proxy");
        Check(calls == 4 && proxy == 1, "single round only");
        var next = new Sample { Now = 700, Proxy = new ProxyInfo { State = ProxyState.Other } };
        checks.Poll(next, false, false, IPAddress.Loopback, direct, ip => direct(), web);
        Check(next.ViaProxy.State == Result.Disabled && next.Echoes == 1 && proxy == 1, "proxy change and echo dedup");
        Console.WriteLine("PASS: read-only gate, parallel probes with fake transports, 403 fallback, no proxy fallback");
    }

    static void Metrics()
    {
        var q = new QualityWindow();
        var s = new Sample { Link = true, Time = new DateTime(2026, 12, 12, 23, 59, 56) };
        foreach (int rtt in new[] { 2, 7, -1, 8, 11 })
        {
            s.Gateway = new Probe(rtt < 0 ? Result.Timeout : Result.Ok, rtt);
            q.Observe(s); q.Observe(s);
        }
        Check(s.Echoes == 5 && s.LostEchoes == 1 && s.Jitter == 4, "loss denominator, avoid gaps");
        for (int i = 0; i < 21; i++) { s.Gateway = new Probe(Result.Ok, 7); q.Observe(s); }
        Check(s.Echoes == 20 && s.LostEchoes == 0 && s.Jitter == 0, "rolling window");
        var m = new TrafficMeter();
        m.Observe(s, "A", 1000, 10000, 2000);
        m.Observe(s, "A", 3000, 14000, 3000);
        Check(s.Down == 2000 && s.Up == 500 && s.TodayIn == 4000 && s.TotalOut == 1000, "byte rates");
        m.Observe(s, "A", 4000, 0, 0);
        Check(s.History.Length == 0 && s.TotalIn == 4000, "counter rolled over");
        s.Time = s.Time.AddSeconds(6);
        m.Observe(s, "A", 5000, 50000, 5000);
        Check(s.TodayIn == 0 && s.TotalIn == 4000, "midnight boundary");
        m.Observe(s, "B", 6000, 90000, 6000);
        s.Wake = 6500;
        m.Observe(s, "B", 7000, 100000, 8000);
        m.Observe(s, "B", 14000, 104000, 9000);
        Check(s.TotalIn == 4000 && s.TodayOut == 0, "no cross-adapter or wake spikes");
        for (int i = 1; i <= 50; i++) m.Observe(s, "B", 14000 + i * 1000, 104000 + i, 9000 + i);
        Check(s.History.Length == 40 && s.TotalIn == 4050 && s.TodayIn == 50, "bounded graph");
        s.Now = 90000001; s.AuthStamp = 1; s.Authentication = Auth.Accepted;
        Check(TrafficMeter.AuthAge(s) == "25:00:00", "age exceeds a day");
        s.Authentication = Auth.Stale;
        Check(TrafficMeter.AuthAge(s) == "--", "stale age hidden");
        var panel = new Panel(Mode.Demo);
        panel.Update(s);
        Check(String.Join("\n", panel.Render(72,24)).Contains("█"), "chart blocks");
        foreach (char key in new[] { ' ', 'V', 'L', 'D' })
        {
            panel.Press(key);
            for (int width = 18; width < 105; width++)
                for (int height = 3; height <= 26; height++)
                {
                    var lines = panel.Render(width,height);
                    Check(lines.Count <= height && lines.All(row => row.Sum(c => c < 128 || (c >= '▁' && c <= '█') ? 1 : 2) <= width),
                        "V2 bounds");
                }
        }
        Console.WriteLine("PASS: 20 echo jitter/loss, 40 rate samples, midnight/wake/reset, auth duration, four responsive views");
    }

    static void Daily()
    {
        var folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "counts-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "traffic-v2.txt");
        var time = new DateTime(2026, 12, 13, 1, 0, 0);
        using (var first = new DailyUsage(folder))
        {
            var a = new Sample { Time = time, Now = 1, TodayIn = 100, TodayOut = 50 };
            first.Apply(a);
            Check(a.DailySaved, "first traffic writer");
            using (var other = new DailyUsage(folder))
            {
                var second = new Sample { Time = time, Now = 2, TodayIn = 125 };
                other.Apply(second);
                Check(!second.DailySaved, "second panel does not persist duplicate totals");
            }
            first.Apply(new Sample { Time = time, Now = 5, TodayIn = 120, TodayOut = 55 });
        }
        Check(File.ReadAllText(path) == "20261213 120 55", "only date and aggregate counts stored on normal exit");
        using (var reopened = new DailyUsage(folder))
        {
            var b = new Sample { Time = time, Now = 50, TodayIn = 30, TodayOut = 10 };
            reopened.Apply(b);
            Check(b.TodayIn == 150 && b.TodayOut == 65, "resume daily totals");
            var c = new Sample { Time = time.AddDays(1), Now = 100, TodayIn = 1, TodayOut = 2 };
            reopened.Apply(c);
            Check(c.TodayIn == 1 && c.TodayOut == 2, "new calendar day");
        }
        File.WriteAllText(path, "bad counters");
        using (var broken = new DailyUsage(folder))
        {
            var sample = new Sample { Time = time, Now = 1 };
            broken.Apply(sample);
            Check(!sample.DailySaved, "malformed data uses memory only");
        }
        Check(File.ReadAllText(path) == "bad counters", "preserve unrecognized data");
        Console.WriteLine("PASS: local daily traffic, exit flush, reopen, single writer, rollover, invalid file");
    }

    static void Timeout()
    {
        Check(System.Net.ServicePointManager.SecurityProtocol == System.Net.SecurityProtocolType.SystemDefault,
            "HTTPS must use the OS protocol defaults");
        using (var release = new ManualResetEventSlim())
        {
            int count = 0;
            var slot = new Probe.Slot();
            Func<Probe> test = () => {
                Interlocked.Increment(ref count);
                release.Wait(5000);
                return new Probe(Result.Ok, 2);
            };
            Check(slot.Poll(test, 0, false).State == Result.Pending, "nonblocking");
            Check(slot.Poll(test, 5000, true).State == Result.Timeout, "deadline");
            Check(new Panel(Mode.Live).Press('q') == Command.Quit, "quit during timeout");
            release.Set();
            Check(SpinWait.SpinUntil(() => slot.Finished, 1000) && count == 1 &&
                slot.Poll(test, 5100, false).State == Result.Timeout, "reject late success and duplicate worker");
        }
        Console.WriteLine("PASS: system TLS defaults, stalled probe, nonblocking timeout, repeated refresh");
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if (args[0] == "--tray-host") return TrayTests.Host();
            if (args[0] == "--tray-tests") { TrayTests.Run(); return 0; }
            if (args[0] == "--panel33") { Panel33Tests.Run(); return 0; }
            if (args[0] == "--handoff") { Panel33Tests.Handoff(args[1], args[2]); return 0; }
            if (args[0] == "--conf-file" && args.Length == 4) return Panel33Tests.Child(args[1]);
            Controls();
            Display();
            WebDiagnostics();
            Connections();
            SimulatedProbes();
            Metrics();
            Daily();
            Timeout();
            Mapping(args[0]);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
