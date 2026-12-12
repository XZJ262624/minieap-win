using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Management;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MiniEapPanel
{
    // Absence is not evidence of a crash. Only arm on a healthy process in this session.
    sealed class ExitWatch : IDisposable
    {
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
        SafeProcessHandle handle;
        MemoryMappedViewAccessor status;
        internal int Pid { get; private set; }

        internal void Track(int pid, long created)
        {
            if (handle != null && pid == Pid && !handle.IsInvalid) return;
            Dispose();
            try
            {
                long start, exit, kernel, user;
                handle = Session.OpenProcess(0x1000, false, pid);
                if (handle.IsInvalid || !Session.GetProcessTimes(handle, out start, out exit, out kernel, out user) ||
                    exit != 0 || (created > 0 && created != start)) { Dispose(); return; }
                if (created > 0)
                {
                    using (var map = MemoryMappedFile.OpenExisting(@"Local\MiniEAP.Status.1." + pid + "." + created,
                        MemoryMappedFileRights.Read)) status = map.CreateViewAccessor(0, 8, MemoryMappedFileAccess.Read);
                }
                Pid = pid;
            }
            catch (Exception) { Dispose(); }
        }

        internal static bool Abnormal(uint code, Auth? final)
        {
            if (final == Auth.Rejected || final == Auth.Unknown || final == Auth.Stale) return false;
            if (code == 1) return final == Auth.Lost;
            return code == 0xC0000005 || code == 0xC0000409 || code == 0xC0000374 || code == 0xC00000FD;
        }

        internal bool Consume(long wake)
        {
            if (handle == null) return false;
            try
            {
                uint code;
                if (!GetExitCodeProcess(handle, out code)) return false;
                if (status == null) return Abnormal(code, null);
                long packed = status.ReadInt64(0);
                Auth state = (Auth)(packed & 255);
                return (packed >> 8) > wake && (state == Auth.Accepted || state == Auth.Lost || state == Auth.Connecting) &&
                    Abnormal(code, state);
            }
            catch (Exception) { return false; }
            finally { Dispose(); }
        }

        public void Dispose()
        {
            if (status != null) status.Dispose();
            if (handle != null) handle.Dispose();
            status = null; handle = null; Pid = 0;
        }
    }

    sealed class Retry
    {
        static readonly long[] Delays = { 15000, 45000, 120000 };
        readonly Queue<long> recent = new Queue<long>();
        long due, expires;
        internal int Attempts { get; private set; }
        internal bool Pending { get { return due > 0; } }
        internal bool Exhausted { get; private set; }

        internal void Reset() { due = expires = Attempts = 0; Exhausted = false; }
        internal void Start(long now)
        {
            if (Pending || Exhausted) return;
            // Keep the rolling budget even if the replacement briefly authenticates,
            // the previous incident is reset, or the user toggles the feature.
            while (recent.Count > 0 && now - recent.Peek() >= 600000) recent.Dequeue();
            Attempts = recent.Count;
            if (Attempts == Delays.Length) { Exhausted = true; return; }
            due = now + Delays[Attempts];
            expires = now + 600000;
        }
        internal bool Take(long now, bool ready, bool busy)
        {
            if (!Pending) return false;
            if (now >= expires || (Attempts == Delays.Length && now >= due && !busy))
            {
                due = 0; Exhausted = true;
                return false;
            }
            if (busy || !ready || now < due || Attempts >= Delays.Length) return false;
            recent.Enqueue(now);
            ++Attempts;
            due = now + (Attempts == Delays.Length ? 30000 : Delays[Attempts]);
            return true;
        }
    }

    // Pure decision logic. The two tasks have independent opt-ins and budgets.
    sealed class RecoveryPlan
    {
        internal readonly Retry Campus = new Retry(), Proxy = new Retry();
        long wake = -1;
        internal void Clear() { Campus.Reset(); Proxy.Reset(); wake = -1; }

        internal bool Observe(Sample s, bool campus, bool proxy, bool campusCrash, bool proxyCrash)
        {
            bool changed = wake != s.Wake;
            if (changed || s.Wake < 0 || s.Now <= 0) Clear();
            wake = s.Wake;
            if (!campus || s.Authentication != Auth.Off) Campus.Reset();
            if (!proxy || s.Proxy.State != ProxyState.Absent || s.Proxy.Running != false) Proxy.Reset();
            if (changed || wake < 0 || s.Now - wake < 30000 || s.Now <= 0) return false;
            if (campus && campusCrash && s.Authentication == Auth.Off) Campus.Start(s.Now);
            if (proxy && proxyCrash && s.Proxy.State == ProxyState.Absent && s.Proxy.Running == false) Proxy.Start(s.Now);
            return true;
        }

        internal static bool ProxyReady(Sample s)
        {
            return s.Authentication == Auth.Accepted && s.AuthStamp > s.Wake && s.Wake >= 0 &&
                s.Matched && s.Link == true && s.Web.State == Result.Ok;
        }
    }

    static class PopCatAction
    {
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);

        internal static string Open(Func<bool> eligible)
        {
            try
            {
                ProxyInfo info = ProxyInfo.Read();
                if (info.Running == true && eligible == null)
                {
                    Process[] processes = Process.GetProcessesByName("PopCat");
                    try
                    {
                        using (var self = Process.GetCurrentProcess())
                        foreach (var p in processes)
                        {
                            if (p.SessionId != self.SessionId || p.MainWindowHandle == IntPtr.Zero) continue;
                            ShowWindowAsync(p.MainWindowHandle, 9);
                            SetForegroundWindow(p.MainWindowHandle);
                            return "已请求显示 PopCat 窗口";
                        }
                        return "PopCat 已运行，请从其托盘菜单重连";
                    }
                    finally { foreach (var p in processes) p.Dispose(); }
                }
                if (info.State != ProxyState.Absent || info.Running != false) return "代理状态有变化，已跳过";
                dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
                scheduler.Connect();
                dynamic task = scheduler.GetFolder(@"\").GetTask("PopCat");
                dynamic definition = task.Definition;
                if (!task.Enabled || !definition.Settings.AllowDemandStart || definition.Actions.Count != 1 ||
                    task.State != 3 || definition.Actions.Item(1).Type != 0) return "PopCat 任务未就绪";
                string path = definition.Actions.Item(1).Path;
                if (!Path.IsPathRooted(path) || !String.Equals(Path.GetFileName(path), "PopCat.exe",
                    StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return "PopCat 任务路径不匹配";
                if (ProxyInfo.Read().Running != false || (eligible != null && !eligible())) return "条件已改变，取消启动";
                task.Run(null);
                return "已请求启动 PopCat，等待新状态";
            }
            catch (Exception) { return "无法使用现有 PopCat 任务"; }
        }
    }

    static class LauncherSignal
    {
        internal static string Key(string sid, int pid, long start)
        {
            return @"Local\MiniEAP.Recovery33." + sid + "." + pid + "." + start;
        }

        // Query the single monitored child, never its command line. Resolve once off
        // the UI thread. A missing parent or unverified start time disables handoff.
        internal static string Find(int child, long born)
        {
            try
            {
                using (var search = new ManagementObjectSearcher(
                    "SELECT ParentProcessId FROM Win32_Process WHERE ProcessId=" + child))
                using (var matches = search.Get())
                foreach (ManagementBaseObject item in matches)
                using (item)
                {
                    int pid = Convert.ToInt32(item["ParentProcessId"]);
                    using (var parent = Session.OpenProcess(0x1000, false, pid))
                    using (var process = Session.OpenProcess(0x1000, false, child))
                    using (var user = WindowsIdentity.GetCurrent())
                    {
                        long start, exit, kernel, system;
                        if (process.IsInvalid || parent.IsInvalid ||
                            !Session.GetProcessTimes(process, out start, out exit, out kernel, out system) ||
                            start != born || exit != 0 ||
                            !Session.GetProcessTimes(parent, out start, out exit, out kernel, out system) ||
                            start > born || exit != 0) return null;
                        return Key(user.User.Value, pid, start);
                    }
                }
            }
            catch (Exception) { }
            return null;
        }
    }

    // Only the persistent live tray creates this controller. No stop/kill, no Resume task.
    sealed class Recovery : IDisposable
    {
        readonly RecoveryPlan plan = new RecoveryPlan();
        readonly ExitWatch campus = new ExitWatch(), proxy = new ExitWatch();
        readonly Journal journal;
        Guid adapter;
        EventWaitHandle release;
        Task<string> binding;
        long listenerLost;
        long wake = -1;
        int revision;
        Task<string> work;
        string result;
        long resultUntil;
        bool enabled, proxyEnabled;
        internal Recovery(Journal journal) { this.journal = journal; }

        internal void Configure(bool allowCampus, bool allowProxy)
        {
            Reset();
            enabled = allowCampus;
            proxyEnabled = allowProxy;
        }

        void DropBinding()
        {
            binding = null;
            if (release != null) release.Dispose();
            release = null;
        }

        void Reset()
        {
            Interlocked.Increment(ref revision);
            plan.Clear();
            campus.Dispose(); proxy.Dispose();
            adapter = Guid.Empty;
            DropBinding();
            listenerLost = 0;
            result = null;
        }

        static bool LinkUp(Guid id)
        {
            try
            {
                return id != Guid.Empty && NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                    String.Equals(n.Id, id.ToString("B"), StringComparison.OrdinalIgnoreCase) &&
                    n.OperationalStatus == OperationalStatus.Up);
            }
            catch (Exception) { return false; }
        }

        void Start(Sample s, bool forProxy)
        {
            int ticket = revision;
            long epoch = s.Wake, at = s.Now;
            Guid id = forProxy ? s.ClientAdapter : adapter;
            journal.Note(s.Time, forProxy ? EventCode.ProxyAttempt : EventCode.CampusAttempt);
            work = Task.Run(() => {
                Func<bool> guard = () => {
                    Session current = Session.Current();
                    bool allowed = forProxy ? current.State == Auth.Accepted && current.Adapter == id &&
                        current.Stamp > epoch && current.Stamp == s.AuthStamp : current.State == Auth.Off;
                    return allowed && LinkUp(id) && Session.GetTickCount64() - at < 5000 &&
                        Session.WakeTime() == epoch && Volatile.Read(ref revision) == ticket;
                };
                if (!guard()) return "状态已变化，已取消恢复";
                return forProxy ? PopCatAction.Open(guard) : Connection.TaskAction(true, guard);
            });
        }

        internal void Observe(Sample s)
        {
            s.CampusRecovery = enabled;
            s.ProxyRecovery = proxyEnabled;
            if (!enabled && !proxyEnabled) return;
            if (wake != s.Wake || s.Wake < 0 || s.Now <= 0)
            {
                Reset(); wake = s.Wake;
                if (wake < 0 || s.Now <= 0) { s.RecoveryText = "等待有效状态"; return; }
            }
            if (work != null && work.IsCompleted)
            {
                result = work.Status == TaskStatus.RanToCompletion ? work.Result : "恢复请求失败";
                resultUntil = s.Now + 12000; work = null;
            }
            bool dc = false, dp = false;
            if (enabled)
            {
                if (binding != null && binding.IsCompleted)
                {
                    if (binding.Status == TaskStatus.RanToCompletion && binding.Result != null)
                    {
                        try { release = new EventWaitHandle(false, EventResetMode.AutoReset, binding.Result); }
                        catch (Exception) { release = null; }
                    }
                    binding = null;
                }
                if (s.Authentication == Auth.Off) dc = campus.Consume(wake);
                else
                {
                    if (campus.Pid != s.ClientPid) DropBinding();
                    if (s.Authentication == Auth.Accepted && s.Matched && s.Link == true && s.AuthStamp > wake &&
                        s.ClientPid > 0 && s.ClientCreated > 0 && s.Entry == Connection.Automatic)
                    {
                        adapter = s.ClientAdapter;
                        bool bind = campus.Pid != s.ClientPid;
                        campus.Track(s.ClientPid, s.ClientCreated);
                        if (bind && campus.Pid == s.ClientPid)
                            binding = Task.Run(() => LauncherSignal.Find(s.ClientPid, s.ClientCreated));
                    }
                    else if (s.Authentication != Auth.Lost && s.Authentication != Auth.Connecting || campus.Pid != s.ClientPid)
                        campus.Dispose();
                }
            }
            if (proxyEnabled)
            {
                if (s.Proxy.State == ProxyState.Absent) dp = proxy.Consume(wake);
                else if (s.Proxy.State == ProxyState.Owned && s.Proxy.Pid > 0)
                {
                    listenerLost = 0;
                    proxy.Track(s.Proxy.Pid, 0);
                }
                else if (s.Proxy.State == ProxyState.NoListener && proxy.Pid != 0)
                {
                    if (listenerLost == 0) listenerLost = s.Now;
                    if (s.Now - listenerLost >= 5000) proxy.Dispose();
                }
                else proxy.Dispose();
            }
            bool limited = plan.Campus.Exhausted || plan.Proxy.Exhausted;
            if (!plan.Observe(s, enabled, proxyEnabled, dc, dp))
            {
                s.RecoveryText = "启动或唤醒保护中";
                return;
            }
            if (dc && plan.Campus.Pending && release != null) release.Set();
            if (plan.Campus.Take(s.Now, plan.Campus.Pending && s.Entry == Connection.Automatic && LinkUp(adapter),
                work != null)) Start(s, false);
            if (plan.Proxy.Take(s.Now, RecoveryPlan.ProxyReady(s), work != null)) Start(s, true);
            if (plan.Campus.Exhausted || plan.Proxy.Exhausted)
            {
                if (!limited)
                {
                    journal.Note(s.Time, EventCode.Exhausted);
                    s.RecoveryNotice = "恢复未完成，已停止重试，请手动检查。";
                }
                s.RecoveryText = "已停止重试，请手动检查";
            }
            else if (work != null) s.RecoveryText = "正在请求恢复";
            else if (result != null && s.Now < resultUntil) s.RecoveryText = result;
            else if (plan.Campus.Pending) s.RecoveryText = "等待恢复 " + plan.Campus.Attempts + "/3，若旧窗口等待关闭请按 Enter";
            else if (plan.Proxy.Pending) s.RecoveryText = "等待校园网及外网，代理已尝试 " + plan.Proxy.Attempts + "/3";
            else if (s.Authentication == Auth.Lost) s.RecoveryText = "认证程序仍在运行，等待自身处理";
            else if (s.Authentication == Auth.Rejected) s.RecoveryText = "服务器拒绝，禁止自动重试";
            else if (s.Authentication == Auth.Off) s.RecoveryText = "没有已确认的异常退出，不启动认证";
            else s.RecoveryText = "监测中，仅处理已确认的异常退出";
        }

        public void Dispose()
        {
            Reset();
        }
    }
}
