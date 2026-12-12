using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace MiniEapPanel
{
    sealed class TrayFrame
    {
        public Mode Mode { get; set; }
        public Sample Data { get; set; }
        public string[] Events { get; set; }
        public Page Page { get; set; }
        public int Selection { get; set; }
    }

    // One live collector per user and desktop session, irrespective of launch order.
    // The only cross-launch requests are page selections. No arbitrary keystrokes.
    sealed class PanelInstance : IDisposable
    {
        readonly EventWaitHandle[] pages = new EventWaitHandle[Enum.GetValues(typeof(Page)).Length];
        readonly EventWaitHandle standalone;
        internal readonly bool First;
        internal bool ConsoleRunning { get { return standalone.WaitOne(0); } }

        internal PanelInstance(Mode mode, bool console, string isolatedName = null)
        {
            string name = isolatedName;
            if (name == null)
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    name = @"Local\MiniEAP.NetworkTray.3." + identity.User.Value + "." + mode;
            pages[0] = new EventWaitHandle(false, EventResetMode.AutoReset, name, out First);
            for (int i = 1; i < pages.Length; ++i)
                pages[i] = new EventWaitHandle(false, EventResetMode.AutoReset, name + "." + i);
            standalone = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".Console");
            if (First && console) standalone.Set();
        }

        internal void Request(Page page) { pages[(int)page].Set(); }
        internal Page? Take()
        {
            int index = WaitHandle.WaitAny(pages, 0);
            return index == WaitHandle.WaitTimeout ? (Page?)null : (Page)index;
        }

        public void Dispose()
        {
            foreach (var item in pages) item.Dispose();
            standalone.Dispose();
        }
    }

    // A viewer only reads bounded snapshots. Its sole outbound signal is refresh.
    // A random map is scoped to this logon session, with access for this user.
    sealed class TrayLink : IDisposable
    {
        const int Capacity = 262144;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = Capacity * 2, RecursionLimit = 16 };
        MemoryMappedFile map;
        MemoryMappedViewAccessor view;
        Mutex gate;
        EventWaitHandle refresh;
        Process owner;
        int seen;
        internal readonly string Token;

        internal TrayLink(string token = null, int pid = 0)
        {
            Guid id;
            bool publish = token == null;
            if (publish) id = Guid.NewGuid();
            else if (!Guid.TryParseExact(token, "N", out id)) throw new ArgumentException("Invalid viewer token");
            Token = id.ToString("N");
            string name = @"Local\MiniEAP.View.3." + Token;
            try
            {
                if (publish)
                {
                    var security = new MemoryMappedFileSecurity();
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                        security.AddAccessRule(new AccessRule<MemoryMappedFileRights>(
                            identity.User, MemoryMappedFileRights.FullControl, AccessControlType.Allow));
                    map = MemoryMappedFile.CreateNew(name, Capacity, MemoryMappedFileAccess.ReadWrite,
                        MemoryMappedFileOptions.None, security, HandleInheritability.None);
                    gate = new Mutex(false, name + ".Lock");
                    refresh = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Refresh");
                }
                else
                {
                    owner = Process.GetProcessById(pid);
                    if (owner.HasExited || owner.Handle == IntPtr.Zero) throw new IOException();
                    map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
                    gate = Mutex.OpenExisting(name + ".Lock");
                    refresh = EventWaitHandle.OpenExisting(name + ".Refresh", EventWaitHandleRights.Modify);
                }
                view = map.CreateViewAccessor(0, Capacity, publish ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
            }
            catch { Dispose(); throw; }
        }

        internal bool Closed { get { return owner != null && owner.HasExited; } }
        internal void RequestRefresh() { refresh.Set(); }
        internal bool TakeRefresh() { return refresh.WaitOne(0); }

        bool Enter()
        {
            try { return gate.WaitOne(15); }
            catch (AbandonedMutexException) { return true; }
        }

        internal bool Publish(TrayFrame frame)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(frame));
            if (bytes.Length > Capacity - 8 || !Enter()) return false;
            try
            {
                view.WriteArray(8, bytes, 0, bytes.Length);
                view.Write(4, bytes.Length);
                view.Write(0, ++seen);
                return true;
            }
            finally { gate.ReleaseMutex(); }
        }

        internal TrayFrame Read(Mode expected)
        {
            if (view.ReadInt32(0) == seen || !Enter()) return null;
            byte[] bytes;
            try
            {
                int size = view.ReadInt32(4);
                if (size <= 0 || size > Capacity - 8) throw new InvalidDataException();
                bytes = new byte[size];
                view.ReadArray(8, bytes, 0, size);
                seen = view.ReadInt32(0);
            }
            finally { gate.ReleaseMutex(); }
            var frame = json.Deserialize<TrayFrame>(Encoding.UTF8.GetString(bytes));
            if (frame.Mode != expected) throw new InvalidDataException("Viewer mode mismatch");
            if (frame.Data != null) frame.Data.Time = frame.Data.Time.ToLocalTime();
            return frame;
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int action);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        internal static void FocusConsole()
        {
            IntPtr window = GetConsoleWindow();
            IntPtr root = GetAncestor(window, 3);
            if (root != IntPtr.Zero) window = root;
            if (window == IntPtr.Zero || !IsWindowVisible(window)) return;
            if (IsIconic(window)) ShowWindowAsync(window, 9);
            SetForegroundWindow(window);
        }

        public void Dispose()
        {
            if (view != null) view.Dispose();
            if (map != null) map.Dispose();
            if (refresh != null) refresh.Dispose();
            if (gate != null) gate.Dispose();
            if (owner != null) owner.Dispose();
        }
    }
}
