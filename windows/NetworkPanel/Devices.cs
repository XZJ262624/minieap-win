using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MiniEapPanel
{
    enum Reach { Unknown, Local, Cached, Reachable, Unreachable, Conflict, NoInterface }

    sealed class Device
    {
        public string Address, Name, RegisteredMac, ObservedMac, Alias, Last;
        public Reach State;
        public int Index;
        internal string Identity()
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Address + "|" + RegisteredMac + "|" + Name)))
                    .Replace("-", "");
        }
        internal string Copy(bool ssh)
        {
            if (!DeviceBook.Private(Address)) return null;
            if (!ssh) return Address;
            if (State == Reach.Conflict || State == Reach.NoInterface || State == Reach.Local || Index <= 0) return null;
            return "ssh " + (DeviceBook.SafeAlias(Alias) ? Alias : Address);
        }
        internal string Status()
        {
            switch (State)
            {
                case Reach.Local: return "本机";
                case Reach.Reachable: return "可达";
                case Reach.Unreachable: return "不可达";
                case Reach.Conflict: return "地址待核实";
                case Reach.NoInterface: return "接口未匹配";
                case Reach.Cached: return "仅缓存";
                default: return "未观察到";
            }
        }
    }

    sealed class DeviceList
    {
        public string Summary = "未载入本机设备目录";
        public Device[] Items = new Device[0];
        internal static DeviceList Demo()
        {
            return new DeviceList { Summary = "模拟开发网口  已登记 3 台", Items = new[] {
                new Device { Address = "192.0.2.10", Name = "开发主机", State = Reach.Local, Last = "今天 09:12" },
                new Device { Address = "192.0.2.11", Name = "开发板 A", State = Reach.Reachable, Alias = "demo-a",
                    ObservedMac = "02-00-00-00-00-11", Last = "今天 09:11" },
                new Device { Address = "192.0.2.12", Name = "开发板 B", State = Reach.Conflict, Last = "昨天 14:30" }
            }};
        }
    }

    sealed class DeviceBook
    {
        internal sealed class Port
        {
            internal int Index;
            internal string Address, Mac, Mask;
        }
        internal sealed class Neighbor
        {
            internal int Index, State;
            internal string Address, Mac;
        }

        const string FileName = "ethernet3_device_inventory.txt";
        readonly Dictionary<string,string> observed = new Dictionary<string,string>();
        DeviceList latest;
        long last, wake;
        string campus;

        internal static bool Private(string address)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(address, out ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != address)
                return false;
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
        }

        internal static bool SafeAlias(string text)
        {
            return !String.IsNullOrEmpty(text) && Regex.IsMatch(text, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,47}\z");
        }

        static string Mac(string value)
        {
            if (String.IsNullOrEmpty(value) || value == "-") return null;
            string mac = value.ToUpperInvariant().Replace(':','-');
            return Regex.IsMatch(mac, @"\A[0-9A-F]{2}(-[0-9A-F]{2}){5}\z") && mac != "00-00-00-00-00-00" ? mac : null;
        }

        internal static Device[] Parse(IEnumerable<string> lines)
        {
            var records = new Dictionary<string,Device>();
            foreach (string line in lines.Skip(1))
            {
                string[] fields = line.Split('|').Select(x => x.Trim()).ToArray();
                if (fields.Length != 5 || !Private(fields[0]) || fields[1].Length == 0 || fields[1].Length > 80 ||
                    fields[1].Any(Char.IsControl)) continue;
                if (records.ContainsKey(fields[0])) { records[fields[0]].State = Reach.Conflict; continue; }
                var d = new Device { Address = fields[0], Name = fields[1], RegisteredMac = Mac(fields[2]) };
                if (fields[2] != "-" && d.RegisteredMac == null) d.State = Reach.Conflict;
                const string prefix = "SSH 别名 ";
                if (fields[3].StartsWith(prefix, StringComparison.Ordinal))
                {
                    string alias = fields[3].Substring(prefix.Length);
                    if (SafeAlias(alias)) d.Alias = alias;
                }
                records.Add(d.Address, d);
            }
            return records.Values.OrderBy(d => BitConverter.ToString(IPAddress.Parse(d.Address).GetAddressBytes())).Take(32).ToArray();
        }

        static bool OnLink(Port port, string address)
        {
            byte[] own = IPAddress.Parse(port.Address).GetAddressBytes(), mask = IPAddress.Parse(port.Mask).GetAddressBytes(),
                target = IPAddress.Parse(address).GetAddressBytes();
            bool network = true, broadcast = true;
            for (int i = 0; i < 4; ++i)
            {
                if ((own[i] & mask[i]) != (target[i] & mask[i])) return false;
                network &= (target[i] & ~mask[i]) == 0;
                broadcast &= (target[i] | mask[i]) == 255;
            }
            return !network && !broadcast;
        }

        internal DeviceList Resolve(Device[] list, Port[] ports, Neighbor[] table)
        {
            var result = new DeviceList { Items = list };
            // Only a physical interface whose own registered IP/MAC agrees with the directory
            // can anchor an observation. Do not borrow a neighbor from a VPN or the campus NIC.
            var known = ports.Where(p => list.Any(d => d.Address == p.Address && d.RegisteredMac != null &&
                d.RegisteredMac == p.Mac && d.State != Reach.Conflict)).ToArray();
            foreach (Device d in list)
            {
                if (d.State == Reach.Conflict) continue;
                var paths = known.Where(p => OnLink(p, d.Address)).ToArray();
                if (paths.Length != 1)
                {
                    d.State = paths.Length > 1 || ports.Any(p => p.Address == d.Address && p.Mac != d.RegisteredMac)
                        ? Reach.Conflict : Reach.NoInterface;
                    continue;
                }
                Port port = paths[0];
                d.Index = port.Index;
                if (ports.Any(p => p.Address == d.Address && p != port)) { d.State = Reach.Conflict; continue; }
                if (port.Address == d.Address) { d.State = Reach.Local; d.ObservedMac = port.Mac; continue; }
                var entries = table.Where(n => n.Address == d.Address && n.Index == port.Index).ToArray();
                string[] macs = entries.Select(n => Mac(n.Mac)).Where(m => m != null).Distinct().ToArray();
                d.ObservedMac = macs.FirstOrDefault();
                string key = port.Index + "/" + d.Address;
                string prior;
                if (macs.Length > 1 || (d.ObservedMac != null && (d.RegisteredMac != null ?
                    d.RegisteredMac != d.ObservedMac : observed.TryGetValue(key, out prior) && prior != d.ObservedMac)))
                {
                    d.State = Reach.Conflict;
                    continue;
                }
                if (d.ObservedMac != null) observed[key] = d.ObservedMac;
                if (entries.Any(n => n.State == 5) && d.ObservedMac != null) d.State = Reach.Reachable;
                else if (entries.Any(n => n.State == 0)) d.State = Reach.Unreachable;
                else if (entries.Length > 0) d.State = Reach.Cached;
            }
            result.Summary = "已登记 " + list.Length + "  可达 " + list.Count(x => x.State == Reach.Reachable) +
                "  待核实 " + list.Count(x => x.State == Reach.Conflict) + (known.Length == 0 ? "  未匹配开发网口" : "  仅本机邻居表");
            return result;
        }

        [DllImport("iphlpapi.dll")] static extern uint GetIpNetTable2(ushort family, out IntPtr table);
        [DllImport("iphlpapi.dll")] static extern void FreeMibTable(IntPtr table);
        [DllImport("iphlpapi.dll")] static extern uint GetBestInterface(uint address, out int index);

        static Neighbor[] ReadNeighbors()
        {
            IntPtr table;
            if (GetIpNetTable2(2, out table) != 0 || table == IntPtr.Zero) throw new IOException();
            try
            {
                // Windows SDK x64 MIB_IPNET_TABLE2.Table at 8, MIB_IPNET_ROW2 stride 88.
                int count = Marshal.ReadInt32(table);
                if (count < 0 || count > 65536) throw new InvalidDataException();
                var rows = new List<Neighbor>();
                for (int i = 0; i < count; i++)
                {
                    IntPtr row = IntPtr.Add(table, 8 + 88*i);
                    if (Marshal.ReadInt16(row) != 2) continue;
                    var ip = new IPAddress((long)(uint)Marshal.ReadInt32(row, 4));
                    string mac = null;
                    if (Marshal.ReadInt32(row, 72) == 6)
                    {
                        var bytes = new byte[6];
                        Marshal.Copy(IntPtr.Add(row, 40), bytes, 0, 6);
                        mac = BitConverter.ToString(bytes);
                    }
                    rows.Add(new Neighbor { Address = ip.ToString(), Index = Marshal.ReadInt32(row, 28),
                        State = Marshal.ReadInt32(row, 76), Mac = mac });
                }
                return rows.ToArray();
            }
            finally { FreeMibTable(table); }
        }

        static Port[] Ports(string exclude)
        {
            var result = new List<Port>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (String.Equals(nic.Id, exclude, StringComparison.OrdinalIgnoreCase) || nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet && nic.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet) continue;
                var info = nic.GetIPProperties();
                foreach (var ip in info.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork))
                    result.Add(new Port { Address = ip.Address.ToString(), Index = info.GetIPv4Properties().Index,
                        Mask = ip.IPv4Mask.ToString(), Mac = BitConverter.ToString(nic.GetPhysicalAddress().GetAddressBytes()) });
            }
            return result.ToArray();
        }

        static string Locate()
        {
            string folder = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = { Path.Combine(folder, FileName), Path.Combine(folder, "..", "..", FileName),
                Path.Combine(Journal.Folder, FileName) };
            return candidates.FirstOrDefault(File.Exists);
        }

        internal DeviceList Read(string exclude, long now, long wakeTime, bool force)
        {
            if (latest != null && !force && wake == wakeTime && campus == exclude && now - last < 10000) return latest;
            if (wake != wakeTime || campus != exclude) observed.Clear();
            last = now; wake = wakeTime; campus = exclude;
            try
            {
                string path = Locate();
                if (path == null) return latest = new DeviceList { Summary = "未找到 " + FileName };
                if (new FileInfo(path).Length > 65536) throw new InvalidDataException();
                var devices = Parse(File.ReadLines(path, Encoding.UTF8));
                return latest = Resolve(devices, Ports(exclude), ReadNeighbors());
            }
            catch (Exception) { return latest = new DeviceList { Summary = "无法读取设备目录或本机邻居表" }; }
        }

        // Explicit G only. Re-read the binding and route just before one ICMP echo.
        internal static string Measure(Device selected)
        {
            if (selected == null || selected.Copy(true) == null) return "目标未核实，已跳过";
            try
            {
                var session = Session.Current();
                var fresh = new DeviceBook().Read(session.Adapter.ToString("B"), Session.GetTickCount64(), Session.WakeTime(), true);
                Device current = fresh.Items.SingleOrDefault(d => d.Address == selected.Address && d.Index == selected.Index);
                int index;
                if (current == null || current.Copy(true) == null || current.Identity() != selected.Identity() ||
                    (selected.ObservedMac != null && selected.ObservedMac != current.ObservedMac) ||
                    GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse(selected.Address).GetAddressBytes(), 0), out index) != 0 ||
                    index != selected.Index) return "接口或映射已变化，已取消";
                var echo = Probe.Gateway(IPAddress.Parse(selected.Address));
                return selected.Address + (echo.State == Result.Ok ? "  延迟 " + echo.Ms + " ms" : "  本次未回应");
            }
            catch (Exception) { return "单次测量未完成"; }
        }
    }
}
