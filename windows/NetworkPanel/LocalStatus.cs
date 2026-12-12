using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace MiniEapPanel
{
    enum ProxyState { Unknown, Absent, Disabled, Automatic, Other, NoListener, Owned }

    sealed class ProxyInfo
    {
        public ProxyState State;
        public bool? Running;
        [System.Web.Script.Serialization.ScriptIgnore]
        public int Port, Pid;

        // Only literal IPv4 loopback is ever used as a destination. No PAC,
        // remote proxies, credentials, command lines or PopCat configuration.
        internal static int LocalPort(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return 0;
            string endpoint = value.Trim();
            if (endpoint.Contains("="))
            {
                var matches = endpoint.Split(';').Select(s => s.Trim())
                    .Where(s => s.StartsWith("https=", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1) return 0;
                endpoint = matches[0].Substring(6).Trim();
            }
            Match match = Regex.Match(endpoint, @"\A(?:http://)?(?:127\.0\.0\.1|localhost):([0-9]{1,5})/?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            int port;
            return match.Success && Int32.TryParse(match.Groups[1].Value, out port) && port <= 65535 ? port : 0;
        }

        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int length, bool sort, int family, int kind, uint reserved);

        static int ListenerOwner(int port)
        {
            // AF_INET, TCP_TABLE_OWNER_PID_LISTENER. Only inspect local bind and PID.
            int size = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int capacity = size;
                IntPtr table = capacity == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(capacity);
                try
                {
                    uint result = GetExtendedTcpTable(table, ref size, false, 2, 3, 0);
                    if (result == 122 && size >= 4 && size <= 16 * 1024 * 1024) continue;
                    if (result != 0 || capacity < 4) return -1;
                    int count = Marshal.ReadInt32(table);
                    if (count < 0 || count > (capacity - 4) / 24) return -1;
                    int owner = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int row = 4 + 24 * i; // MIB_TCPROW_OWNER_PID
                        int address = Marshal.ReadInt32(table, row + 4);
                        if (address != 0 && address != 0x0100007f) continue;
                        if (Marshal.ReadByte(table, row + 8) * 256 + Marshal.ReadByte(table, row + 9) != port) continue;
                        int pid = Marshal.ReadInt32(table, row + 20);
                        if (owner != 0 && owner != pid) return -1;
                        owner = pid;
                    }
                    return owner;
                }
                finally { if (table != IntPtr.Zero) Marshal.FreeHGlobal(table); }
            }
            return -1;
        }

        internal static ProxyInfo Classify(int[] ids, bool enabled, bool pac, string server, Func<int,int> owner)
        {
            var p = new ProxyInfo { Running = ids.Length > 0 };
            if (ids.Length == 0) p.State = ProxyState.Absent;
            else if (pac) p.State = ProxyState.Automatic;
            else if (!enabled) p.State = ProxyState.Disabled;
            else
            {
                int port = LocalPort(server);
                if (port == 0) p.State = ProxyState.Other;
                else
                {
                    int pid = owner(port);
                    if (pid < 0) p.State = ProxyState.Unknown;
                    else if (pid == 0) p.State = ProxyState.NoListener;
                    else if (!ids.Contains(pid)) p.State = ProxyState.Other;
                    else { p.State = ProxyState.Owned; p.Port = port; p.Pid = pid; }
                }
            }
            return p;
        }

        public static ProxyInfo Read()
        {
            Process[] apps = null;
            try
            {
                apps = Process.GetProcessesByName("PopCat");
                using (var self = Process.GetCurrentProcess())
                using (var settings = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
                {
                    int[] ids = apps.Where(p => p.SessionId == self.SessionId).Select(p => p.Id).ToArray();
                    if (settings == null) return new ProxyInfo { Running = ids.Length > 0 };
                    return Classify(ids, Convert.ToInt32(settings.GetValue("ProxyEnable", 0)) == 1,
                        !String.IsNullOrWhiteSpace(settings.GetValue("AutoConfigURL") as string),
                        settings.GetValue("ProxyServer") as string, ListenerOwner);
                }
            }
            catch (Exception) { return new ProxyInfo(); }
            finally { if (apps != null) foreach (var p in apps) p.Dispose(); }
        }
    }

    enum SharingState { Unknown, Checking, ServiceOff, Off, Incomplete, Enabled, ServiceOnly, ScopeMatch }

    sealed class Sharing
    {
        public SharingState State;
        public string Source, Target;
        public bool? Upstream, Downstream;

        internal static Sharing FromPair(string source, string target, bool? up, bool? down)
        {
            return new Sharing {
                Source = source, Target = target, Upstream = up, Downstream = down,
                State = source == null && target == null ? SharingState.Off :
                    source == null || target == null ? SharingState.Incomplete : SharingState.Enabled
            };
        }

        static object Property(object manager, string property, object connection)
        {
            return manager.GetType().InvokeMember(property, BindingFlags.GetProperty, null, manager, new[] { connection });
        }

        static void Release(object instance)
        {
            if (instance != null && Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
        }

        // A running SharedAccess service and a matching address are only local
        // evidence. The address may be left over from an older ICS configuration.
        internal static Sharing Restricted(string name, bool? link)
        {
            return new Sharing { State = name == null ? SharingState.ServiceOnly : SharingState.ScopeMatch,
                Target = name, Downstream = link };
        }

        static Sharing ScopeHint()
        {
            try
            {
                const string key = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters";
                using (var settings = Registry.LocalMachine.OpenSubKey(key, false))
                {
                    string scope = settings == null ? null : settings.GetValue("ScopeAddress") as string;
                    if (String.IsNullOrEmpty(scope)) return Restricted(null, null);
                    var matches = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.GetIPProperties().UnicastAddresses.Any(ip => ip.Address.ToString() == scope)).ToArray();
                    if (matches.Length == 1)
                        return Restricted(matches[0].Name, matches[0].OperationalStatus == OperationalStatus.Up);
                }
            }
            catch (Exception) { /* Do not prompt for elevation. */ }
            return Restricted(null, null);
        }

        public static Sharing Read()
        {
            object manager = null, connections = null;
            bool serviceRunning = false;
            try
            {
                using (var service = new ServiceController("SharedAccess"))
                {
                    if (service.Status != ServiceControllerStatus.Running)
                        return new Sharing { State = SharingState.ServiceOff };
                    serviceRunning = true;
                }
                // Query the ICS public/private pair, not an assumed subnet or an adapter name.
                manager = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.HNetShare", true));
                connections = ((dynamic)manager).EnumEveryConnection;
                var adapters = NetworkInterface.GetAllNetworkInterfaces();
                string[] names = new string[2];
                bool?[] links = new bool?[2];
                foreach (object connection in (IEnumerable)connections)
                {
                    object config = null, properties = null;
                    try
                    {
                        config = Property(manager, "INetSharingConfigurationForINetConnection", connection);
                        if (!(bool)((dynamic)config).SharingEnabled) continue;
                        int role = (int)((dynamic)config).SharingConnectionType;
                        if (role < 0 || role > 1 || names[role] != null) return new Sharing();
                        properties = Property(manager, "NetConnectionProps", connection);
                        names[role] = (string)((dynamic)properties).Name;
                        var nic = adapters.FirstOrDefault(n => n.Name == names[role]);
                        if (nic != null) links[role] = nic.OperationalStatus == OperationalStatus.Up;
                    }
                    finally { Release(properties); Release(config); Release(connection); }
                }
                return FromPair(names[0], names[1], links[0], links[1]);
            }
            catch (Exception) { return serviceRunning ? ScopeHint() : new Sharing(); }
            finally { Release(connections); Release(manager); }
        }

        // Slow or unavailable COM providers must not stall the one-second monitor.
        internal sealed class Cache
        {
            Task<Sharing> worker;
            Sharing last = new Sharing { State = SharingState.Checking };
            long start, generation;

            public Sharing Poll(long now, long wake, bool force, bool snapshot)
            {
                if (generation != wake) last = new Sharing { State = SharingState.Checking };
                if (worker == null || (worker.IsCompleted && (generation != wake || force || now - start >= 30000)))
                {
                    generation = wake;
                    start = now;
                    worker = Task.Run((Func<Sharing>)Read);
                }
                if (snapshot) worker.Wait(2500);
                if (worker.IsCompleted && generation == wake) last = worker.Result;
                else if (snapshot || now - start > 5000) last = new Sharing();
                return last;
            }
        }
    }
}
