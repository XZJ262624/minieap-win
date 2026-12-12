using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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

        public Probe() { } // Read-only tray snapshot deserialization.
        public Probe(Result state, long ms = 0) { State = state; Ms = ms; }

        // Only one outstanding operation per probe, including after a DNS timeout.
        internal sealed class Slot
        {
            Task<Probe> worker;
            long started;
            Probe last;
            bool consumed;
            internal long ResultStart { get; private set; }
            internal bool Launched { get; private set; }
            internal bool Finished { get { return worker != null && worker.IsCompleted; } }
            public Probe Poll(Func<Probe> check, long now, bool refresh, int interval = 15000, bool? pairedStart = null)
            {
                // Deliver the previous result even when the UI missed several ticks.
                bool ready = Finished;
                bool delivered = false;
                if (!consumed && worker != null && (ready || now - started >= 4500))
                {
                    last = ready ? worker.Result : new Probe(Result.Timeout);
                    ResultStart = started;
                    consumed = delivered = true;
                }
                Launched = (worker == null || ready) && (pairedStart ?? (worker == null || refresh || now - started >= interval));
                if (Launched)
                {
                    if (refresh && !delivered) last = null;
                    consumed = false;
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
                return last ?? new Probe(Result.Pending);
            }
        }

        internal const string Site = "www.microsoft.com";
        internal const string Alternate = "www.baidu.com";

        public static Probe DnsLookup()
        {
            var timer = Stopwatch.StartNew();
            IPAddress[] addresses = Dns.GetHostAddresses(Site);
            return new Probe(addresses.Length == 0 ? Result.Failed : Result.Ok, timer.ElapsedMilliseconds);
        }

        internal static HttpWebRequest CreateRequest(string site = Site, int localPort = 0)
        {
            if (site != Site && site != Alternate) throw new ArgumentException("Unknown site");
            var request = (HttpWebRequest)WebRequest.Create("https://" + site + "/");
            request.Proxy = localPort == 0 ? null : new WebProxy("127.0.0.1", localPort);
            request.UseDefaultCredentials = false;
            request.AllowAutoRedirect = false;
            request.Method = "HEAD";
            // An anonymous HEAD can be rejected even when the site is reachable.
            request.UserAgent = "MiniEAP-NetworkPanel/3.3";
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

        public static Probe Internet(string site, int port)
        {
            var request = CreateRequest(site, port);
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
        public Probe Primary, Secondary = new Probe(Result.Disabled);
        public Probe ViaProxy = new Probe(Result.Disabled);
        public bool SameRound;
        public long PrimaryRound, SecondaryRound, Generation;
        public long GatewayRound;
        public Archive Log = new Archive();
        public DeviceList Devices = new DeviceList();
        internal string DeviceNotice;
        internal int ClientPid;
        internal Guid ClientAdapter;
        internal long ClientCreated;
        internal string RecoveryNotice;
        public bool CampusRecovery, ProxyRecovery, Notifications = false;
        public string RecoveryText = "关闭";
        public string Storage = "仅本次";
        public ProxyInfo Proxy = new ProxyInfo();
        public Sharing Share = new Sharing();
        public long Now, LinkBps, TodayIn, TodayOut, TotalIn, TotalOut;
        public bool DailySaved;
        public double[] History = new double[0];
        public int Echoes, LostEchoes;
        public double Jitter = -1;
        public double Down = -1, Up = -1;
        public long Wake;
        public string Entry = "正在检查连接入口";
    }

    sealed class Checks
    {
        readonly Probe.Slot gateway = new Probe.Slot(), dns = new Probe.Slot();
        readonly Probe.Slot second = new Probe.Slot();
        Probe.Slot first = new Probe.Slot();
        readonly QualityWindow quality = new QualityWindow();
        Probe.Slot proxy = new Probe.Slot();
        int owner, port;

        internal static Probe Combine(Probe a, Probe b)
        {
            if (a.State == Result.Ok) return a;
            if (b.State == Result.Ok) return b;
            if (a.State == Result.Pending || b.State == Result.Pending) return new Probe(Result.Pending);
            if (b.State == Result.SiteReply && a.State != Result.SiteReply) return b;
            return a;
        }

        public void Poll(Sample s, bool localOnly, bool refresh, IPAddress target, Func<Probe> resolve,
            Func<IPAddress,Probe> ping, Func<string,int,Probe> head)
        {
            if (localOnly)
            {
                s.Primary = s.Gateway = s.Dns = s.Web = new Probe(Result.Disabled);
                return;
            }
            s.Gateway = target == null ? new Probe(Result.Missing) : gateway.Poll(() => ping(target), s.Now, refresh, 3000);
            if (s.Gateway.State == Result.Ok || s.Gateway.State == Result.Timeout) s.GatewayRound = gateway.ResultStart;
            quality.Observe(s);
            s.Dns = dns.Poll(resolve, s.Now, refresh);
            int endpoint = s.Proxy.State == ProxyState.Owned ? s.Proxy.Port : 0;
            if (owner != s.Proxy.Pid || endpoint != port)
            {
                owner = s.Proxy.Pid;
                port = endpoint;
                proxy = new Probe.Slot();
                // Start the comparison pair together when PopCat changes listener.
                if (endpoint > 0) first = new Probe.Slot();
            }
            s.Primary = first.Poll(() => head(Probe.Site, 0), s.Now, refresh);
            s.Secondary = second.Poll(() => head(Probe.Alternate, 0), s.Now, refresh);
            s.PrimaryRound = first.ResultStart;
            s.SecondaryRound = second.ResultStart;
            s.Web = Combine(s.Primary, s.Secondary);
            if (endpoint > 0)
            {
                // A late proxy can skip a round, but must rejoin the next direct request.
                s.ViaProxy = proxy.Poll(() => head(Probe.Site, endpoint), s.Now, refresh, pairedStart: first.Launched);
                s.SameRound = first.ResultStart == proxy.ResultStart;
            }
        }
    }

    sealed class Monitor
    {
        Checks checks = new Checks();
        readonly TrafficMeter traffic = new TrafficMeter();
        readonly DeviceBook devices = new DeviceBook();
        readonly Sharing.Cache sharing = new Sharing.Cache();
        long disconnect, generation;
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

        public Sample Collect(bool refresh, bool snapshot = false)
        {
            var s = new Sample();
            Session auth = Session.Current();
            long now = s.Now = Session.GetTickCount64();
            s.Wake = Session.WakeTime();
            s.Proxy = ProxyInfo.Read();
            s.Share = sharing.Poll(now, s.Wake, refresh, snapshot);
            NetworkInterface nic = SelectAdapter(auth.Adapter);
            IPAddress target = null;
            if (nic != null)
            {
                s.Matched = auth.Adapter != Guid.Empty;
                s.Adapter = nic.Description.Contains("I226-V") ? "Intel I226-V" : nic.Name;
                s.Link = nic.OperationalStatus == OperationalStatus.Up;
                if (s.Link == true)
                {
                    s.LinkBps = nic.Speed;
                    target = nic.GetIPProperties().GatewayAddresses.Select(g => g.Address)
                        .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any));
                    if (target != null) s.GatewayAddress = target.ToString();
                }
            }
            s.Authentication = Observe(auth, now, s.Wake, s.Link);
            s.ClientPid = auth.Pid;
            s.ClientCreated = auth.Created;
            s.ClientAdapter = auth.Adapter;
            s.Devices = devices.Read(nic == null ? null : nic.Id, now, s.Wake, refresh || snapshot);
            s.AuthStamp = auth.Stamp;
            string key = (nic == null ? "" : nic.Id) + "/" + s.GatewayAddress + "/" + s.Authentication;
            if (path != key || previousLink != s.Link || previousWake != s.Wake || previousPid != auth.Pid)
            {
                // Drop all pending results from a previous adapter, session or boot/wake period.
                checks = new Checks();
                ++generation;
            }
            s.Generation = generation;
            path = key;
            previousLink = s.Link;
            previousWake = s.Wake;
            previousPid = auth.Pid;
            long rx = -1, tx = -1;
            if (s.Link == true)
            {
                try
                {
                    var counters = nic.GetIPStatistics();
                    rx = counters.BytesReceived;
                    tx = counters.BytesSent;
                }
                catch (NetworkInformationException) { /* Wait for the next valid baseline. */ }
            }
            traffic.Observe(s, nic == null ? null : nic.Id, now, rx, tx);
            checks.Poll(s, localOnly, refresh, target, Probe.DnsLookup, Probe.Gateway, Probe.Internet);
            return s;
        }
    }
}
