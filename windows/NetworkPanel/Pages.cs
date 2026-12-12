using System;
using System.Collections.Generic;
using System.Linq;

namespace MiniEapPanel
{
    sealed partial class Panel
    {
        internal static Page PageKey(char key)
        {
            switch (key)
            {
                case 'D': return Page.Diagnostics;
                case 'V': return Page.Proxy;
                case 'L': return Page.Sharing;
                case 'T': return Page.Statistics;
                case 'H': return Page.History;
                case 'E': return Page.Devices;
                case 'S': return Page.Settings;
                default: return Page.Home;
            }
        }

        internal Sample Current { get { return current; } }
        internal Device Selected
        {
            get
            {
                if (page != Page.Devices || current == null || current.Devices.Items.Length == 0) return null;
                return current.Devices.Items[Math.Min(cursor, current.Devices.Items.Length - 1)];
            }
        }

        internal void Feedback(string text) { Notify(text); }

        void Move(int direction)
        {
            if (current == null) return;
            int length = page == Page.Devices ? current.Devices.Items.Length :
                page == Page.History ? current.Log.Events.Count : page == Page.Statistics ? 30 : 0;
            cursor = Math.Max(0, Math.Min(length - 1, cursor + direction));
        }

        string Shortcuts(int width)
        {
            if (page == Page.Devices)
                return width < 55 ? "J/K 选 I IP B SSH G 延迟" :
                    "J/K 选择  I 复制 IP  B 复制 SSH" + (mode == Mode.Live ? "  G 测一次延迟" : "") + "  Esc 首页";
            if (page == Page.History || page == Page.Statistics)
                return "J/K 前后翻阅" + (mode == Mode.Live ? "  X 导出 CSV 和报告" : "") + "  Esc 首页";
            if (width < 46) return "T统计 H历史 E设备 S设置";
            return "[T] 统计  [H] 历史  [E] 设备  [S] 设置" + (page == Page.Home ? "" : "  Esc 首页");
        }

        static string TimeSpanText(long elapsed)
        {
            TimeSpan t = TimeSpan.FromMilliseconds(Math.Min(elapsed, 31536000000L));
            return ((int)t.TotalHours) + t.ToString(@"\:mm\:ss");
        }

        static string Volumes(string name, IEnumerable<DayRow> days)
        {
            DayRow[] values = days.ToArray();
            if (values.Length == 0) return name + "  暂无记录";
            return name + "  下载 " + TrafficMeter.Bytes(values.Sum(d => d.Rx)) +
                "  上传 " + TrafficMeter.Bytes(values.Sum(d => d.Tx));
        }

        static string Trend(Archive log, DateTime today, bool download, int width)
        {
            int count = Math.Min(30, Math.Max(1, width - 14));
            double max = Math.Max(1, log.Days.Select(d => download ? d.Rx : d.Tx).DefaultIfEmpty(0L).Max());
            var cells = new char[count];
            for (int i = 0; i < count; i++)
            {
                string day = Archive.Key(today.AddDays(i - count + 1));
                DayRow row = log.Days.FirstOrDefault(d => d.Day == day);
                if (row == null) cells[i] = '-';
                else
                {
                    long n = download ? row.Rx : row.Tx;
                    cells[i] = n == 0 ? '_' : "▁▂▃▄▅▆▇█"[(int)Math.Round(7 * (n / max))];
                }
            }
            return new string(cells);
        }

        void Statistics(List<string> rows, Sample s, int width)
        {
            var data = s.Log;
            DateTime day = s.Time.Date;
            DateTime focus = day.AddDays(-cursor);
            rows.Add(Line("统计  " + Archive.Key(focus), width));
            DayRow metric = data.Days.FirstOrDefault(d => d.Day == Archive.Key(focus));
            if (metric == null) rows.Add("所选日期没有观测记录");
            else
            {
                rows.Add(Volumes("当日  ", new[] { metric }));
                rows.Add("认证  " + TimeSpanText(metric.Online) + "  掉线 " + metric.Drops +
                    " 次  断网 " + TimeSpanText(metric.Offline));
                rows.Add("网关  " + metric.Latency + "  抖动 " + metric.Jitter + "  丢包 " + metric.Loss);
                rows.Add("网关样本 " + metric.Samples + "  代理异常 " + metric.ProxyErrors + " 次");
            }
            rows.Add(Line("观测流量", width));
            rows.Add(Volumes("今天  ", data.Period(day, day)));
            rows.Add(Volumes("昨天  ", data.Period(day.AddDays(-1), day.AddDays(-1))));
            rows.Add(Volumes("近 7天", data.Period(day.AddDays(-6), day)));
            rows.Add(Volumes("近30天", data.Period(day.AddDays(-29), day)));
            rows.Add(Volumes(day.Day == 31 ? "本月末30天" : "本月  ", data.Period(new DateTime(day.Year, day.Month, 1), day)));
            rows.Add("每日下载  " + Trend(data, day, true, width));
            rows.Add("每日上传  " + Trend(data, day, false, width));
            rows.Add("从左至右至今天  - 无记录  _ 零流量");
        }

