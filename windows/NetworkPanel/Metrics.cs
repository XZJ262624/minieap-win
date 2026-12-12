using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace MiniEapPanel
{
    // Live mode only. Persist one local day of observed byte totals, without
    // addresses, process identities, interface names or individual samples.
    sealed class DailyUsage : IDisposable
    {
        FileStream file;
        DateTime day;
        long offsetIn, offsetOut, latestIn, latestOut, savedAt;

        public DailyUsage(string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                file = new FileStream(Path.Combine(directory, "traffic-v2.txt"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                if (file.Length == 0) return;
                if (file.Length > 96) { Close(); return; }
                byte[] bytes = new byte[(int)file.Length];
                int size = file.Read(bytes, 0, bytes.Length);
                string[] fields = Encoding.ASCII.GetString(bytes, 0, size).Split(' ');
                if (fields.Length != 3 || !DateTime.TryParseExact(fields[0], "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out day) || !Int64.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out offsetIn)
                    || !Int64.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out offsetOut))
                    Close();
                latestIn = offsetIn;
                latestOut = offsetOut;
            }
            catch (Exception) { Close(); }
        }

        public void Apply(Sample s)
        {
            if (file == null || s.Now == 0) return;
            if (day != s.Time.Date) { day = s.Time.Date; offsetIn = offsetOut = savedAt = 0; }
            if (offsetIn > Int64.MaxValue - s.TodayIn || offsetOut > Int64.MaxValue - s.TodayOut) { Close(); return; }
            s.TodayIn = latestIn = s.TodayIn + offsetIn;
            s.TodayOut = latestOut = s.TodayOut + offsetOut;
            if (savedAt == 0 || s.Now - savedAt >= 60000) { Save(); savedAt = s.Now; }
            s.DailySaved = file != null;
        }

        void Save()
        {
            if (file == null || savedAt == 0 && day == default(DateTime)) return;
            try
            {
                byte[] bytes = Encoding.ASCII.GetBytes(String.Format(CultureInfo.InvariantCulture,
                    "{0:yyyyMMdd} {1} {2}", day, latestIn, latestOut));
                file.Position = 0;
                file.Write(bytes, 0, bytes.Length);
                file.SetLength(bytes.Length);
                file.Flush();
            }
            catch (IOException) { Close(); }
        }

        void Close()
        {
            if (file != null) { try { file.Dispose(); } catch (IOException) { } }
            file = null;
        }

        public void Dispose() { Save(); Close(); }
    }

    // One entry per completed echo, not per repaint. Unavailable ICMP is not a timeout.
    sealed class QualityWindow
    {
        readonly Queue<long> samples = new Queue<long>();
        Probe seen;
        public void Observe(Sample s)
        {
            Probe p = s.Gateway;
            if (p != seen && (p.State == Result.Ok || p.State == Result.Timeout))
            {
                seen = p;
                if (samples.Count == 20) samples.Dequeue();
                samples.Enqueue(p.State == Result.Timeout ? -1 : p.Ms);
            }
            s.Echoes = samples.Count;
            if (s.Echoes == 0) return;
            s.LostEchoes = samples.Count(n => n < 0);
            long last = -1, difference = 0;
            int pairs = 0;
            foreach (long n in samples)
            {
                if (last >= 0 && n >= 0) { difference += Math.Abs(n - last); pairs++; }
                last = n;
            }
            s.Jitter = pairs > 0 ? (double)difference / pairs : -1;
        }
    }

    sealed class TrafficMeter
    {
        readonly Queue<double> history = new Queue<double>();
        string adapter;
        long time, received, sent, wake;
        DateTime day;
        long todayIn, todayOut, totalIn, totalOut;

        public void Observe(Sample s, string id, long now, long rx, long tx)
        {
            bool changed = adapter != id || wake != s.Wake || day != s.Time.Date;
            bool valid = id != null && s.Link == true && rx >= 0 && tx >= 0;
            if (day != s.Time.Date) { day = s.Time.Date; todayIn = todayOut = 0; }
            long elapsed = now - time;
            if (!valid || changed || time == 0 || elapsed <= 0 || elapsed >= 5000 || rx < received || tx < sent)
                history.Clear();
            else
            {
                long down = rx - received, up = tx - sent;
                s.Down = down * 1000.0 / elapsed;
                s.Up = up * 1000.0 / elapsed;
                todayIn += down; todayOut += up;
                totalIn += down; totalOut += up;
                if (history.Count == 40) history.Dequeue();
                history.Enqueue(s.Down);
            }
            adapter = id; wake = s.Wake;
            time = valid ? now : 0;
            received = rx; sent = tx;
            s.TodayIn = todayIn; s.TodayOut = todayOut;
            s.TotalIn = totalIn; s.TotalOut = totalOut;
            s.History = history.ToArray();
        }

        public static string Graph(double[] values, int width)
        {
            if (values.Length == 0) return "等待采样";
            double max = Math.Max(values.Max(), 1);
            var line = new StringBuilder();
            foreach (double sample in values.Skip(Math.Max(0, values.Length - width)))
                line.Append(sample <= 0 ? ' ' : "▁▂▃▄▅▆▇█"[(int)Math.Round(sample / max * 7)]);
            return line.ToString().Trim().Length == 0 ? "暂无下载" : line.ToString();
        }

        public static string Bytes(double value)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int i = 0;
            while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
            return value.ToString(i >= 2 ? "0.00" : "0", CultureInfo.InvariantCulture) + " " + units[i];
        }

        public static string AuthAge(Sample s)
        {
            if (s.Authentication != Auth.Accepted || s.AuthStamp <= 0 || s.Now < s.AuthStamp) return "--";
            var elapsed = TimeSpan.FromMilliseconds(s.Now - s.AuthStamp);
            return ((long)elapsed.TotalHours) + elapsed.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture);
        }
    }
}
