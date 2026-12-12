using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;

namespace MiniEapPanel
{
    enum Mode { Live, Local, Demo }
    enum Action { None, Refresh, Connect, Quit, Proxy, Export, CopyAddress, CopySsh, Measure }
    enum Page { Home, Diagnostics, Proxy, Sharing, Statistics, History, Devices, Settings }

    sealed partial class Panel
    {
        readonly Mode mode;
        readonly List<string> events = new List<string>();
        Sample current;
        Result lastWeb, lastDns, lastProxy;
        Page page;
        bool confirm, confirmedPromptVisible, opening;
        bool proxyConfirm;
        int cursor;
        long confirmAt, confirmWake;
        string notice;
        long noticeUntil;

        readonly bool attached;
        public Panel(Mode mode, bool attached = false) { this.mode = mode; this.attached = attached; }
        public bool Warning { get; private set; }

        internal void SelectPage(Page target)
        {
            confirm = confirmedPromptVisible = false;
            notice = null;
            cursor = 0;
            page = target;
        }

        internal string[] Recent { get { return events.ToArray(); } }
        internal void ImportEvents(string[] recent)
        {
            events.Clear();
            events.AddRange(recent);
        }

        static string AuthText(Auth state)
        {
            switch (state)
            {
                case Auth.Off: return "未运行";
                case Auth.Connecting: return "认证中";
                case Auth.Accepted: return "已认证";
                case Auth.Rejected: return "认证失败";
                case Auth.Lost: return "认证已失效";
                case Auth.Stale: return "待复查";
                case Auth.Unknown: return "运行中，认证状态未知";
                default: return "暂时无法读取";
            }
        }

        static bool Failed(Result state) { return state == Result.Failed || state == Result.Timeout || state == Result.SiteReply; }

        static string WebErrorText(WebExceptionStatus? error)
        {
            switch (error)
            {
                case WebExceptionStatus.TrustFailure: return "证书验证失败";
                case WebExceptionStatus.SecureChannelFailure: return "TLS 握手失败";
                case WebExceptionStatus.NameResolutionFailure: return "站点解析失败";
                case WebExceptionStatus.ConnectFailure: return "连接站点失败";
                default: return "站点探测失败";
            }
        }

        static string Status(Probe p, bool web = false)
        {
            switch (p.State)
            {
                case Result.Ok: return web ? "系统网络可用" : p.Ms + " ms";
                case Result.Timeout: return "超时";
                case Result.SiteReply: return "站点返回 HTTP " + p.HttpCode;
                case Result.Failed: return web ? WebErrorText(p.WebError) : "检测失败";
                case Result.Disabled: return "未检测";
                case Result.Missing: return "暂无目标";
                default: return "检测中";
            }
        }

        static string Rate(double bytes)
        {
            if (bytes < 0) return "--";
            if (bytes >= 1048576) return (bytes / 1048576).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s";
            if (bytes >= 1024) return (bytes / 1024).ToString("0", CultureInfo.InvariantCulture) + " KB/s";
            return ((long)bytes) + " B/s";
        }

        void Record(DateTime time, string text)
        {
            if (events.Count == 3) events.RemoveAt(0);
            events.Add(time.ToString("HH:mm:ss") + "  " + text);
        }

        void Change(Sample s, string name, Probe probe, Probe previous, ref Result last)
        {
            Result next = probe.State;
            if (next == Result.Pending) return;
            if (next == Result.SiteReply)
            {
                if (next != last || previous == null || previous.HttpCode != probe.HttpCode)
                    Record(s.Time, name + "  HTTP " + probe.HttpCode);
            }
            else if (Failed(next) && next != last) Record(s.Time, name + (next == Result.Timeout ? "超时" : "失败"));
            if (Failed(last) && next == Result.Ok) Record(s.Time, name + "恢复正常");
            last = next;
        }

