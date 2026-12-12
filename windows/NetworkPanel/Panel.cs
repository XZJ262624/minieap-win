using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;

namespace MiniEapPanel
{
    enum Mode { Live, Local, Demo }
    enum Action { None, Refresh, Connect, Quit }

    sealed class Panel
    {
        readonly Mode mode;
        readonly List<string> events = new List<string>();
        Sample current;
        Result lastWeb, lastDns;
        bool details, confirm, confirmedPromptVisible, opening;
        string notice;
        long noticeUntil;

        public Panel(Mode mode) { this.mode = mode; }
        public bool Warning { get; private set; }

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

        void Change(Sample s, string name, Result next, ref Result last)
        {
            if (next == Result.Pending) return;
            if (next == Result.SiteReply)
            {
                if (next != last || current == null || current.Web.HttpCode != s.Web.HttpCode)
                    Record(s.Time, Status(s.Web, true));
            }
            else if (Failed(next) && next != last) Record(s.Time, name + (next == Result.Timeout ? "超时" : "失败"));
            if (Failed(last) && next == Result.Ok) Record(s.Time, name + "恢复正常");
            last = next;
        }

        public void Update(Sample s)
        {
            if (current == null) Record(s.Time, "面板已打开");
            else
            {
                if (current.Authentication != s.Authentication || current.Link != s.Link ||
                    current.Wake != s.Wake || (Failed(s.Dns.State) && !Failed(current.Dns.State)) ||
                    (Failed(s.Web.State) && !Failed(current.Web.State))) notice = null;
                if (s.Wake > 0 && current.Wake >= 0 && s.Wake > current.Wake)
                {
                    Record(s.Time, "睡眠恢复，重新检查");
                    lastWeb = lastDns = Result.Pending;
                }
                if (s.Link.HasValue && current.Link != s.Link)
                    Record(s.Time, s.Link.Value ? "有线链路已连接" : "有线链路已断开");
                if (current.Authentication != s.Authentication)
                    Record(s.Time, "校园网  " + AuthText(s.Authentication));
            }
            Change(s, "域名解析", s.Dns.State, ref lastDns);
            Change(s, "HTTPS 探测", s.Web.State, ref lastWeb);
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
            key = Char.ToUpperInvariant(key);
            if (key == 'Q') return Action.Quit;
            notice = null;
            if (confirm)
            {
                confirm = false;
                // Pasted or queued "CY" must not acknowledge a prompt nobody has seen.
                if (key == 'Y' && confirmedPromptVisible)
                {
                    opening = true;
                    return Action.Connect;
                }
                Notify("已取消打开连接窗口");
            }
            else if (key == 'D') details = !details;
            else if (key == 'R') return Action.Refresh;
            else if (key == 'C')
            {
                if (mode != Mode.Live) Notify("只读模式，未调用连接任务");
                else if (!opening)
                {
                    confirm = true;
                    confirmedPromptVisible = false;
                }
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
            if (confirm) return (s.Entry == Connection.Automatic ? "已开启自动认证" : "可能直接认证") +
                "！按 Y 打开连接窗口，其他键取消";
            if (opening) return "正在请求连接窗口...";
            if (notice != null && Session.GetTickCount64() < noticeUntil) return notice;
            if (s.Authentication == Auth.Unavailable) return "状态读取失败，按 R 重试";
            if (s.Link == false) return "有线链路已断开，请检查网线和网口";
            if (s.Authentication == Auth.Stale) return "旧认证结果待复查，按 D 查看依据";
            if (s.Authentication == Auth.Rejected || s.Authentication == Auth.Lost)
                return mode == Mode.Live ? "请按 C 查看连接窗口中的认证提示" : "请检查原连接窗口中的认证提示";
            if (s.Authentication == Auth.Off) return mode == Mode.Live ? "当前会话未发现 MiniEAP，按 C 查看连接选项" : "当前会话未发现 MiniEAP";
            if (Failed(s.Dns.State)) return "域名解析" + Status(s.Dns) + "，按 D 查看详情";
            if (s.Web.State == Result.SiteReply) return Status(s.Web, true) + "，可用其他网站复查";
            if (s.Web.State == Result.Timeout) return "HTTPS 探测超时，按 R 复查";
            if (s.Web.State == Result.Failed) return Status(s.Web, true) + "，按 D 查看详情";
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
                b.Append(wide || (c >= ' ' && c <= '~') ? c : '?');
                used += width;
            }
            if (pad && cells > used) b.Append(' ', cells - used);
            return b.ToString();
        }

