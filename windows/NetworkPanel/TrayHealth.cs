using System;

namespace MiniEapPanel
{
    enum Light { Waiting, Good, Attention, Disconnected }

    sealed class TrayHealth
    {
        internal readonly Light Color;
        internal readonly string Text;

        TrayHealth(Light color, string text) { Color = color; Text = text; }

        internal static bool Error(Probe probe)
        {
            return probe != null && (probe.State == Result.Timeout || probe.State == Result.Failed);
        }

        internal static bool Compared(Sample s)
        {
            return s.Proxy.State == ProxyState.Owned && s.SameRound &&
                s.Primary != null && s.Primary.State == Result.Ok;
        }

        internal static TrayHealth Evaluate(Sample s)
        {
            if (s == null) return new TrayHealth(Light.Waiting, "正在读取状态");
            if (s.Matched && s.Link == false) return new TrayHealth(Light.Disconnected, "认证网卡链路断开");
            if (s.Authentication == Auth.Lost || s.Authentication == Auth.Rejected)
                return new TrayHealth(Light.Disconnected, s.Authentication == Auth.Lost ? "校园网认证失效" : "校园网认证失败");
            if (s.Authentication == Auth.Off) return new TrayHealth(Light.Waiting, "当前会话未发现 MiniEAP");
            if (s.Authentication == Auth.Connecting) return new TrayHealth(Light.Waiting, "正在认证");
            if (s.Authentication != Auth.Accepted || s.Wake < 0)
                return new TrayHealth(Light.Waiting, "认证状态待确认");
            if (s.Web.State == Result.Disabled) return new TrayHealth(Light.Waiting, "已认证，未检测外网");
            if (s.Web.State == Result.Pending) return new TrayHealth(Light.Waiting, "已认证，正在检测外网");
            if (s.Web.State != Result.Ok) return new TrayHealth(Light.Attention, "已认证，外网探测异常");
            if (s.Proxy.State == ProxyState.NoListener) return new TrayHealth(Light.Attention, "本机代理端口未监听");
            if (Compared(s) && (Error(s.ViaProxy) || s.ViaProxy.State == Result.SiteReply))
                return new TrayHealth(Light.Attention, "外网可用，PopCat 请求异常");
            if (s.Share.State == SharingState.Enabled && (s.Share.Upstream == false || s.Share.Downstream == false))
                return new TrayHealth(Light.Attention, "网络共享链路断开");
            if (Error(s.Primary) || Error(s.Secondary) || s.Secondary.State == Result.SiteReply ||
                (s.Primary != null && s.Primary.State == Result.SiteReply))
                return new TrayHealth(Light.Attention, "外网可用，单站探测异常");
            if (Error(s.Dns)) return new TrayHealth(Light.Attention, "外网可用，DNS 探测异常");
            if (s.Echoes >= 10 && s.LostEchoes * 5 >= s.Echoes)
                return new TrayHealth(Light.Attention, "网关探测丢包较多");
            return new TrayHealth(Light.Good, "校园网已认证，外网可用");
        }
    }

    sealed class Notice
    {
        internal readonly string Text;
        internal readonly bool Recovered;
        internal readonly Page Page;
        internal Notice(string text, bool recovered, Page page)
        {
            Text = text; Recovered = recovered; Page = page;
        }
    }

    // Count completed probes, not timer ticks. Inconclusive evidence cannot
    // close an incident, and a cached success cannot clear a later failure.
    sealed class Incident
    {
        readonly int threshold;
        readonly Page page;
        long first, second, quietUntil;
        int failures;
        bool reported;

        internal Incident(int count, Page target) { threshold = count; page = target; }

        internal void Clear()
        {
            first = second = failures = 0;
            quietUntil = 0;
            reported = false;
        }

