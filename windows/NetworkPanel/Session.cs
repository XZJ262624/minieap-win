using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace MiniEapPanel
{
    enum Auth { Off, Connecting, Accepted, Rejected, Lost, Unknown, Stale, Unavailable }

    sealed class Session
    {
        public Auth State;
        public long Stamp;
        public Guid Adapter;
        public int Pid;
        internal long Created;

        [DllImport("kernel32.dll")]
        internal static extern long GetTickCount64();

        [DllImport("kernel32.dll")]
        internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        internal static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited,
            out long kernel, out long user);

        [DllImport("powrprof.dll")]
        static extern uint CallNtPowerInformation(int level, IntPtr input, int size, out long output, int length);

        public static long WakeTime()
        {
            long ticks;
            // LastWakeTime uses interrupt time in 100 ns since boot, including sleep.
            return CallNtPowerInformation(14, IntPtr.Zero, 0, out ticks, 8) == 0 ? ticks / 10000 : -1;
        }

        public static Session Current()
        {
            Process[] candidates = Process.GetProcessesByName("minieap-win");
            try
            {
                using (Process self = Process.GetCurrentProcess())
                {
                    Process[] local = candidates.Where(p => p.SessionId == self.SessionId).ToArray();
                    if (candidates.Length == 0) return new Session { State = Auth.Off };
                    if (local.Length != 1) return new Session { State = Auth.Unknown };
                    return Read(local[0]);
                }
            }
            catch (Exception) { return new Session { State = Auth.Unavailable }; }
            finally { foreach (Process p in candidates) p.Dispose(); }
        }

        internal static Session Read(Process process)
        {
            Session result = new Session { Pid = process.Id, State = Auth.Unknown };
            using (var handle = OpenProcess(0x1000, false, result.Pid)) // PROCESS_QUERY_LIMITED_INFORMATION
            {
                long created, exited, kernel, user;
                if (handle.IsInvalid || !GetProcessTimes(handle, out created, out exited, out kernel, out user)) return result;
                if (exited != 0) return new Session { State = Auth.Off };
                try
                {
                    // Same process-lifetime key and x64 layout as win32_compat.c.
                    string name = @"Local\MiniEAP.Status.1." + result.Pid + "." + created;
                    using (var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read))
                    using (var view = map.CreateViewAccessor(0, 46, MemoryMappedFileAccess.Read))
                    {
                        long packed = view.ReadInt64(0);
                        long stamp = packed >> 8;
                        int code = (int)(packed & 255);
                        if (code < 1 || code > 5 || stamp <= 0 || stamp > GetTickCount64()) return result;
                        byte[] id = new byte[38];
                        view.ReadArray(8, id, 0, id.Length);
                        if (!GetProcessTimes(handle, out created, out exited, out kernel, out user) || exited != 0)
                            return new Session { State = Auth.Off };
                        Guid.TryParseExact(Encoding.ASCII.GetString(id), "B", out result.Adapter);
                        result.State = (Auth)code;
                        result.Created = created;
                        result.Stamp = stamp;
                    }
                }
                catch (IOException) { /* Legacy build or process exiting. */ }
                catch (UnauthorizedAccessException) { /* Do not request elevation for monitoring. */ }
            }
            return result;
        }

        public Auth Effective(long wake, long lastDisconnect)
        {
            if (Stamp != 0 && (wake < 0 || Stamp <= Math.Max(wake, lastDisconnect))) return Auth.Stale;
            return State;
        }
    }

    static class Connection
    {
        public const string Automatic = "已开启自动认证";
        internal const string Legacy = "启动器不支持异常交接，请更新脚本";
        const string Description = "Interactive SCNUNET launcher managed by Install-SCNUNETStartupTask.ps1.";
        const string ActionPattern = @"^-NoLogo -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""([^""]+\\Open-SCNUNET\.ps1)"" -LauncherPath ""([^""]+\\Start-SCNUNET\.ps1)""$";

        internal static string LauncherFolder(string arguments)
        {
            Match match = Regex.Match(arguments, ActionPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) return null;
            string folder = Path.GetDirectoryName(match.Groups[2].Value);
            return String.Equals(folder, Path.GetDirectoryName(match.Groups[1].Value),
                StringComparison.OrdinalIgnoreCase) ? folder : null;
        }

        // Interactive requests require a separate Y. Recovery additionally revalidates
        // the auto-connect marker and the monitored process/session just before Run.
        internal static bool SupportsHandoff(string folder)
        {
            try
            {
                if (String.IsNullOrEmpty(folder) || !Regex.IsMatch(folder, @"^[A-Za-z]:\\")) return false;
                var file = new FileInfo(Path.Combine(folder, "Start-SCNUNET.ps1"));
                return file.Exists && file.Length <= 131072 &&
                    File.ReadLines(file.FullName, Encoding.UTF8).Any(line =>
                        line.Contains(@"Local\MiniEAP.Recovery33.$sid.$PID.$born"));
            }
            catch (Exception) { return false; }
        }

        public static string TaskAction(bool run, Func<bool> recovery = null, bool preflight = false)
        {
            try
            {
                dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
                scheduler.Connect();
                dynamic task = scheduler.GetFolder(@"\").GetTask("MiniEAP SCNUNET Startup");
                dynamic definition = task.Definition;
                if (!task.Enabled || definition.RegistrationInfo.Description != Description || definition.Actions.Count != 1)
                    return "连接入口未就绪，请检查登录任务";
                dynamic action = definition.Actions.Item(1);
                string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                string folder = LauncherFolder((string)action.Arguments);
                if (folder == null || !String.Equals(shell, (string)action.Path, StringComparison.OrdinalIgnoreCase))
                    return "入口不匹配，请检查登录任务";
                if ((preflight || recovery != null) && !SupportsHandoff(folder)) return Legacy;
                if (!run)
                    return File.Exists(Path.Combine(folder, "SCNUNET.autoconnect")) ? Automatic : "未检测到自动连接标记";
                if (recovery != null && (task.State != 3 || !definition.Settings.AllowDemandStart ||
                    !File.Exists(Path.Combine(folder, "SCNUNET.autoconnect")) || !recovery()))
                    return "自动认证条件已改变，取消恢复";
                task.Run(null);
                return "已请求打开或激活连接窗口";
            }
            catch (Exception) { return "无法访问连接任务，请检查桌面入口"; }
        }
    }
}