        public List<string> Render(int width, int height)
        {
            width = Math.Max(1, Math.Min(86, width));
            var rows = new List<string>();
            var s = current ?? new Sample { Authentication = Auth.Unavailable };
            string clock = current == null ? "--:--:--" : s.Time.ToString("HH:mm:ss");
            string tag = mode == Mode.Demo ? "  模拟" : mode == Mode.Local ? "  只读" : "";
            string title = width >= 40 ? "Windows 智能网络管家" : "网络管家";
            string line = new string('-', width);
            string updated = width >= 54 ? "更新 " + clock : clock;
            rows.Add(Fit(title + tag, width - updated.Length - (width >= 54 ? 2 : 0), true) + updated);
            string hint = Hint(s);
            if (current == null && !confirm && !opening && notice == null) hint = "正在读取本机状态...";
            if (confirm && width < 48) hint = "可能直接认证！Y 确认";
            rows.Add(hint);
            string footer = "[R] 刷新  [D] " + (details ? "收起" : "诊断") + (mode == Mode.Live ? "  [C] 连接窗口" : "") + "  [Q] 退出";
            if (width < 48) footer = mode == Mode.Live ? "R刷新 D诊断 C连接 Q退出" : "R刷新 D诊断 Q退出";
            if (height <= 5 || width < 24)
            {
                rows.Clear();
                rows.Add("请放大窗口");
                if (height > 1) rows.Add("Q 退出");
            }
            else
            {
                string name = s.Matched ? "当前网卡  " : "候选网卡  ";
                string link = !s.Link.HasValue ? "未知" : s.Link.Value ? "已连接" : "已断开";
                string[] fields = {
                    "校园网    " + AuthText(s.Authentication), "外网检测  " + Status(s.Web, true),
                    name + s.Adapter, "有线链路  " + link,
                    "网关      " + Status(s.Gateway), "DNS 解析  " + Status(s.Dns),
                    "下载      " + Rate(s.Down), "上传      " + Rate(s.Up)
                };
                bool two = width >= 64;
                int primary = two ? 3 : 6;
                if (height >= primary + 6) rows.Add(line);
                int count = two && height >= (details ? 15 : 12) ? 8 : 6;
                for (int i = 0; i < count; i += two ? 2 : 1)
                    rows.Add(two ? Fit(fields[i], width / 2 - 1, true) + " " + fields[i+1] : fields[i]);
                if (rows.Count + 3 < height) rows.Add(line);
                if (details)
                {
                    if (s.Authentication == Auth.Unknown) rows.Add("未取得本次认证事件，请查看连接窗口");
                    else if (s.Authentication == Auth.Stale) rows.Add("等待唤醒或断链后的新认证事件");
                    else if (s.AuthStamp > 0) rows.Add("依据  本次 MiniEAP 认证事件");
                    else rows.Add("依据  当前 Windows 会话");
                    if (Failed(s.Dns.State)) rows.Add("用其他域名复查系统 DNS 设置");
                    if (s.Web.State == Result.SiteReply) rows.Add("站点已响应，单站返回异常不能判定掉线");
                    else if (Failed(s.Web.State)) rows.Add("请用浏览器复查站点与代理设置");
                    rows.Add("网关  " + (s.GatewayAddress ?? "无 IPv4 网关") + (mode == Mode.Local ? "" : "  ICMP"));
                    if (Failed(s.Gateway.State)) rows.Add("Ping 无回应不能证明掉线");
                    if (mode != Mode.Local)
                    {
                        rows.Add("DNS   系统解析，可能命中缓存");
                        string reply = s.Web.HttpCode > 0 ? "HTTP " + s.Web.HttpCode + "  " + s.Web.Ms + " ms" : Status(s.Web, true);
                        rows.Add("HTTPS " + Probe.Site + "  HEAD  " + reply);
                        rows.Add("系统选路，未指定出口，直连探测");
                    }
                    rows.Add(s.Entry);
                }
                else
                {
                    int slots = Math.Min(3, height - rows.Count - 1);
                    int visible = Math.Min(events.Count, slots);
                    for (int i = 0; i < slots; ++i)
                        rows.Add(i >= visible ? "" : (width < 44 ? "" : i == 0 ? "最近事件  " : "          ") +
                            events[events.Count - visible + i]);
                }
                if (rows.Count >= height) rows.RemoveRange(height - 1, rows.Count - height + 1);
                if (rows.Count + 1 < height) rows.Add("");
                rows.Add(footer);
            }
            for (int i = 0; i < rows.Count; ++i) rows[i] = Fit(rows[i], width);
            return rows;
        }
    }
}