        public void Update(Sample s)
        {
            if (confirm && (s.Wake != confirmWake || s.Now - confirmAt >= 15000))
            {
                confirm = false;
                Notify("确认已过期，请重新按 C");
            }
            if (current == null) Record(s.Time, "面板已打开");
            else
            {
                if (current.Authentication != s.Authentication || current.Link != s.Link ||
                    current.Wake != s.Wake || (Failed(s.Dns.State) && !Failed(current.Dns.State)) ||
                    (Failed(s.Web.State) && !Failed(current.Web.State))) notice = null;
                if (s.Wake > 0 && current.Wake >= 0 && s.Wake > current.Wake)
                {
                    Record(s.Time, "睡眠恢复，重新检查");
                    lastWeb = lastDns = lastProxy = Result.Pending;
                }
                if (current.Proxy.State != s.Proxy.State)
                    Record(s.Time, "PopCat  " + ProxyText(s));
                if (current.Share.State != SharingState.Checking &&
                    (current.Share.State != s.Share.State || current.Share.Downstream != s.Share.Downstream))
                    Record(s.Time, "网络共享  " + ShareText(s.Share));
                if (s.Link.HasValue && current.Link != s.Link)
                    Record(s.Time, s.Link.Value ? "有线链路已连接" : "有线链路已断开");
                if (current.Authentication != s.Authentication)
                    Record(s.Time, "校园网  " + AuthText(s.Authentication));
            }
            Change(s, "域名解析", s.Dns, null, ref lastDns);
            Change(s, "HTTPS 探测", s.Web, current == null ? null : current.Web, ref lastWeb);
            Change(s, "代理探测", s.ViaProxy, current == null ? null : current.ViaProxy, ref lastProxy);
            current = s;
        }

        void Notify(string message)
        {
            notice = message;
            noticeUntil = Session.GetTickCount64() + 4000;
        }

        public void Painted(int width, int height)
        {
            confirmedPromptVisible = confirm && width >= 24 && height > 5;
        }

        public Action Press(char key)
        {
            return Press(key, Session.GetTickCount64(), confirm || "CP".Contains(Char.ToUpperInvariant(key).ToString()) ? Session.WakeTime() : 0);
        }

        internal Action Press(char key, long now, long wake)
        {
            key = Char.ToUpperInvariant(key);
            if (key == 'Q') return Action.Quit;
            notice = null;
            if (confirm)
            {
                confirm = false;
                // Pasted or queued "CY" must not acknowledge a prompt nobody has seen.
                if (key == 'Y' && confirmedPromptVisible && now >= confirmAt && now - confirmAt < 15000 &&
                    wake >= 0 && wake == confirmWake)
                {
                    opening = true;
                    return proxyConfirm ? Action.Proxy : Action.Connect;
                }
                Notify("已取消打开连接窗口");
            }
            else if (PageKey(key) != Page.Home) SelectPage(page == PageKey(key) ? Page.Home : PageKey(key));
            else if (key == 27) SelectPage(Page.Home);
            else if (key == 'R') return Action.Refresh;
            else if (key == 'C' || (key == 'P' && page == Page.Proxy))
            {
                if (mode != Mode.Live) Notify("只读模式，未调用连接任务");
                else if (!opening)
                {
                    proxyConfirm = key == 'P';
                    confirmAt = now;
                    confirmWake = wake;
                    confirm = true;
                    confirmedPromptVisible = false;
                }
            }
            else if (key == 'J' || key == 'K') Move(key == 'J' ? 1 : -1);
            else if ((page == Page.History || page == Page.Statistics) && key == 'X')
            {
                if (current != null && mode == Mode.Live) return Action.Export;
                Notify("只读或模拟模式不导出文件");
            }
            else if (page == Page.Devices && Selected != null)
            {
                if (key == 'I') return Action.CopyAddress;
                if (key == 'B') return Action.CopySsh;
                if (key == 'G' && mode == Mode.Live) return Action.Measure;
                if (key == 'G') Notify("只读或模拟模式不发送探测");
            }
            return Action.None;
        }

        public void Opened(string result)
        {
            opening = false;
            Notify(result);
            Record(DateTime.Now, result);
        }

