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
            Check(SpinWait.SpinUntil(() => slot.Poll(test, 5100, false).State != Result.Pending && count == 1,
                1000), "no duplicate worker");
        }
        Console.WriteLine("PASS: system TLS defaults, stalled probe, nonblocking timeout, repeated refresh");
    }

    static int Main(string[] args)
    {
        try
        {
            Controls();
            Display();
            WebDiagnostics();
            Timeout();
            Mapping(args[0]);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