        internal Notice Observe(long now, bool bad, bool good, long a, long b, string problem, string recovery)
        {
            if (!bad && !good) { failures = 0; return null; }
            if (good)
            {
                failures = 0;
                if (!reported || (a <= first && b <= second)) return null;
                reported = false;
                quietUntil = now + 60000;
                return new Notice(recovery, true, page);
            }
            if (reported || a <= first || b <= second) return null;
            first = a; second = b;
            if (++failures < threshold || now < quietUntil) return null;
            reported = true;
            return new Notice(problem, false, page);
        }
    }

    sealed class Alerts
    {
        readonly Incident auth = new Incident(3, Page.Diagnostics);
        readonly Incident web = new Incident(2, Page.Diagnostics);
        readonly Incident proxy = new Incident(2, Page.Proxy);
        long wake = -1, generation = -1, since, lastFailure;
        int listener, port;
        bool wasOnline;

        internal void Clear()
        {
            auth.Clear(); web.Clear(); proxy.Clear();
            wake = generation = -1;
            lastFailure = 0;
            wasOnline = false;
        }

        internal Notice Observe(Sample s)
        {
            if (s.Wake < 0 || s.Now == 0) { Clear(); return null; }
            if (wake != s.Wake)
            {
                Clear();
                wake = s.Wake;
                since = s.Now;
            }
            if (generation != s.Generation)
            {
                web.Clear(); proxy.Clear();
                generation = s.Generation;
            }
            if (listener != s.Proxy.Pid || port != s.Proxy.Port || s.Proxy.State != ProxyState.Owned)
            {
                proxy.Clear();
                listener = s.Proxy.Pid; port = s.Proxy.Port;
            }
            bool accepted = s.Authentication == Auth.Accepted && s.AuthStamp > Math.Max(wake, lastFailure) && s.Link != false;
            if (accepted) wasOnline = true;
            // Let the login task and wake handler finish before warning.
            if (s.Now - since < 15000 || s.Now - wake < 30000) return null;
            bool stopped = wasOnline && s.Authentication == Auth.Off;
            bool unplugged = wasOnline && s.Matched && s.Link == false;
            bool failed = s.Authentication == Auth.Rejected || s.Authentication == Auth.Lost;
            if (failed || stopped || unplugged) lastFailure = s.Now;
            Notice alert = auth.Observe(s.Now, failed || stopped || unplugged, accepted, s.Now, s.Now,
                unplugged ? "认证网卡链路已断开，请检查网线和网口。" :
                stopped ? "已认证的 MiniEAP 进程已退出，请查看校园网连接。" : "校园网认证失败或失效，请查看原连接窗口。",
                "MiniEAP 已报告新的校园网认证成功事件。");
            if (alert != null || !accepted) return alert;

            // Only two transport failures constitute a failed round. A 403 is
            // a reply from a site, and says nothing about campus authentication.
            bool both = TrayHealth.Error(s.Primary) && TrayHealth.Error(s.Secondary);
            if (s.Primary == null) return null;
            bool ok = s.Primary.State == Result.Ok || s.Secondary.State == Result.Ok;
            if (ok || (s.Primary.State != Result.Pending && s.Secondary.State != Result.Pending))
            {
                alert = web.Observe(s.Now, both, ok,
                    ok && s.Primary.State != Result.Ok ? 0 : s.PrimaryRound,
                    ok && s.Secondary.State != Result.Ok ? 0 : s.SecondaryRound,
                    "两个外网站点连续两轮请求失败，请查看网络诊断。", "外网请求已恢复，至少一个站点响应正常。");
                if (alert != null) return alert;
            }
            if (!s.SameRound || port <= 0 || listener <= 0 || s.Proxy.State != ProxyState.Owned ||
                s.Primary.State == Result.Pending || s.ViaProxy.State == Result.Pending) return null;
            bool compared = TrayHealth.Compared(s);
            return proxy.Observe(s.Now, compared && TrayHealth.Error(s.ViaProxy), compared && s.ViaProxy.State == Result.Ok,
                s.PrimaryRound, s.PrimaryRound,
                "同站点直连成功，PopCat 代理连续两轮请求失败。", "PopCat 代理请求已恢复。");
        }
    }
}