        string Hint(Sample s)
        {
            Warning = true;
            if (confirm && proxyConfirm) return "可能启动 PopCat，按 Y 确认，其他键取消";
            if (confirm) return (s.Entry == Connection.Automatic ? "已开启自动认证" : "可能直接认证") +
                "！按 Y 打开连接窗口，其他键取消";
            if (opening) return proxyConfirm ? "正在请求 PopCat..." : "正在请求连接窗口...";
            if (notice != null && Session.GetTickCount64() < noticeUntil) return notice;
            if (s.Authentication == Auth.Unavailable) return "状态读取失败，按 R 重试";
            if (s.Link == false) return "有线链路已断开，请检查网线和网口";
            if (s.Authentication == Auth.Stale) return "旧认证结果待复查，按 D 查看依据";
            if (s.Authentication == Auth.Rejected || s.Authentication == Auth.Lost)
                return mode == Mode.Live ? "请按 C 查看连接窗口中的认证提示" : "请检查原连接窗口中的认证提示";
            if (s.Authentication == Auth.Off) return mode == Mode.Live ? "当前会话未发现 MiniEAP，按 C 查看连接选项" : "当前会话未发现 MiniEAP";
            if (s.ViaProxy.HttpCode == 407) return "代理要求身份验证，按 V 查看详情";
            if (s.Web.State == Result.Ok)
            {
                if (s.Proxy.State == ProxyState.NoListener) return "系统网络可用，代理端口未监听。按 V 复查";
                if (s.SameRound && s.Primary != null && s.Primary.State == Result.Ok && Failed(s.ViaProxy.State))
                    return "同一站点直接请求成功，代理请求异常。按 V 复查";
                if (s.Primary != null && (Failed(s.Primary.State) || Failed(s.Secondary.State)))
                    return "一个站点可用，另一个探测异常。按 D 看详情";
                if (Failed(s.Dns.State)) return "HTTPS 可用，单次解析异常。按 D 复查";
            }
            if (s.SameRound && s.ViaProxy.State == Result.Ok && Failed(s.Web.State)) return "代理路径可用，普通请求异常。按 D 复查";
            if (Failed(s.Dns.State)) return "域名解析" + Status(s.Dns) + "，按 D 查看详情";
            if (s.Web.State == Result.SiteReply) return Status(s.Web, true) + "，可用其他网站复查";
            if (s.Web.State == Result.Timeout) return "HTTPS 探测超时，按 R 复查";
            if (s.Web.State == Result.Failed) return Status(s.Web, true) + "，按 D 查看详情";
            if (s.Share.State == SharingState.Enabled && s.Share.Downstream == false) return "共享下行链路断开，按 L 查看网卡";
            if (s.Share.State == SharingState.Enabled && s.Share.Upstream == false) return "共享上行链路断开，按 L 查看网卡";
            if (s.Echoes >= 5 && s.LostEchoes >= 2 && s.LostEchoes * 5 >= s.Echoes)
                return "多次网关 Ping 未回应，按 D 查看样本";
            if (s.Authentication == Auth.Unknown && s.Web.State == Result.Ok)
            {
                Warning = false;
                return "系统网络可用，认证结果请查看原连接窗口";
            }
            if (s.Authentication == Auth.Unknown) return "没有本次认证结果，按 D 查看依据";
            if (Failed(s.Gateway.State)) return "网关未回应，可按 R 复查";
            Warning = false;
            if (s.Authentication == Auth.Connecting) return "正在等待认证结果";
            if (s.Web.State == Result.Disabled) return "仅读取本机状态，已关闭网络探测";
            if (s.Web.State == Result.Pending || s.Dns.State == Result.Pending) return "正在检查系统网络";
            return "校园网已认证，系统网络可用";
        }

        // Layout uses ASCII and full-width CJK. Sanitize device names before writing VT.
        internal static string Fit(string value, int cells, bool pad = false)
        {
            var b = new StringBuilder();
            int used = 0;
            foreach (char c in value)
            {
                bool wide = c >= '\u3000' && c <= '\u9fff' || c >= '\uff01' && c <= '\uff60';
                int width = wide ? 2 : 1;
                if (used + width > cells) break;
                b.Append(wide || (c >= ' ' && c <= '~') || (c >= '▁' && c <= '█') ? c : '?');
                used += width;
            }
            if (pad && cells > used) b.Append(' ', cells - used);
            return b.ToString();
        }

