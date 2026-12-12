using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace MiniEapPanel
{
    static class TrayProgram
    {
        [STAThread]
        static int Main(string[] args)
        {
            Mode mode = Mode.Live;
            bool save = true;
            string scenario = "ok";
            if (args.Length == 1 && args[0] == "--local") mode = Mode.Local;
            else if (args.Length == 1 && args[0] == "--no-save") save = false;
            else if (args.Length >= 1 && args.Length <= 2 && args[0] == "--demo")
            {
                mode = Mode.Demo;
                if (args.Length == 2) scenario = args[1];
                if (Program.Example(scenario) == null) return 2;
            }
            else if (args.Length != 0) return 2;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                using (var activate = new PanelInstance(mode, false))
                {
                    if (!activate.First)
                    {
                        activate.Request(Page.Home);
                        if (activate.ConsoleRunning)
                            MessageBox.Show("独立面板已在监测。请先按 Q 退出独立面板，再启动托盘。", "Windows 智能网络管家");
                        return 0;
                    }
                    using (var tray = new TrayContext(mode, scenario, save, activate))
                        Application.Run(tray);
                }
                return 0;
            }
            catch (Exception)
            {
                MessageBox.Show("管家启动失败。请确认当前用户可访问程序目录，并检查是否已有其他权限的实例。",
                    "Windows 智能网络管家", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return 1;
            }
        }
    }

    sealed class TrayContext : ApplicationContext
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

        readonly Mode mode;
        readonly bool preferences;
        readonly Feed feed;
        readonly Panel history;
        readonly PanelInstance activate;
        readonly TrayLink link = new TrayLink();
        readonly TrayFrame frame = new TrayFrame { Events = new string[0] };
        readonly Alerts alerts = new Alerts();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem settings = new ToolStripMenuItem("设置");
        readonly ToolStripMenuItem status = new ToolStripMenuItem { Enabled = false };
        readonly ToolStripMenuItem notify = new ToolStripMenuItem("异常与恢复通知");
        readonly ToolStripMenuItem startup = new ToolStripMenuItem("登录时启动网络管家");
        readonly ToolStripMenuItem campus = new ToolStripMenuItem("异常退出后恢复校园网");
        readonly ToolStripMenuItem proxy = new ToolStripMenuItem("异常退出后启动 PopCat");
        readonly ToolStripMenuItem pause = new ToolStripMenuItem("暂停恢复至手动恢复或退出管家");
        readonly Recovery recovery;
        readonly NotifyIcon icon = new NotifyIcon();
        readonly Timer timer = new Timer { Interval = 200 };
        readonly int pid;
        readonly Icon[] icons = new Icon[4];
        Process viewer;
        Page notificationPage;
        bool pending, disposed;

        static Icon MakeIcon(Light state)
        {
            Color[] colors = { Color.FromArgb(94, 112, 133), Color.FromArgb(0, 146, 96),
                Color.FromArgb(212, 125, 0), Color.FromArgb(206, 47, 65) };
            using (var image = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(image))
            using (var brush = new SolidBrush(colors[(int)state]))
            using (var pen = new Pen(Color.White, 3.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(brush, 1, 1, 30, 30);
                g.DrawEllipse(Pens.White, 1, 1, 30, 30);
                if (state == Light.Good)
                    g.DrawLines(pen, new[] { new Point(8,16), new Point(14,22), new Point(24,10) });
                else if (state == Light.Disconnected)
                {
                    g.DrawLine(pen, 10, 10, 22, 22);
                    g.DrawLine(pen, 10, 22, 22, 10);
                }
                else if (state == Light.Attention)
                {
                    g.DrawLine(pen, 16, 8, 16, 17);
                    g.FillEllipse(Brushes.White, 14, 21, 4, 4);
                }
                else for (int x = 7; x <= 21; x += 7) g.FillEllipse(Brushes.White, x, 14, 4, 4);
                IntPtr handle = image.GetHicon();
                try { return (Icon)Icon.FromHandle(handle).Clone(); }
                finally { DestroyIcon(handle); }
            }
        }

        internal TrayContext(Mode mode, string scenario, bool save, PanelInstance activate, bool visible = true)
        {
            this.mode = mode;
            frame.Mode = mode;
            this.activate = activate;
            preferences = mode == Mode.Live && save;
            using (var self = Process.GetCurrentProcess()) pid = self.Id;
            feed = new Feed(mode, scenario, save);
            if (preferences) recovery = new Recovery(feed.JournalStore);
            history = new Panel(mode);
            for (int i = 0; i < icons.Length; ++i) icons[i] = MakeIcon((Light)i);

            menu.Items.Add(status);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开网络面板", null, delegate { Open(Page.Home); });
            menu.Items.Add("立即检测", null, delegate { feed.Refresh(); });
            menu.Items.Add(mode == Mode.Live ? "校园网诊断（按 C 连接）" : "校园网诊断", null, delegate { Open(Page.Diagnostics); });
            menu.Items.Add("PopCat 代理", null, delegate { Open(Page.Proxy); });
            menu.Items.Add("网络共享", null, delegate { Open(Page.Sharing); });
            menu.Items.Add("流量与质量统计", null, delegate { Open(Page.Statistics); });
            menu.Items.Add("历史事件与导出", null, delegate { Open(Page.History); });
            menu.Items.Add("局域网设备", null, delegate { Open(Page.Devices); });
            menu.Items.Add(new ToolStripSeparator());
            settings.DropDownItems.Add("设置与恢复状态", null, delegate { Open(Page.Settings); });
            settings.DropDownItems.Add(notify);
            settings.DropDownItems.Add(startup);
            settings.DropDownItems.Add(new ToolStripSeparator());
            settings.DropDownItems.Add(campus);
            settings.DropDownItems.Add(proxy);
            settings.DropDownItems.Add(pause);
            campus.Enabled = proxy.Enabled = pause.Enabled = preferences;
            if (preferences)
            {
                campus.Checked = TraySettings.RecoveryEnabled(false);
                proxy.Checked = TraySettings.RecoveryEnabled(true);
                recovery.Configure(campus.Checked, proxy.Checked);
                campus.Click += delegate { ToggleRecovery(campus); };
                proxy.Click += delegate { ToggleRecovery(proxy); };
                pause.Click += delegate {
                    pause.Checked = !pause.Checked;
                    recovery.Configure(!pause.Checked && campus.Checked, !pause.Checked && proxy.Checked);
                    if (pause.Checked) feed.JournalStore.Note(DateTime.Now, EventCode.Paused);
                    feed.Refresh();
                };
            }
            notify.Checked = mode == Mode.Live && TraySettings.Notifications();
            notify.Enabled = mode == Mode.Live;
            startup.Enabled = preferences;
            settings.DropDownOpening += delegate { UpdateStartup(); };
            notify.Click += delegate {
                if (preferences && !TraySettings.SetNotifications(!notify.Checked))
                {
                    Warning("无法保存通知设置，本次未更改。");
                    return;
                }
                alerts.Clear();
                notify.Checked = !notify.Checked;
            };
            startup.Click += delegate {
                if (!preferences) return;
                if (!TraySettings.SetStartup(Application.ExecutablePath, !startup.Checked))
                    Warning("无法更新登录启动项，已有冲突项会保留。");
                UpdateStartup();
            };
            menu.Items.Add(settings);
            menu.Items.Add("退出网络管家", null, delegate { ExitThread(); });
            icon.ContextMenuStrip = menu;
            icon.MouseDoubleClick += delegate(object sender, MouseEventArgs e) {
                if (e.Button == MouseButtons.Left) Open(Page.Home);
            };
            icon.BalloonTipClicked += delegate { Open(notificationPage); };
            UpdateIcon(null);
            icon.Visible = visible;
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Tick();
        }

        void ToggleRecovery(ToolStripMenuItem item)
        {
            bool isProxy = item == proxy;
            if (!isProxy && !item.Checked)
            {
                string ready = Connection.TaskAction(false, preflight: true);
                if (ready != Connection.Automatic)
                {
                    Warning(ready + "。本次未开启校园网恢复。请核实登录任务目录中的 Start-SCNUNET.ps1 和自动连接标记。");
                    return;
                }
            }
            if (!item.Checked && MessageBox.Show(isProxy ?
                "已确认 PopCat 崩溃且校园网恢复后，允许调用已有 PopCat 任务吗？不会停止运行中的代理。" :
                "仅在已认证进程异常退出后调用已有自动认证任务。请先确认已使用配套启动脚本。启用此功能吗？",
                "启用自动恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes) return;
            if (!TraySettings.SetRecovery(isProxy, !item.Checked)) { Warning("设置未保存，请检查当前用户权限。"); return; }
            item.Checked = !item.Checked;
            recovery.Configure(!pause.Checked && campus.Checked, !pause.Checked && proxy.Checked);
            feed.Refresh();
        }

        void UpdateStartup()
        {
            if (!preferences) return;
            StartupState state = TraySettings.GetStartup(Application.ExecutablePath);
            startup.Checked = state == StartupState.On;
            startup.Enabled = state == StartupState.Off || state == StartupState.On;
            startup.Text = state == StartupState.Conflict ? "登录启动项冲突，已保留原值" :
                state == StartupState.Unavailable ? "无法读取登录启动项" : "登录时启动网络管家";
        }

        static void Warning(string message)
        {
            MessageBox.Show(message, "Windows 智能网络管家", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void UpdateIcon(Sample sample)
        {
            var health = TrayHealth.Evaluate(sample);
            Icon next = icons[(int)health.Color];
            if (icon.Icon != next) icon.Icon = next;
            string label = mode == Mode.Demo ? "模拟" : mode == Mode.Local ? "只读" : "网络管家";
            string text = label + " · " + health.Text;
            if (icon.Text != text) { status.Text = text; icon.Text = text; }
        }

        internal string Status { get { return icon.Text; } }
        internal int ViewerId { get { return viewer == null || viewer.HasExited ? 0 : viewer.Id; } }
        internal string ViewArguments { get { return "--tray-view " + link.Token + " " + pid + " " + mode; } }

        void Open(Page target)
        {
            frame.Page = target;
            ++frame.Selection;
            try
            {
                if (viewer != null && !viewer.HasExited)
                {
                    AllowSetForegroundWindow(viewer.Id);
                    pending = !link.Publish(frame);
                    return;
                }
                pending = !link.Publish(frame);
                if (viewer != null) { viewer.Dispose(); viewer = null; }
                string folder = AppDomain.CurrentDomain.BaseDirectory;
                string path = Path.Combine(folder, "NetworkPanel.exe");
                if (!File.Exists(path)) throw new FileNotFoundException();
                viewer = Process.Start(new ProcessStartInfo(path, ViewArguments) {
                    UseShellExecute = true, WorkingDirectory = folder,
                    WindowStyle = icon.Visible ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
                });
            }
            catch (Exception)
            {
                if (!icon.Visible) throw;
                Warning("无法打开面板，请确认同目录下有配套的 NetworkPanel.exe。");
            }
        }

        void Tick()
        {
            Page? request = activate.Take();
            if (request.HasValue) Open(request.Value);
            if (link.TakeRefresh()) feed.Refresh();
            Sample sample = feed.Poll();
            if (sample != null)
            {
                sample.Notifications = notify.Checked;
                if (recovery != null) recovery.Observe(sample);
                if (pause.Checked) sample.RecoveryText = "已暂停，托盘设置中可恢复";
                history.Update(sample);
                frame.Data = sample;
                frame.Events = history.Recent;
                UpdateIcon(sample);
                if (notify.Checked)
                {
                    Notice notice = alerts.Observe(sample);
                    if (sample.RecoveryNotice != null) notice = new Notice(sample.RecoveryNotice, false, Page.Settings);
                    if (notice == null && sample.DeviceNotice != null) notice = new Notice(sample.DeviceNotice, false, Page.Devices);
                    if (notice != null)
                    {
                        notificationPage = notice.Page;
                        icon.ShowBalloonTip(5000, notice.Recovered ? "网络管家 · 恢复" : "网络管家 · 需要注意",
                            notice.Text, notice.Recovered ? ToolTipIcon.Info : ToolTipIcon.Warning);
                    }
                }
                pending = true;
            }
            // Idle monitoring does not need to serialize a snapshot. Open()
            // always publishes the latest frame before starting a new viewer.
            if (pending && (!icon.Visible || ViewerId != 0)) pending = !link.Publish(frame);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                timer.Stop();
                timer.Dispose();
                icon.Visible = false;
                icon.Dispose();
                menu.Dispose();
                foreach (var image in icons) image.Dispose();
                if (viewer != null) viewer.Dispose();
                link.Dispose();
                if (recovery != null) recovery.Dispose();
                feed.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