        void Devices(List<string> rows, Sample s, int width, int height)
        {
            var devices = s.Devices.Items;
            rows.Add(Line("局域网设备", width));
            rows.Add(s.Devices.Summary);
            if (devices.Length == 0)
            {
                rows.Add("将本机设备目录放在程序旁或工程根目录");
                rows.Add("ethernet3_device_inventory.txt");
                return;
            }
            cursor = Math.Min(cursor, devices.Length - 1);
            Device d = devices[cursor];
            int available = Math.Max(1, height - rows.Count - 9);
            int start = Math.Max(0, cursor - available + 1);
            for (int i = start; i < Math.Min(devices.Length, start + available); ++i)
            {
                var item = devices[i];
                rows.Add((cursor == i ? "> " : "  ") + item.Address.PadRight(16) +
                    Fit(item.Status(), 12, true) + item.Name + (item.Alias == null ? "" : "（线索）"));
            }
            rows.Add(Line("选中 " + (cursor + 1) + "/" + devices.Length, width));
            rows.Add(d.Name);
            rows.Add("登记 MAC  " + (d.RegisteredMac ?? "--"));
            rows.Add("观察 MAC  " + (d.ObservedMac ?? "--"));
            rows.Add("最近可达  " + (d.Last ?? "尚无记录"));
            if (d.State == Reach.Conflict) rows.Add("映射有冲突，请先核实身份。SSH 和探测已禁用");
            else if (d.Alias != null) rows.Add("SSH 配置线索  " + d.Alias + "  身份待核实");
            else rows.Add("缓存或缺少邻居记录不代表设备已关机");
        }

        void Extra(List<string> rows, Sample s, int width, int height)
        {
            if (page == Page.Statistics) Statistics(rows, s, width);
            else if (page == Page.Devices) Devices(rows, s, width, height);
            else if (page == Page.History)
            {
                int count = s.Log.Events.Count;
                cursor = Math.Min(cursor, Math.Max(0, count - 1));
                rows.Add(Line("事件时间线  " + count + " 条", width));
                rows.Add("新到旧  " + s.Storage);
                if (count == 0) rows.Add("暂无记录");
                for (int i = count - 1 - cursor; i >= 0 && rows.Count < height - 2; i--)
                {
                    var e = s.Log.Events[i];
                    rows.Add(e.At + "  " + e.Label);
                }
            }
            else
            {
                rows.Add(Line("设置与恢复状态", width));
                rows.Add("采集方式    " + (attached ? "托盘共享" : "独立面板"));
                rows.Add("历史记录    " + s.Storage);
                rows.Add("异常通知    " + (s.Notifications ? "开" : "关"));
                rows.Add("校园网恢复  " + (s.CampusRecovery ? "开" : "关"));
                rows.Add("代理恢复    " + (s.ProxyRecovery ? "开" : "关"));
                rows.Add("当前状态    " + s.RecoveryText);
                rows.Add("认证入口    " + s.Entry);
                rows.Add(Line("操作说明", width));
                rows.Add("使用日常托盘的右键菜单更改设置");
                rows.Add("自动恢复仅限已确认异常退出，最多三次");
                rows.Add("手动退出、拒绝认证和单站异常不重启");
                rows.Add("V 查看代理，P 后按 Y 手动打开 PopCat");
                rows.Add("T 或 H 页按 X 导出本机统计和诊断");
                rows.Add(@"%LOCALAPPDATA%\MiniEAP\NetworkPanel\Exports");
            }
        }
    }
}