        static string ProxyText(Sample s)
        {
            switch (s.Proxy.State)
            {
                case ProxyState.Absent: return "未运行";
                case ProxyState.Disabled: return "运行中，未开系统代理";
                case ProxyState.Automatic: return "运行中，自动配置";
                case ProxyState.Other: return "代理归属未确认";
                case ProxyState.NoListener: return "端口未监听";
                case ProxyState.Owned:
                    if (s.ViaProxy.State == Result.Ok) return "代理可用";
                    if (s.ViaProxy.State == Result.Disabled) return "本机已监听";
                    if (s.ViaProxy.HttpCode == 407) return "需要代理认证";
                    return Status(s.ViaProxy, true);
                default: return s.Proxy.Running == true ? "运行中，状态未知" : "未知";
            }
        }

        static string ShareText(Sharing sharing)
        {
            switch (sharing.State)
            {
                case SharingState.Enabled:
                    if (sharing.Upstream == false) return "上行断开";
                    if (sharing.Downstream == false) return "下行断开";
                    return "共享已开启";
                case SharingState.Checking: return "检查中";
                case SharingState.ServiceOff: return "服务未运行";
                case SharingState.Off: return "未开启";
                case SharingState.Incomplete: return "配置不完整";
                case SharingState.ScopeMatch: return "下行匹配，待核实";
                case SharingState.ServiceOnly: return "服务运行，待核实";
                default: return "暂时无法读取";
            }
        }

        static string LinkText(bool? up) { return !up.HasValue ? "未知" : up.Value ? "已连接" : "已断开"; }

        static string Reply(Probe probe)
        {
            if (probe.HttpCode > 0) return "HTTP " + probe.HttpCode + "  " + probe.Ms + " ms";
            return Status(probe, true);
        }

        static string Duration(Probe probe)
        {
            return probe.State == Result.Ok ? probe.Ms + " ms" : Status(probe, true);
        }

        static string Pair(string first, string second, int width)
        {
            return Fit(first, width / 2 - 1, true) + " " + second;
        }

        static string Line(string label, int width)
        {
            string prefix = "-- " + label + " ";
            return Fit(prefix, width) + new string('-', Math.Max(0, width - label.Length * 2 - 4));
        }

