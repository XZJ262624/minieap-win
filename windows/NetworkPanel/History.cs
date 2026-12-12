using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace MiniEapPanel
{
    sealed class DayRow
    {
        public string Day;
        public long Rx, Tx, Online, Offline, Drops, Replies, Timeouts, Rtt, Changes, Delta, ProxyErrors;
        [ScriptIgnore] public long Samples { get { return Replies + Timeouts; } }
        [ScriptIgnore] public string Loss { get { return Samples == 0 ? "--" : (100.0 * Timeouts / Samples).ToString("0.#", CultureInfo.InvariantCulture) + "%"; } }
        static string Average(long sum, long count)
        {
            return count == 0 ? "--" : ((double)sum / count).ToString("0.#", CultureInfo.InvariantCulture) + " ms";
        }
        [ScriptIgnore] public string Latency { get { return Average(Rtt, Replies); } }
        [ScriptIgnore] public string Jitter { get { return Average(Delta, Changes); } }

        internal bool Valid()
        {
            DateTime value;
            return DateTime.TryParseExact(Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value) &&
                new[] { Rx,Tx,Online,Offline,Drops,Replies,Timeouts,Rtt,Changes,Delta,ProxyErrors }
                    .All(n => n >= 0 && n <= Int64.MaxValue / 64) && Changes <= Replies;
        }
    }

    // Persist fixed event codes only. Never save adapter names, addresses, exceptions or client output.
    enum EventCode { Monitoring, Accepted, Lost, Rejected, Stopped, Unplugged, Wake, WebDown, WebOk,
        ProxyFailed, ProxyOk, ProxyStopped, CampusAttempt, ProxyAttempt, Exhausted, Paused, DeviceUp, DeviceDown, Conflict }

    sealed class HistoryEvent
    {
        public string At;
        public EventCode Code;
        static readonly string[] labels = {
            "开始监测", "校园网认证成功", "认证失效", "认证失败", "认证进程已退出", "认证链路断开",
            "睡眠恢复，重新核验", "双站请求失败", "外网请求恢复", "PopCat 代理异常", "代理请求恢复",
            "PopCat 已退出", "请求恢复校园网", "请求恢复 PopCat", "已达到重试上限", "已暂停自动恢复",
            "登记设备可达", "登记设备不可达", "设备地址待核实"
        };
        [ScriptIgnore] public string Label { get { return labels[(int)Code]; } }

        internal bool Valid()
        {
            DateTime value;
            return Enum.IsDefined(typeof(EventCode), Code) && DateTime.TryParseExact(At, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
        }
    }

    sealed class Archive
    {
        public int Version = 1;
        public List<DayRow> Days = new List<DayRow>();
        public List<HistoryEvent> Events = new List<HistoryEvent>();
        public Dictionary<string,string> Seen = new Dictionary<string,string>();
        public bool Valid()
        {
            return Version == 1 && Days != null && Events != null && Days.Count <= 30 && Events.Count <= 1000 &&
                Seen != null && Seen.Count <= 64 && Seen.All(p => System.Text.RegularExpressions.Regex.IsMatch(p.Key, @"\A[A-F0-9]{64}\z") &&
                new HistoryEvent { At = p.Value }.Valid()) &&
                Days.All(d => d != null && d.Valid()) && Days.Select(d => d.Day).Distinct().Count() == Days.Count &&
                Events.All(e => e != null && e.Valid());
        }
        internal static string Key(DateTime time) { return time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        internal void Prune(DateTime today)
        {
            string first = Key(today.AddDays(-29));
            Days.RemoveAll(d => String.CompareOrdinal(d.Day, first) < 0);
            Events.RemoveAll(e => String.CompareOrdinal(e.At, first) < 0);
            foreach (string key in Seen.Where(p => String.CompareOrdinal(p.Value, first) < 0).Select(p => p.Key).ToArray())
                Seen.Remove(key);
            if (Events.Count > 1000) Events.RemoveRange(0, Events.Count - 1000);
            if (Days.Count > 30) Days.RemoveRange(0, Days.Count - 30);
        }
        internal void Add(DateTime time, EventCode code)
        {
            Events.Add(new HistoryEvent { At = time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Code = code });
            if (Events.Count > 1000) Events.RemoveAt(0);
        }
        internal IEnumerable<DayRow> Period(DateTime start, DateTime end)
        {
            string a = Key(start), b = Key(end);
            return Days.Where(d => String.CompareOrdinal(d.Day, a) >= 0 && String.CompareOrdinal(d.Day, b) <= 0);
        }

        internal static Archive Demo(DateTime today)
        {
            var result = new Archive();
            for (int i = 29; i >= 0; i--)
                result.Days.Add(new DayRow { Day = Key(today.AddDays(-i)), Rx = (7 + (i*7)%13) * 1073741824L,
                    Tx = (2 + (i*3)%5) * 268435456L, Online = (8 + i%6)*3600000, Offline = 31000, Drops = 1,
                    Rtt = 410, Replies = 200, Timeouts = 2, Delta = 98, Changes = 197, ProxyErrors = i%3 });
            result.Add(today.AddMinutes(-17), EventCode.Accepted);
            result.Add(today.AddMinutes(-12), EventCode.ProxyFailed);
            result.Add(today.AddMinutes(-10), EventCode.ProxyOk);
            return result;
        }
    }

    sealed class Journal : IDisposable
    {
        internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "MiniEAP", "NetworkPanel");
        readonly string path;
        FileStream writer;
        Archive data = new Archive();
        Sample last;
        long savedAt, lastEcho, previousRtt = -1;
        bool disconnected, webFailed, proxyFailed, dirty;
        readonly Dictionary<string,Reach> known = new Dictionary<string,Reach>();
        long lastWake = -1;
        long sessionWake = -1;
        DeviceList lastDevices;
        string day;
        internal string State { get; private set; }
        internal Archive Data { get { return data; } }
        const int Limit = 262144;
        static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 12 }; }

        internal Journal(string folder, bool write)
        {
            State = "仅本次";
            if (folder == null) return;
            path = Path.Combine(folder, "history-v33.json");
            try
            {
                if (write)
                {
                    Directory.CreateDirectory(folder);
                    writer = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                }
                State = write ? "保存 30 天" : "本机只读";
                if (!File.Exists(path)) return;
                if (new FileInfo(path).Length > Limit) throw new InvalidDataException();
                var previous = Serializer().Deserialize<Archive>(File.ReadAllText(path, Encoding.UTF8));
                if (previous == null || !previous.Valid()) throw new InvalidDataException();
                data = previous;
            }
            catch (Exception) { Fail(); }
        }

        void Fail()
        {
            if (writer != null) writer.Dispose();
            writer = null;
            State = "历史不可用，仅内存";
        }

        void Flush(long now)
        {
            if (writer == null || !dirty) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!data.Valid()) throw new InvalidDataException();
                File.WriteAllText(temp, Serializer().Serialize(data), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                savedAt = now;
                dirty = false;
            }
            catch (Exception) { Fail(); }
            finally { try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { } }
        }

        internal void Note(DateTime when, EventCode code)
        {
            data.Add(when, code);
            dirty = true;
        }

        static bool Down(Sample s)
        {
            return (s.Matched && s.Link == false) || s.Authentication == Auth.Off ||
                s.Authentication == Auth.Lost || s.Authentication == Auth.Rejected;
        }
        static bool Online(Sample s)
        {
            return s.Authentication == Auth.Accepted && s.AuthStamp > s.Wake && s.Wake >= 0 && s.Link != false;
        }
        static bool Failed(Probe p) { return p != null && (p.State == Result.Timeout || p.State == Result.Failed); }

        void ObserveDevices(Sample s, bool readOnly)
        {
            if (s.Wake != lastWake) { known.Clear(); lastWake = s.Wake; }
            if (lastDevices == s.Devices) return;
            lastDevices = s.Devices;
            foreach (var item in s.Devices.Items)
            {
                string id = item.Identity();
                string when;
                if (data.Seen.TryGetValue(id, out when)) item.Last = when;
                if (item.State == Reach.Reachable || item.State == Reach.Local)
                {
                    item.Last = s.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    // The read-only journal has no writer. Keep the last observation
                    // in memory across cache refreshes without changing the local file.
                    data.Seen[id] = item.Last;
                    if (data.Seen.Count > 64) data.Seen.Remove(data.Seen.OrderBy(p => p.Value).First().Key);
                }
                if (readOnly || item.State == Reach.Local) continue;
                if (item.State == Reach.NoInterface) { known.Remove(id); continue; }
                Reach prior;
                bool existed = known.TryGetValue(id, out prior);
                if (item.State == Reach.Unknown || item.State == Reach.Cached) continue;
                known[id] = item.State;
                if (!existed || prior == item.State || s.Now - s.Wake < 30000) continue;
                EventCode code = item.State == Reach.Conflict ? EventCode.Conflict :
                    item.State == Reach.Reachable ? EventCode.DeviceUp : EventCode.DeviceDown;
                Note(s.Time, code);
                s.DeviceNotice = "登记设备状态已改变，按 E 查看邻居记录。";
            }
        }

        internal void Observe(Sample s, bool readOnly)
        {
            data.Prune(s.Time);
            s.Log = data;
            s.Storage = State;
            ObserveDevices(s, readOnly);
            if (readOnly) return;
            if (s.Now <= 0 || s.Wake < 0) { last = null; disconnected = false; return; }
            if (last != null && last.Now == s.Now && last.Wake == s.Wake) return;
            string key = Archive.Key(s.Time);
            bool midnight = key != day;
            DayRow row = data.Days.FirstOrDefault(d => d.Day == key);
            if (row == null)
            {
                row = new DayRow { Day = key };
                data.Days.Add(row);
                data.Prune(s.Time);
            }
            // Use the larger persisted baseline once. The old one-day writer may
            // have been locked for part of the day by another version.
            if (midnight || last == null)
            {
                if (s.DailySaved)
                {
                    row.Rx = Math.Max(row.Rx, s.TodayIn);
                    row.Tx = Math.Max(row.Tx, s.TodayOut);
                }
            }
            else
            {
                row.Rx += Math.Max(0, s.TotalIn - last.TotalIn);
                row.Tx += Math.Max(0, s.TotalOut - last.TotalOut);
            }
            bool wake = sessionWake >= 0 && s.Wake != sessionWake;
            long elapsed = last == null ? 0 : s.Now - last.Now;
            bool continuous = last != null && !wake && elapsed > 0 && elapsed < 5000;
            if (sessionWake < 0) Note(s.Time, EventCode.Monitoring);
            if (wake) Note(s.Time, EventCode.Wake);
            sessionWake = s.Wake;
            if (!continuous || s.Generation != last.Generation)
            {
                previousRtt = -1;
                webFailed = proxyFailed = false;
            }
            if (!continuous) disconnected = false;
            if (continuous && !midnight)
            {
                if (Online(last) && Online(s)) row.Online += elapsed;
                if (disconnected && (Down(s) || s.Authentication == Auth.Connecting)) row.Offline += elapsed;
            }
            if (Down(s) && continuous && Online(last) && !disconnected) { ++row.Drops; disconnected = true; }
            if (Online(s) || (!Down(s) && s.Authentication != Auth.Connecting)) disconnected = false;
            if (last == null || last.Authentication != s.Authentication || last.Link != s.Link || wake)
            {
                if (s.Link == false && s.Matched) Note(s.Time, EventCode.Unplugged);
                else if (Online(s)) Note(s.Time, EventCode.Accepted);
                else if (s.Authentication == Auth.Lost) Note(s.Time, EventCode.Lost);
                else if (s.Authentication == Auth.Rejected) Note(s.Time, EventCode.Rejected);
                else if (s.Authentication == Auth.Off && last != null) Note(s.Time, EventCode.Stopped);
            }
            if (s.GatewayRound > 0 && s.GatewayRound != lastEcho)
            {
                lastEcho = s.GatewayRound;
                if (s.Gateway.State == Result.Ok)
                {
                    ++row.Replies; row.Rtt += s.Gateway.Ms;
                    if (previousRtt >= 0 && !midnight) { ++row.Changes; row.Delta += Math.Abs(previousRtt - s.Gateway.Ms); }
                    previousRtt = s.Gateway.Ms;
                }
                else if (s.Gateway.State == Result.Timeout) { ++row.Timeouts; previousRtt = -1; }
            }
            if (!webFailed && Failed(s.Primary) && Failed(s.Secondary)) { webFailed = true; Note(s.Time, EventCode.WebDown); }
            else if (webFailed && s.Web.State == Result.Ok) { webFailed = false; Note(s.Time, EventCode.WebOk); }
            if (last != null && last.Proxy.Running == true && s.Proxy.Running == false && !wake)
                Note(s.Time, EventCode.ProxyStopped);
            if (last != null && (s.Proxy.Pid != last.Proxy.Pid || s.Proxy.Port != last.Proxy.Port)) proxyFailed = false;
            if (s.Proxy.State == ProxyState.Owned && s.SameRound && s.Primary != null && s.Primary.State == Result.Ok)
            {
                if (!proxyFailed && (Failed(s.ViaProxy) || s.ViaProxy.HttpCode == 407))
                {
                    proxyFailed = true; ++row.ProxyErrors; Note(s.Time, EventCode.ProxyFailed);
                }
                else if (proxyFailed && s.ViaProxy.State == Result.Ok) { proxyFailed = false; Note(s.Time, EventCode.ProxyOk); }
            }
            day = key;
            last = s;
            dirty = true;
            if (midnight || savedAt == 0 || s.Now - savedAt >= 60000) Flush(s.Now);
            s.Storage = State;
        }

        public void Dispose()
        {
            Flush(0);
            if (writer != null) writer.Dispose();
            writer = null;
        }
    }

    static class Report
    {
        internal static string Export(Sample s, string folder)
        {
            Archive data = s.Log;
            if (data == null || !data.Valid()) throw new InvalidDataException();
            var csv = new StringBuilder("日期,下载字节,上传字节,认证秒,掉线次数,断网秒,网关响应,超时,平均延迟,平均抖动,丢包率,代理异常次数\r\n");
            foreach (var d in data.Days.OrderBy(d => d.Day))
                csv.AppendLine(String.Join(",", d.Day, d.Rx, d.Tx, d.Online / 1000, d.Drops, d.Offline / 1000,
                    d.Replies, d.Timeouts, d.Latency, d.Jitter, d.Loss, d.ProxyErrors));
            var report = new StringBuilder("Windows 智能网络管家 3.3  本机诊断\r\n");
            report.AppendLine("观测时间  " + s.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            report.AppendLine("校园网  " + s.Authentication + "    链路  " + s.Link + "    外网  " + s.Web.State);
            report.AppendLine("DNS  " + s.Dns.State + "    网关  " + s.Gateway.State + "    共享  " + s.Share.State);
            report.AppendLine("代理  " + s.Proxy.State + "    代理请求  " + s.ViaProxy.State);
            report.AppendLine("最近事件（仅监测期间）");
            foreach (var e in data.Events) report.AppendLine(e.At + "  " + e.Label);
            string output = Path.Combine(folder, "Exports", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "daily.csv"), csv.ToString(), new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(output, "diagnosis.txt"), report.ToString(), new UTF8Encoding(true));
            return output;
        }
    }
}
