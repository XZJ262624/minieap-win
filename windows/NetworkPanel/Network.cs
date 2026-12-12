using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MiniEapPanel
{
    enum Result { Pending, Ok, Timeout, Failed, Missing, Disabled, SiteReply }

    sealed class Probe
    {
        public Result State;
        public long Ms;
        public int HttpCode;
        public WebExceptionStatus? WebError;

        public Probe(Result state, long ms = 0) { State = state; Ms = ms; }

        // Only one outstanding operation per probe, including after a DNS timeout.
        internal sealed class Slot
        {
            Task<Probe> worker;
            long started;
            Probe last;
            bool expired;
            public Probe Poll(Func<Probe> check, long now, bool refresh)
            {
                if (worker == null || (worker.IsCompleted && (refresh || now - started >= 15000)))
                {
                    if (refresh) last = null;
                    expired = false;
                    started = now;
                    worker = Task.Run(() => {
                        var timer = Stopwatch.StartNew();
                        try
                        {
                            Probe p = check();
                            if (timer.ElapsedMilliseconds > 4500) return new Probe(Result.Timeout);
                            return p;
                        }
                        catch (Exception) { return new Probe(timer.ElapsedMilliseconds > 4500 ? Result.Timeout : Result.Failed); }
                    });
                }
                if (worker.IsCompleted && !expired) last = worker.Result;
                else if (now - started >= 4500)
                {
                    expired = true;
                    last = new Probe(Result.Timeout);
                }
                return last ?? new Probe(Result.Pending);
            }
        }

        internal const string Site = "www.microsoft.com";

        public static Probe DnsLookup()
        {
            var timer = Stopwatch.StartNew();
            IPAddress[] addresses = Dns.GetHostAddresses(Site);
            return new Probe(addresses.Length == 0 ? Result.Failed : Result.Ok, timer.ElapsedMilliseconds);
        }

        internal static HttpWebRequest CreateRequest()
        {
            var request = (HttpWebRequest)WebRequest.Create("https://" + Site + "/");
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Method = "HEAD";
            // An anonymous HEAD can be rejected even when the site is reachable.
            request.UserAgent = "MiniEAP-NetworkPanel/1.0";
            request.Timeout = request.ReadWriteTimeout = 4000;
            request.KeepAlive = false;
            return request;
        }

        internal static Probe HttpResult(int code, long ms)
        {
            return new Probe(code >= 200 && code < 400 ? Result.Ok : Result.SiteReply, ms) { HttpCode = code };
        }

        internal static Probe WebFailure(WebExceptionStatus status)
        {
            return new Probe(status == WebExceptionStatus.Timeout ? Result.Timeout : Result.Failed) { WebError = status };
        }

        public static Probe Internet()
        {
            var request = CreateRequest();
            var timer = Stopwatch.StartNew();
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return HttpResult((int)response.StatusCode, timer.ElapsedMilliseconds);
                }
            }
            catch (WebException error)
            {
                // HttpWebRequest throws on 4xx/5xx. The server still answered.
                using (var response = error.Response)
                {
                    var http = response as HttpWebResponse;
                    return http != null ? HttpResult((int)http.StatusCode, timer.ElapsedMilliseconds) : WebFailure(error.Status);
                }
            }
        }

        public static Probe Gateway(IPAddress gateway)
        {
            using (var ping = new Ping())
            {
                PingReply reply = ping.Send(gateway, 1200);
                if (reply.Status == IPStatus.Success) return new Probe(Result.Ok, reply.RoundtripTime);
                return new Probe(reply.Status == IPStatus.TimedOut ? Result.Timeout : Result.Failed);
            }
        }
    }

    sealed class Sample
    {
        public DateTime Time = DateTime.Now;
        public Auth Authentication;
        public long AuthStamp;
        public string Adapter = "未识别";
        public bool? Link;
        public bool Matched;
        public string GatewayAddress;
        public Probe Gateway = new Probe(Result.Pending);
        public Probe Dns = new Probe(Result.Pending);
        public Probe Web = new Probe(Result.Pending);
        public double Down = -1, Up = -1;
        public long Wake;
        public string Entry = "正在检查连接入口";
    }

    sealed class Monitor
    {
        Probe.Slot gateway = new Probe.Slot(), dns = new Probe.Slot(), web = new Probe.Slot();
        long previousTime, received, sent, disconnect;
        string path;
        int previousPid;
        long previousWake;
        bool? previousLink;
        readonly bool localOnly;

        public Monitor(bool localOnly) { this.localOnly = localOnly; }

        internal Auth Observe(Session auth, long now, long wake, bool? link)
        {
            // An identified adapter can vanish entirely, e.g. after a dock is unplugged.
            if (auth.Adapter != Guid.Empty && link != true) disconnect = now;
            return auth.Effective(wake, disconnect);
        }

        static NetworkInterface SelectAdapter(Guid id)
        {
            NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
            if (id != Guid.Empty)
                return interfaces.FirstOrDefault(n => String.Equals(n.Id, id.ToString("B"), StringComparison.OrdinalIgnoreCase));
            // Old clients do not expose their adapter. Only show the known model as a candidate.
            var matches = interfaces.Where(n => n.Description.IndexOf("I226-V", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        public Sample Collect(bool refresh)
        {
            var s = new Sample();
            Session auth = Session.Current();
            long now = Session.GetTickCount64();
            s.Wake = Session.WakeTime();
            NetworkInterface nic = SelectAdapter(auth.Adapter);
            IPAddress target = null;
            if (nic != null)
            {
                s.Matched = auth.Adapter != Guid.Empty;
                s.Adapter = nic.Description.Contains("I226-V") ? "Intel I226-V" : nic.Name;
                s.Link = nic.OperationalStatus == OperationalStatus.Up;
                if (s.Link == true)
                {
                    target = nic.GetIPProperties().GatewayAddresses.Select(g => g.Address)
                        .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any));
                    if (target != null) s.GatewayAddress = target.ToString();
                }
            }
            s.Authentication = Observe(auth, now, s.Wake, s.Link);
            s.AuthStamp = auth.Stamp;
            string key = (nic == null ? "" : nic.Id) + "/" + s.GatewayAddress + "/" + s.Authentication;
            if (path != key || previousLink != s.Link || previousWake != s.Wake || previousPid != auth.Pid)
            {
                // Drop all pending results from a previous adapter, session or boot/wake period.
                dns = new Probe.Slot();
                web = new Probe.Slot();
                gateway = new Probe.Slot();
                previousTime = 0;
            }
            path = key;
            previousLink = s.Link;
            previousWake = s.Wake;
            previousPid = auth.Pid;
            if (s.Link == true)
            {
                try
                {
                    var counters = nic.GetIPStatistics();
                    if (previousTime > 0 && now > previousTime && now - previousTime < 5000)
                    {
                        double seconds = (now - previousTime) / 1000.0;
                        s.Down = (counters.BytesReceived - received) / seconds;
                        s.Up = (counters.BytesSent - sent) / seconds;
                    }
                    received = counters.BytesReceived;
                    sent = counters.BytesSent;
                    previousTime = now;
                }
                catch (NetworkInformationException) { previousTime = 0; }
            }
            if (localOnly)
            {
                s.Gateway = s.Dns = s.Web = new Probe(Result.Disabled);
                return s;
            }
            s.Gateway = target == null ? new Probe(Result.Missing) : gateway.Poll(() => Probe.Gateway(target), now, refresh);
            s.Dns = dns.Poll(Probe.DnsLookup, now, refresh);
            s.Web = web.Poll(Probe.Internet, now, refresh);
            return s;
        }
    }
}