        void Section(List<string> rows, Sample s, int width)
        {
            if (page == Page.Proxy)
            {
                rows.Add(Line("代理诊断", width));
                if (mode == Mode.Live) rows.Add("按 P 再按 Y 显示 PopCat 或请求启动");
                rows.Add("PopCat    " + (!s.Proxy.Running.HasValue ? "未知" : s.Proxy.Running.Value ? "当前会话运行中" : "未运行"));
                rows.Add("本机代理  " + (s.Proxy.State == ProxyState.Owned ? "监听进程为 PopCat" : ProxyText(s)));
                rows.Add("目标      " + Probe.Site + "  HTTPS HEAD");
                rows.Add("普通请求  " + Reply(s.Primary ?? s.Web));
                rows.Add("代理请求  " + Reply(s.ViaProxy));
                if (s.Proxy.State == ProxyState.Automatic) rows.Add("未执行自动代理脚本");
                if (s.Proxy.State == ProxyState.NoListener) rows.Add("请检查 PopCat 的系统代理开关");
                if (s.Proxy.State != ProxyState.Owned) rows.Add("未确认本机代理归属，未发起代理请求");
                else if (s.ViaProxy.HttpCode == 407) rows.Add("代理要求认证，面板不会提交凭据");
                else if (Failed(s.ViaProxy.State)) rows.Add("请在 PopCat 中检查连接或节点状态");
                rows.Add("普通请求不指定代理，仍可能经过 VPN");
                rows.Add("单站结果不能证明所有流量的实际出口");
            }
            else if (page == Page.Sharing)
            {
                rows.Add(Line("网络共享", width));
                rows.Add("Windows ICS   " + ShareText(s.Share));
                if (s.Share.Source != null) rows.Add("上行  " + LinkText(s.Share.Upstream) + "  " + s.Share.Source);
                if (s.Share.Target != null) rows.Add((s.Share.State == SharingState.ScopeMatch ? "候选下行  " : "下行  ") + LinkText(s.Share.Downstream) + "  " + s.Share.Target);
                if (s.Share.State == SharingState.ScopeMatch || s.Share.State == SharingState.ServiceOnly)
                {
                    rows.Add("共享服务运行中，未能读取完整共享关系");
                    if (s.Share.State == SharingState.ScopeMatch) rows.Add("依据  共享地址仅匹配上面的本机接口");
                }
                if (s.Share.State == SharingState.Unknown) rows.Add("共享配置不可读，可在网卡属性中核对");
                if (s.Share.Downstream == false) rows.Add("请检查共享网卡、交换机和网线");
                rows.Add("仅读取共享设置及链路，未探测局域网设备");
                rows.Add("笔记本能否上网需要在笔记本端确认");
            }
            else
            {
                rows.Add(Line("诊断依据", width));
                if (s.Authentication == Auth.Unknown) rows.Add("未取得本次认证事件，请查看连接窗口");
                else if (s.Authentication == Auth.Stale) rows.Add("等待唤醒或断链后的新认证事件");
                else if (s.AuthStamp > 0) rows.Add("依据  本次 MiniEAP 认证事件");
                else rows.Add("依据  当前 Windows 会话");
                if (mode != Mode.Local)
                {
                    rows.Add(Probe.Site + "  " + Reply(s.Primary ?? s.Web));
                    rows.Add(Probe.Alternate + "      " + Reply(s.Secondary));
                    rows.Add("HTTPS HEAD  系统选路，未指定代理");
                    rows.Add("DNS  解析微软站点，可能命中缓存");
                    if (Failed(s.Dns.State)) rows.Add("用其他域名复查系统 DNS 设置");
                    if (s.Web.State == Result.SiteReply) rows.Add("站点已响应，单站异常不能判定掉线");
                    else if (Failed(s.Web.State)) rows.Add("请用浏览器复查站点与代理设置");
                }
                rows.Add("网关  " + (s.GatewayAddress ?? "无 IPv4 网关"));
                if (s.Echoes > 0) rows.Add("ICMP  最近 " + s.Echoes + " 次，超时 " + s.LostEchoes + " 次");
                if (Failed(s.Gateway.State)) rows.Add("Ping 无回应不能证明掉线");
                if (mode != Mode.Demo) rows.Add(s.DailySaved ? "流量  今日观测值已启用本机保存" : "流量  仅统计本次面板运行期间");
                rows.Add(s.Entry);
            }
        }

        public List<string> Render(int width, int height)
        {
            width = Math.Max(1, Math.Min(96, width));
            var rows = new List<string>();
            var s = current ?? new Sample { Authentication = Auth.Unavailable };
            string clock = current == null ? "--:--:--" : s.Time.ToString("HH:mm:ss");
            string tag = mode == Mode.Demo ? "  模拟" : mode == Mode.Local ? "  只读" : "";
            string title = width >= 44 ? "Windows 智能网络管家 v3.3" : "网络管家";
            if (attached && width >= 54) title += " [托盘]";
            string updated = width >= 54 ? "更新 " + clock : clock;
            rows.Add(Fit(title + tag, width - updated.Length - (width >= 54 ? 2 : 0), true) + updated);
            string hint = Hint(s);
            if (current == null && !confirm && !opening && notice == null) hint = "正在读取本机状态...";
            if (confirm && width < 48) hint = proxyConfirm ? "启动 PopCat？Y 确认" : "可能直接认证！Y 确认";
            rows.Add(hint);
            string footer = "[R] 刷新  [D] 诊断" + (mode == Mode.Live ? "  [C] 校园网" : "") + "  [V] 代理  [L] 共享  [Q] 退出";
            if (attached && width >= 72) footer = footer.Replace("[Q] 退出", "[Q] 收起到托盘");
            if (width < 66) footer = "R刷新 D诊断 " + (mode == Mode.Live ? "C连接 " : "") + "V代理 L共享 Q退出";
            if (width < 36) footer = "R D " + (mode == Mode.Live ? "C " : "") + "V L Q退出";
            if (height <= 5 || width < 24)
            {
                rows.Clear();
                rows.Add("请放大窗口");
                if (height > 1) rows.Add("Q 退出");
            }
            else
            {
                bool two = width >= 64;
                bool home = page == Page.Home;
                string link = LinkText(s.Link);
                if (s.Link == true && s.LinkBps > 0) link += " " + (s.LinkBps / 1000000) + " Mbps";
                string[] fields = {
                    "校园网    " + AuthText(s.Authentication), "外网检测  " + Status(s.Web, true),
                    "PopCat    " + ProxyText(s), "网络共享  " + ShareText(s.Share),
                    (s.Matched ? "当前网卡  " : "候选网卡  ") + s.Adapter, "有线链路  " + link,
                    "认证时长  " + TrafficMeter.AuthAge(s), "代理耗时  " + Duration(s.ViaProxy)
                };
                if (height >= 11) rows.Add(new string('-', width));
                int fieldsToShow = home ? 8 : (two && height >= 18 ? 6 : 2);
                for (int i = 0; i < fieldsToShow; i += two ? 2 : 1)
                    rows.Add(two ? Pair(fields[i], fields[i+1], width) : fields[i]);
                if (page >= Page.Statistics) Extra(rows, s, width, height);
                else if (!home) Section(rows, s, width);
                else
                {
                    if (two && height >= 23)
                    {
                        string recovery = s.CampusRecovery && s.ProxyRecovery ? "校园网及代理" :
                            s.CampusRecovery ? "仅校园网" : s.ProxyRecovery ? "仅代理" :
                            s.RecoveryText.StartsWith("已暂停") ? "已暂停" : "关闭";
                        rows.Add(Pair("自动恢复  " + recovery, "登记设备  " + s.Devices.Items.Length + " 台  按 E 查看", width));
                    }
                    if (height - rows.Count >= 6) rows.Add(Line("网络质量", width));
                    string jitter = s.Jitter < 0 ? "--" : s.Jitter.ToString("0.0", CultureInfo.InvariantCulture) + " ms";
                    string loss = s.Echoes == 0 ? "--" : (100.0 * s.LostEchoes / s.Echoes).ToString("0.#", CultureInfo.InvariantCulture) + "%  (" + s.Echoes + " 次)";
                    string[] quality = {
                        "网关      " + Status(s.Gateway), "DNS 解析  " + Status(s.Dns),
                        "网关抖动  " + jitter, "网关丢包  " + loss,
                        "微软请求  " + Duration(s.Primary ?? s.Web), "百度请求  " + Duration(s.Secondary)
                    };
                    for (int i = 0; i < quality.Length; i += two ? 2 : 1)
                        rows.Add(two ? Pair(quality[i], quality[i+1], width) : quality[i]);
                    if (two && height - rows.Count >= 4)
                    {
                        rows.Add(Line("流量观测", width));
                        rows.Add(Pair("下载      " + Rate(s.Down), "上传      " + Rate(s.Up), width));
                        if (height - rows.Count >= 4) rows.Add(Pair("今日下载  " + TrafficMeter.Bytes(s.TodayIn), "今日上传  " + TrafficMeter.Bytes(s.TodayOut), width));
                        if (height - rows.Count >= 5) rows.Add(Pair("本次下载  " + TrafficMeter.Bytes(s.TotalIn), "本次上传  " + TrafficMeter.Bytes(s.TotalOut), width));
                        if (height - rows.Count >= 3) rows.Add("下载趋势  " + TrafficMeter.Graph(s.History, width - 10));
                    }
                    if (height - rows.Count >= 4) rows.Add(Line("最近事件", width));
                    int slots = Math.Min(3, height - rows.Count - 1);
                    int visible = Math.Min(events.Count, slots);
                    for (int i = 0; i < slots; ++i)
                        rows.Add(i >= visible ? "" : events[events.Count - visible + i]);
                }
                int reserve = height >= 12 ? 2 : 1;
                if (rows.Count > height - reserve) rows.RemoveRange(height - reserve, rows.Count - height + reserve);
                if (reserve == 2) rows.Add(Shortcuts(width));
                rows.Add(footer);
            }
            for (int i = 0; i < rows.Count; ++i) rows[i] = Fit(rows[i], width);
            return rows;
        }
    }
}
