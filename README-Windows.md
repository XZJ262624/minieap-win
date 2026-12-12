# MiniEAP on Windows 11 x64

本工程已接入完整 MiniEAP、EAP-MD5、RJv3 和 printer 插件。Windows 仅注册 `libpcap` 网络模块，通过 Npcap 收发 EAPOL；不编译 Linux raw socket 或 BSD BPF 后端。

## 编译

需要 Visual Studio 2022 的 C++ 桌面开发组件、MSVC v143、Windows SDK，以及已安装的 Npcap Runtime。仓库的 `third_party/npcap-sdk` 提供头文件和 x64 导入库。

在项目目录的 PowerShell 中执行：

```powershell
.\build-windows.ps1 -Configuration Debug -Rebuild
```

或在 Visual Studio 打开 `minieap-win.sln`，选择 **Debug / x64** 后重新生成解决方案。输出为 `x64\Debug\minieap-win.exe`，日志为 `port-validation\Debug-x64-build.log`。Release 可用同一脚本指定 `-Configuration Release`。

真正入口是 `src/minieap/minieap.c`。根目录原有 `main.c` 是早期网卡枚举样例，保留作为参考，不参与构建。不要将它再次加入编译，否则会出现重复 main。

工程使用 C11、UTF-8 源码、ANSI `getopt_long` 和 x64 Npcap 库。Npcap DLL 延迟加载，启动网络功能时优先从 Windows 系统目录的 `Npcap` 子目录加载，兼容系统目录中的安装方式。无需将 SDK 或 DLL 路径写进全局 PATH。

## Windows 智能网络管家

V3.3 提供常驻托盘和独立终端，支持本机历史统计、网络诊断、设备目录和可选的异常恢复。MiniEAP 继续负责认证。自动恢复默认关闭，管家不改路由、代理或共享设置，不安装 Windows 服务。

在仓库根目录使用 PowerShell 构建。默认输出到 `x64\PanelV33`，保留旧版。使用 .NET Framework 4.8 和系统自带的 64 位 C# 编译器，无需 NuGet。

```powershell
.\windows\Build-NetworkPanel.ps1
.\x64\PanelV33\NetworkTray.exe
```

### 从旧版切换到 V3.3 托盘

1. 如果已有 V3.0 托盘，请右键旧图标选择“退出网络管家”，按 Q 只会收起窗口。如果用的是独立面板，请在**智能网络管家**窗口按 Q。旧版如已设置登录启动，先用旧版菜单取消该项。保留显示认证和 Keep-Alive 的 MiniEAP 窗口，保持 PopCat 运行。
2. 双击 `x64\PanelV33\NetworkTray.exe`。请把它和同目录的 `NetworkPanel.exe` 一起保留。启动时只显示通知区域图标，可能收在任务栏的隐藏图标中。
3. 双击图标打开中文面板。右键可以立即检测、打开校园网诊断、PopCat 代理或网络共享页。托盘打开的面板标题带有 `[托盘]`。Q、Ctrl+C 或关闭该窗口只收起面板，后台继续监测和累计流量。再次打开可查看最近三条事件，按 H 查看历史记录。
4. 右键选择“设置 → 登录时启动网络管家”可为当前用户启用登录启动，再点一次取消。默认不添加。登录项只打开管家，不触发校园网认证。移动目录前请先取消勾选。右键选择“退出网络管家”结束监测，并关闭其附属面板。退出不会取消下次登录启动。
5. 如果只想使用终端，直接打开 `NetworkPanel.exe`。独立面板退出即停止监测。同一用户、同一会话的 V3 系列日常模式只运行一套采样。已有托盘时再次运行日常面板会请求打开对应页面。先开了独立面板时，切换托盘需先按 Q。Windows 可能限制窗口置前，可从任务栏切换到已有终端。

### 托盘颜色与提醒

| 图标 | 含义 |
| --- | --- |
| 绿色对勾 | 校园网有有效认证事件，外网请求可用 |
| 黄色感叹号 | 探测异常或部分功能受影响，可打开对应页面核实 |
| 红色叉号 | 认证失败、失效或明确匹配的认证网卡链路断开 |
| 灰色省略号 | 等待检测、认证中、认证状态待确认、未运行或未检测外网 |

图标反映最近一次采样。日常托盘默认开启异常和恢复提醒，可在“设置”中关闭。启动后 15 秒内和唤醒后 30 秒静默。认证失败、失效，或已认证后进程退出、明确的认证链路断开，需连续 3 次采样确认。双站点传输失败、同一 PopCat 监听端点的同站直连成功而代理请求失败，需连续 2 轮有效探测。同一缓存结果只算一次。单次 Ping 超时、单站 HTTP 403 或未核实的共享关系不会触发断网提醒。

同一持续故障只提醒一次。认证恢复需要新的成功事件，网络或代理恢复需要对应路径的新结果。恢复后同类故障有 60 秒冷却。点击提醒可查看诊断。Windows 的通知设置、勿扰模式和前台窗口策略会影响实际显示。

勾选登录启动才会在 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 写入 `MiniEAPNetworkTray`，值为带引号的当前托盘程序绝对路径。取消时只移除本路径的值，冲突项保留。通知开关仅在手动更改时保存到 `HKCU\Software\MiniEAP\NetworkPanel` 的 `Notifications`。`--no-save` 首次启动时只用内存统计，通知开关只影响本次，不设置登录启动。已运行的实例沿用启动时的保存方式。

仅需预览时可运行 `.\x64\PanelV33\NetworkTray.exe --demo proxy`，或用 `--local` 只看本机状态。这两种模式不发探测、不弹故障提醒、不能启动认证或写入设置。预览结束后从右键菜单退出。

### 终端运行模式与按键

| 参数 | 作用 | 是否主动探测网络 |
| --- | --- | --- |
| `--demo` | 使用模拟数据，禁用连接入口 | 否 |
| `--local` | 仅读取本机进程、代理监听、网卡计数、共享和任务定义，禁用连接入口 | 否 |
| `--snapshot` | 打印一帧后退出，缺省为本机只读，可与 `--demo` 合用 | 否 |
| 不带参数 | 日常面板，启动时不发起校园网认证，可按键确认打开原连接窗口 | 是 |
| `--no-save` | 日常检测，流量统计仅存在内存 | 是 |

```powershell
$panel = '.\x64\PanelV33\NetworkPanel.exe'
& $panel --demo proxy --proxy
& $panel --demo 403 --details
& $panel --demo loss
& $panel --local --sharing --snapshot
& $panel --local --proxy
```

`--demo` 支持 `ok`、`offline`、`auth`、`failed`、`unknown`、`dns`、`web`、`403`、`ping`、`wake`、`proxy`、`shared` 和 `loss`。模拟数据不代表本机连接状况。日常模式直接运行 `& $panel`。

| 按键 | 操作 |
| --- | --- |
| R | 请求刷新，正在执行的同类请求不会重复排队 |
| D | 查看认证依据、两个站点的 HTTP 状态与耗时、网关样本、流量保存方式和入口状态 |
| V | 查看 PopCat 进程、代理归属和同一站点两条请求路径的结果 |
| L | 查看 Windows ICS 共享关系、上下行网卡和链路依据 |
| T / H | 查看流量和质量统计 / 事件时间线，J 往前查看，K 往后查看，日常模式按 X 导出 |
| E | 查看本机开发设备目录。J / K 选择，I 复制 IP，B 复制 SSH 命令，日常模式按 G 测一次延迟 |
| S | 查看监测方式、记录方式、恢复开关和状态。修改设置使用托盘右键菜单 |
| V 后按 P | 日常模式再次按 Y，尝试显示已有 PopCat 窗口，若未运行则请求已有 PopCat 任务启动 |
| Esc | 回到首页。再次按当前页面的快捷键也可返回 |
| C | 日常模式下显示确认提示，提示绘制完成后 15 秒内单独按 Y 才会打开连接窗口。Enter、N、超时或唤醒均取消 |
| Q 或 Ctrl+C | 退出面板，独立的认证窗口和 PopCat 保持运行 |

手动操作要求单独确认。校园网入口调用已有的普通任务 `MiniEAP SCNUNET Startup`。`Open-SCNUNET.ps1` 优先激活已有窗口。如果安装的启动脚本旁有 `SCNUNET.autoconnect`，打开新窗口可能直接认证。面板不调用 `-Resume`，不安装或修改任务，不重启代理、修改路由或启停共享。托盘和面板通过当前用户的本地共享内存传递限长快照，面板只能向托盘发送刷新请求。默认不执行恢复。托盘独立的恢复开关和触发条件见下文。

### 如何理解结果

- **认证与时长**。MiniEAP 在 Windows 会话内共享内存中提供最近事件、时间和网卡 GUID。面板校验进程 ID 和创建时间。认证时长从本次明确成功的事件起算。旧版客户端缺少对应事件时显示“运行中，认证状态未知”和 `--`。唤醒或观察到断链、网卡消失后，旧结果待复查。面板不读取认证配置或原始日志。
- **网卡和测速**。按事件中的 GUID 定位网卡，否则仅将唯一匹配 I226-V 的接口列为候选。链路速率来自网卡协商结果。下载和上传来自接口字节差分，含局域网流量。趋势图按最近最多 40 个有效采样点的峰值缩放。窗口较窄时隐藏流量图。
- **双站点检测**。日常模式约每 15 秒并行对 `www.microsoft.com` 和 `www.baidu.com` 发出 HTTPS HEAD，标识为 `MiniEAP-NetworkPanel/3.3`，使用系统 TLS 设置，不跟随重定向。普通请求不指定代理，实际出口仍受系统路由和 VPN 影响。任一站点返回 2xx/3xx 即说明系统网络可用。另一站点返回 403、429 或 5xx 等异常时，按 D 可查看具体结果。DNS 计时单独解析微软站点，可能命中缓存。HTTPS 耗时包含连接和 TLS 等开销，与 Ping 往返延迟含义不同。
- **网关质量**。约每 3 秒向所选接口的 IPv4 网关发一个 ICMP Echo，等待 1.2 秒。丢包为最近至多 20 次成功或超时样本中的超时比例。抖动为相邻成功往返耗时之差的绝对值均值，不跨超时计算。样本不足显示 `--`。网关可能限制 Ping，读数仅代表这一段路径，单次失败不会触发重连。
- **PopCat**。普通请求和代理请求比较同一微软站点。仅读取当前会话 PopCat 进程、当前用户的系统代理设置和 TCP 监听归属。仅在确认本机 IPv4 回环代理端口由 PopCat 持有后，日常模式才经该端口发送单独的 HTTPS 请求。不运行 PAC 脚本，不使用代理凭据，不探测未知代理或猜测 TUN 状态。HTTP 407 表示需要代理认证。“本机已监听”只说明端口就绪，单个站点经代理可用也不代表所有目标都可访问。
- **网络共享**。仅查询运行中的 Windows 共享服务和已配置的上下行网卡。权限不足时，若共享范围地址只匹配一个本机接口，标为“候选下行”，共享关系待核实。该地址可能来自历史配置。不会扫描局域网或测试笔记本的实际出网。
- **流量记录**。“今日”仅累计运行中观测到的流量，“本次”从托盘或独立面板启动起累计。睡眠、断链、换卡、计数器回退、跨日以及相隔 5 秒及以上的采样不做差分。日常模式在 `%LOCALAPPDATA%\MiniEAP\NetworkPanel\traffic-v2.txt` 中仅保存日期、当日下载和上传字节数，约每分钟和正常退出时更新。旧版占用单日文件时，历史统计继续独立累计有效流量差。`--local`、`--demo`、`--snapshot` 和 `--no-save` 不写统计文件。首页保留三条即时事件，另有下文所述的历史摘要。

### V3.1 统计和导出

在 T 页用 J / K 按天查看认证时长、掉线次数、已确认的断网时间、网关平均延迟、抖动、丢包率和代理异常次数。下半页显示今天、昨天、最近 7 天、最近 30 天、本月保留范围内的上传和下载。趋势图从左至右，最右侧为今天。`_` 表示零字节，`-` 表示没有记录。流量来自接口计数，包含局域网流量，不能用作计费凭证。

在线时长只累计相邻两次都能确认认证成功的短间隔。已认证后明确失效、拒绝、认证进程退出或匹配的网卡断链开始计算掉线。无法确认的状态、跨日边界、睡眠及 5 秒以上采样间隔不累计。网关质量按独立 ICMP 结果汇总，不重复累加首页滚动窗口。H 页的代理请求异常是观测记录，通知还需符合连续失败条件。

日常模式在 `%LOCALAPPDATA%\MiniEAP\NetworkPanel\history-v33.json` 保存当天及前 29 个自然日的汇总、最近最多 1000 条固定类型事件和设备最近可达时间。设备键由目录信息计算摘要，历史文件不保存原始 IP、MAC、主机名、进程命令行或认证日志。约每分钟和正常退出时替换文件，读写失败退回内存。`--local` 可以读已有记录，`--demo` 使用示例数据，`--no-save` 仅在本次采集期间统计。

在日常面板的 T 或 H 页按 X，会在 `%LOCALAPPDATA%\MiniEAP\NetworkPanel\Exports` 下新建时间目录，生成 `daily.csv` 及 `diagnosis.txt`。报告只写统计、状态和固定事件，导出文件由用户自行保管。`--no-save` 禁用后台保存，手动按 X 仍会导出。只读和模拟模式禁用导出。

### V3.2 可选恢复

仅日常托盘提供两个独立开关，初始都关闭。右键图标打开“设置”，可以分别启用校园网或 PopCat 异常恢复，也可临时暂停至手动解除或退出。偏好值是当前用户 `HKCU\Software\MiniEAP\NetworkPanel` 下的 `RecoverCampus33`、`RecoverProxy33`。独立面板、`--local`、`--demo` 和 `--no-save` 不执行后台恢复。

- **校园网**。需要原来已安装的 `MiniEAP SCNUNET Startup` 任务、同目录的自动连接标记和 V3.3 的 `Start-SCNUNET.ps1`。管家先观察已成功认证的进程，仅当该进程出现可识别的崩溃，或最终报告认证失效并以错误码 1 退出，才允许尝试。运行中的客户端自行处理掉线。认证被拒、正常退出、手动 Ctrl+C、程序原先未运行、没有退出证据均不触发。任务执行前再次核对原网卡 GUID、链路、唤醒时间及当前没有认证进程。
- **启动器版本**。仅查看面板、统计、设备或通知无需更新认证脚本。启用校园网自动恢复前，在方便的维护时段核对任务的 `-LauncherPath`，备份该目录下原来的 `Start-SCNUNET.ps1`，再用本项目 `windows\Start-SCNUNET.ps1` 更新同名文件。保留配置、标记和其他脚本，不需要重新注册任务。已打开的旧窗口不会热更新，要等下次正常启动。新版只在异常退出且收到与当前 PowerShell 进程 ID、创建时间和用户匹配的通知时，才跳过末尾等待。身份无法核对时会保留原窗口，必要时先在已经退出的旧窗口按 Enter。
- **PopCat**。仅在曾核实代理监听归属，随后该进程出现明确崩溃，且校园网已认证、外网请求可用时，尝试调用已有的 `PopCat` 任务。运行中仅代理请求失败时提醒，按 V、P、Y 可请求显示客户端，再自行选择重连。管家不会结束代理、切换节点或改代理设置。
- **限制**。默认首轮等待 15 秒，后续间隔 45 秒、120 秒。每类在同一托盘进程的滚动 10 分钟内最多尝试 3 次，连续短暂重启也共用预算。等待超过 10 分钟或达到上限会停止并在 S 页提示。唤醒清除过期请求，30 秒内不重试。关闭恢复开关会撤销未提交的请求。不会调用 `-Resume`，不会用单次超时或网站 403 触发重连。

### V3.3 设备目录

程序依次查找程序同目录、默认构建目录上两级的工程根目录、`%LOCALAPPDATA%\MiniEAP\NetworkPanel` 中的 `ethernet3_device_inventory.txt`。目录为 UTF-8 文本，首行标题，每行按 `IP | 设备（型号或接口） | MAC | 依据 | 更新日期` 排列，空项写 `-`。读取按 IP 数值排序的前 32 个私有 IPv4 地址，不会改写文件。设备文件只保留在本机。

约每 10 秒读取本机 IPv4 邻居表。开发接口必须匹配目录中的本机地址和 MAC，并排除校园网上行。Windows ICS 关系仍在 L 页单独显示。E 页只有明确的邻居状态才显示“可达”或“不可达”，缓存、没有记录和接口未匹配都有单独标识。换网卡或唤醒后重新核验。可达性变化或发现冲突时日常托盘可提醒。未观察到设备不会删除原登记。

发现重复 IP、登记与观察 MAC 不一致、同一地址对应多个 MAC 或接口冲突时，标记待核实并禁止复制 SSH 命令或测量。SSH 别名仅是配置线索。B 只复制文本，不执行连接。默认不扫描、不主动探测设备。在日常模式选中目标后按 G，重新核对目录和出接口，再对该目标发出一次 ICMP 请求。单次未回应不表示设备关机。

```powershell
.\x64\PanelV33\NetworkPanel.exe --demo ok --stats --snapshot
.\x64\PanelV33\NetworkPanel.exe --demo proxy --history
.\x64\PanelV33\NetworkPanel.exe --local --devices --snapshot
.\x64\PanelV33\NetworkPanel.exe --local --settings
```

### 离线回归

需 PowerShell 7 和 Visual Studio 2022 C++ 桌面开发组件。测试在仓库的 `.local-validation` 下生成独立的测试替身和临时配置。

```powershell
pwsh -NoProfile -File .\tests\test-network-panel.ps1 -OutputDirectory .\.local-validation\panel-test
pwsh -NoProfile -File .\tests\test-network-panel.ps1 -OutputDirectory .\.local-validation\panel-handoff -IncludeHandoff
pwsh -NoProfile -File .\tests\test-window-manager.ps1
```

面板测试使用假网卡、内存报文、模拟探测函数、临时历史目录和独立控制台，覆盖统计、导出、恢复预算、设备冲突、窗口交互和只读限制。`-IncludeHandoff` 额外需要本机 WMI 父进程查询权限，使用 PowerShell 5.1 和 7 运行隔离的假客户端，验证异常码和窗口交接。窗口管理测试覆盖原启动器及唤醒复用。以上测试均不需要校园网凭据，不调用真实连接任务。

## 选择 Intel I226-V

```powershell
.\x64\Debug\minieap-win.exe --list-interfaces
```

找到目标网卡的描述，例如 `Intel(R) Ethernet Controller I226-V`。复制列表中该网卡的完整设备名；下面的 `YOUR-ADAPTER-GUID` 必须替换为本机枚举结果：

```text
\Device\NPF_{YOUR-ADAPTER-GUID}
```

将完整设备名传给 `-n` / `--nic`。列表序号和 `以太网` 友好名称仅用于辨认，不是 `-n` 的参数。PowerShell 单引号中的反斜杠不需要再次转义。重新安装网卡后 GUID 可能变化，应重新枚举。

先执行不发送认证帧的检查：

```powershell
.\x64\Debug\minieap-win.exe --check-interface `
  -n '\Device\NPF_{YOUR-ADAPTER-GUID}' `
  --if-impl libpcap --module rjv3 --service students
```

该命令检查参数、设备打开、Ethernet 链路类型、EAPOL `0x888e` 过滤器以及 MAC 读取，然后关闭设备。它不需要账号密码，也不会进入认证或发送报文。如果 Npcap 安装时限制为管理员访问，请从管理员 PowerShell 运行。

## 认证

```powershell
.\x64\Debug\minieap-win.exe `
  -u '你的学号' -p '你的密码' `
  -n '\Device\NPF_{YOUR-ADAPTER-GUID}' `
  --if-impl libpcap --module rjv3 --service students -b 0
```

使用空格分隔选项和参数，避免 `-u用户名` 这样的连写形式。程序前台运行，按 **Ctrl+C** 或 **Ctrl+Break** 请求退出；抓包循环会在主线程完成清理。Windows 第一版不支持 daemon、systemd、`--kill` 或代理认证，相关参数会明确报错。

也可复制 `minieap.windows.conf.example` 为工作目录下的 `minieap.conf`，填写账号密码后运行 EXE。默认配置文件可省略；指定其他配置文件可用 `--conf-file '路径'` 或 `--conf-file='路径'`。命令行覆盖配置文件；命令行出现 `--module` 时替换配置中的插件列表。`--save` 会将包括密码的参数以明文写入配置文件。

程序的内置 PID 默认值仍为 `none`，但 Windows 配置示例和日常配置应使用 `pid-file=F:\Tools\MiniEAP\minieap-i226v.pid`。Windows 会在进程存活期间独占文件并在退出时删除；不同实例必须使用同一路径才能互斥。文件里留有旧 PID 并不代表锁仍被占用，实际互斥依靠文件句柄。不要手工删除正在使用的 PID 文件。

RJv3 保留原有 DHCP 模式和 `--dhcp-script`，不会自动为 Windows 选择续租命令。常规运行先使用上述参数；若学校要求二次认证，需要按实际网络要求配置 DHCP 模式和 Windows 命令。

## 桌面、Windows 登录及睡眠唤醒时连接 SCNUNET

如需登录和睡眠唤醒后直接认证，在已安装的启动脚本旁新建空文件 `F:\Tools\MiniEAP\SCNUNET.autoconnect`。下次打开连接窗口时会跳过 Y/N 确认，桌面快捷方式也使用同一设置。删除这个空文件即可恢复确认提示。

`windows` 目录中与连接入口有关的五个脚本如下。

- `Start-SCNUNET.ps1`：显示 `是否连接 SCNUNET？[Y/n]`，并在用户确认后启动 MiniEAP。
- `Open-SCNUNET.ps1`：管理窗口；正常打开时复用已有窗口，睡眠恢复时正常结束旧会话后打开一个新确认窗口。
- `Install-SCNUNETStartupTask.ps1`：为当前登录用户安装登录/桌面入口和睡眠恢复两个交互式计划任务。
- `Install-SCNUNETDesktopShortcut.ps1`：在当前用户桌面创建“连接 SCNUNET”快捷方式。
- `Uninstall-SCNUNETStartupTask.ps1`：卸载该计划任务，不删除程序、配置或脚本。

启动脚本固定使用：

```text
F:\Tools\MiniEAP\minieap-win.exe
F:\Tools\MiniEAP\minieap.conf
F:\Tools\MiniEAP\minieap-i226v.pid
```

首次安装时，将编译好的 EXE、配置文件和五个脚本放入 `F:\Tools\MiniEAP`。更新已有 EXE 前，应等到可以断开网络时，在原认证窗口按 Ctrl+C 正常退出。不要在在线期间替换 EXE 或启动第二次认证。配置文件只保存在本机，不要提交到 Git：

```powershell
Copy-Item .\x64\Release\minieap-win.exe F:\Tools\MiniEAP\
Copy-Item .\windows\Start-SCNUNET.ps1, .\windows\Open-SCNUNET.ps1, .\windows\Install-SCNUNETStartupTask.ps1, .\windows\Install-SCNUNETDesktopShortcut.ps1, .\windows\Uninstall-SCNUNETStartupTask.ps1 F:\Tools\MiniEAP\
# 单独准备 F:\Tools\MiniEAP\minieap.conf，不要在命令行或脚本中写入凭据。
# 配置中设置 pid-file=F:\Tools\MiniEAP\minieap-i226v.pid
```

安装前可进行无副作用检查。第一条检查 EXE、配置文件和 PID 目录是否存在，不读取配置或启动程序；第二条构造并检查计划任务定义，不注册任务：

```powershell
& 'F:\Tools\MiniEAP\Start-SCNUNET.ps1' -ValidateOnly
& 'F:\Tools\MiniEAP\Open-SCNUNET.ps1' -ValidateOnly
& 'F:\Tools\MiniEAP\Install-SCNUNETStartupTask.ps1' -ValidateOnly
```

先在管理员 PowerShell 中手动运行启动器，确认认证成功并持续 Keep-Alive：

```powershell
& 'F:\Tools\MiniEAP\Start-SCNUNET.ps1'
```

确认手动启动稳定后，在管理员 PowerShell 中执行以下命令。2026-11-01 的窗口交接修复需要先复制上面列出的五个入口脚本，再更新一次任务定义。更新任务不会停止当前认证，无需替换已稳定运行的 EXE。

```powershell
& 'F:\Tools\MiniEAP\Install-SCNUNETStartupTask.ps1'
& 'F:\Tools\MiniEAP\Install-SCNUNETDesktopShortcut.ps1'
```

任务名默认为 `MiniEAP SCNUNET Startup` 和 `MiniEAP SCNUNET Startup Resume`，分别在登录和睡眠/休眠恢复约 15 秒后运行。两者均使用最高权限和 `Interactive` 登录类型，隐藏的窗口管理入口处理完成后即退出，实际连接窗口仍是可见的 PowerShell。如果恢复时仍在锁屏，解锁后可看到窗口。已有本脚本管理的同名任务会安全更新；同名其他任务会被保留，除非显式使用 `-ReplaceExisting`。

桌面的 **连接 SCNUNET** 可随时双击打开连接窗口，不必等待 15 秒。已有受管理的窗口时，只尝试恢复/激活该窗口，不停止认证、不另开一个窗口；Windows 的前台焦点限制可能只让任务栏闪烁。快捷方式仍运行 `schtasks.exe /Run /TN "\MiniEAP SCNUNET Startup"`，无需重建快捷方式；不保存账号密码，也不会在双击时直接认证。卸载任务后可右键删除桌面快捷方式。

睡眠恢复触发器监听 System 日志中的 `Microsoft-Windows-Power-Troubleshooter` 事件 1，本机 S3 唤醒已记录此事件。旧版用 `Parallel` 直接新开启动器，旧窗口却仍运行或停在退出提示，因此会累积窗口。现在两个短时任务均使用 `IgnoreNew`，另有跨任务互斥，防止同时创建窗口；长时间认证由可见启动窗口承载，不会占住任务入口。此设置不会主动唤醒电脑。

恢复后的流程是：核实旧 PowerShell 的完整 `-File` 路径、EXE/配置/PID 路径、会话号和启动时间 → 对其控制台中的 MiniEAP 发正常 Ctrl+C → 等待子进程退出和 PID 锁释放 → 关闭旧脚本的等待提示 → 只打开一个新确认窗口。新窗口仍需 Enter/Y 才认证，N 跳过，不会自行重连。当前脚本也能处理旧版遗留的多个窗口。

控制事件仅由独立辅助进程发给经过核实的控制台，并检查控制台内没有其他程序；不会按 `minieap-win` 或 `powershell` 名称批量结束进程。旧进程未正常退出、身份无法验证或控制台混有其他程序时，交接失败并提示，不强制结束，也不启动新的认证。普通交互式 PowerShell 中手动运行的会话不属于可自动关闭的独立 `-File` 窗口，需要手动退出一次。

登录后直接按 Enter 或输入 `Y`/`y` 会在当前窗口启动 MiniEAP；输入 `N`/`n` 会跳过本次连接并关闭窗口。认证日志、认证成功信息和 Keep-Alive 日志会持续显示在同一窗口中。按 Ctrl+C 可结束 MiniEAP；MiniEAP 退出后按 Enter 关闭窗口。

启动器保留 PowerShell 原生 `&` 调用，没有重定向标准输入/输出或另开进程窗口。它会切换到 EXE 目录并在结束时恢复目录，传入固定的 `--conf-file` 和 `--pid-file`。启动前保守检测同名 MiniEAP 进程：发现已在线实例便跳过，即使旧实例使用了 `pid-file=none`。并发启动的最终互斥由 MiniEAP 的 PID 文件独占保证。非零退出会显示十进制和十六进制退出码。

仅修改磁盘中的 PID 配置不会给已运行的旧进程补上锁；下次正常重连后生效。其他手动启动方式也应使用同一配置/同一 PID 路径。正常桌面打开不会中断连接；只有睡眠恢复任务调用 `Open-SCNUNET.ps1 -Resume` 才进行旧会话交接，因此在线时不要手动执行 `-Resume` 来测试。脚本的 `-MiniEapPath`、`-ConfigPath`、`-PidFilePath` 参数供离线测试或迁移目录使用，均要求绝对路径，正常使用无需指定。

### 2026-09-28 崩溃修复与安全更新

`0xC0000409` 已在离线测试中定位到 RJv3 `computeV4()` 临时缓冲区越界：某些挑战值的原有有符号十六进制格式化需要 193 字节，而旧数组只有 160 字节。修复仅增加容量，保留所有散列、格式化和 `0x60` 字节的散列输入长度。详见 [崩溃定位与验证记录](docs/SCNUNET-launcher-diagnosis.md)。

本次构建产物位于 `x64\Debug` 和 `x64\Release`，不会自动覆盖正在使用的 `F:\Tools\MiniEAP\minieap-win.exe`。等到方便重连时，在原 MiniEAP 窗口 Ctrl+C 退出，然后从仓库目录更新两个文件：

```powershell
Copy-Item .\x64\Release\minieap-win.exe F:\Tools\MiniEAP\minieap-win.exe
Copy-Item .\windows\Start-SCNUNET.ps1 F:\Tools\MiniEAP\Start-SCNUNET.ps1
& 'F:\Tools\MiniEAP\Start-SCNUNET.ps1' -ValidateOnly
& 'F:\Tools\MiniEAP\Start-SCNUNET.ps1'
```

输入 Enter/Y，检查用户名/密码请求、计费通知、认证成功以及持续 Keep-Alive。只有这一步会进行真实 SCNUNET 重连；离线回归不能替代校园网验收。不要在旧实例仍在线时进行这一步。单独部署这个崩溃修复无需修改任务或稳定 tag，也不创建 Windows Service；睡眠恢复功能的任务更新见上一节。

可在任务计划程序中确认以下属性：

```powershell
Get-ScheduledTask -TaskName 'MiniEAP SCNUNET Startup*' |
  Select-Object TaskName, State, Principal, Triggers, Actions
```

卸载时，在管理员 PowerShell 中执行：

```powershell
& 'F:\Tools\MiniEAP\Uninstall-SCNUNETStartupTask.ps1'
```

卸载脚本删除上述两个计划任务，不停止当前连接。若未找到任务会正常返回；同名但不属于本项目的任务默认不会删除。该功能不会创建 Windows Service。

## 移植范围

- Windows/MSVC 使用显式 factory 表注册 `libpcap`、`rjv3`、`printer`；其他平台保留原注册分支。
- `arpa/inet.h`、`netinet/in.h` 对接 Winsock，`net/if.h` 为完整 Npcap 设备名保留足够空间；`unistd.h` 只映射有对应语义的 CRT 接口。
- Windows 使用 `GetAdaptersAddresses` 代替 POSIX `getifaddrs`、路由查询和 `/etc/resolv.conf`，按 Npcap GUID 读取当前网卡的 MAC、IPv4/IPv6、掩码、网关和 DNS。
- `strdup/strndup`、控制台 UTF-8、GBK 消息转换、Ctrl+C、PID 独占和前台运行均有 Windows 实现。
- Npcap 非阻塞 `pcap_dispatch` 配合接收事件和最多 50 ms 等待；认证超时和心跳由 `GetTickCount64` 定时队列在同一线程执行。没有报文时定时器也能继续工作。
- EAP-MD5/RJv3 散列运算和常量保留。调整限于固定宽度类型、指针对齐检查、临时缓冲容量、空地址列表及报文边界；过滤本机发出的帧，防止 Npcap 回送覆盖服务器请求。

完整变更列表见 `WINDOWS-CHANGES.md`。公开版 `port-validation/before-windows-port.zip` 只保留回归测试需要的 25 个移植前算法源文件及头文件，不含配置或运行日志。

## 验证

```powershell
.\tests\run-crypto-regression.ps1
.\tests\test-v4-bounds.ps1
.\tests\test-launcher.ps1
.\tests\test-window-manager.ps1
.\tests\test-startup-integration.ps1
.\tests\test-platform.ps1
.\tests\test-capture.ps1
.\tests\test-packets.ps1
.\tests\test-network.ps1 -Interface '\Device\NPF_{YOUR-ADAPTER-GUID}'
```

算法测试对比移植前源代码和当前代码；基线仅适配 `types.h` / `ustd.h` 才能由 MSVC 编译。覆盖 MD5 RFC 向量、RJv3 五个分支、含高位字节的挑战、密码散列及编码往返，另检查 64 字节凭据。

`test-v4-bounds.ps1` 从上述源码压缩包读取仅扩大临时数组的参考实现，不依赖本地历史 tag；比较 4096 组挑战值，在 Debug `/RTC1`、Release `/GS`、AddressSanitizer 下检查越界和输出一致性（需 VS C++ AddressSanitizer 组件）。`test-launcher.ps1` 编译不含网络代码的替代程序，使用真实 Windows 控制台处理器和 PID 锁，在 Windows PowerShell 5.1 及已安装的 PowerShell 7 中测试确认/取消、缺失文件、正常及异常退出、重复实例、PID 竞争和过期 PID 文件。独立隐藏控制台验证 Enter/Y、UTF-8、标准句柄继承、持续输出及真实 Ctrl+C；不会附加到在线 MiniEAP 的控制台。测试产物保存在忽略的 `.local-validation` 目录。

`test-window-manager.ps1` 先运行启动器回归，再使用唯一假配置和隐藏控制台复现“一个旧认证窗口 + 一个旧确认窗口”，验证 Ctrl+C 清理、PID 释放、旧等待提示关闭、只留下一个新窗口、重复桌面打开、连续恢复、进程身份不匹配时拒绝操作、替换窗口再次认证后恢复和 N 取消。所有探针都不含网络代码，真实 MiniEAP 不参与。

`test-startup-integration.ps1` 检查两个任务的登录/唤醒触发器、延迟、隐藏管理入口、桌面及权限设置、事件查询，以及临时目录中快捷方式的目标、重复安装、冲突保护、`-ValidateOnly` 和 `-WhatIf`。快捷方式测试要求已安装本项目的任务，测试本身不会注册或启动任务，也不会触发睡眠。实际睡眠恢复需由用户在方便时验收。

平台测试覆盖字符串/编码转换、`getopt_long` 二次扫描、定时器取消与回调修改队列、PID 文件独占及退出删除。网络测试只枚举和打开设备，验证 Intel I226-V、过滤器与无效设备处理。

抓包循环测试将真实后端连接到假的 pcap API，验证无包时定时器仍执行、停止标志、截断报文、发送长度和失败清理；不链接 Npcap Runtime，也不发送网络帧。启动器测试另以隔离控制台的真实 Ctrl+C 控制事件验证 Windows 停止处理器和清理流程。

Debug x64 完整重建和 Release x64 构建均成功。编译仍报告原有的 `size_t`/协议长度窄化转换警告（C4267/C4244）；未通过全局禁用警告隐藏它们。

报文集成测试使用真实配置、状态机、构包器和 RJv3 插件，网络接口与地址信息替换为测试实现。覆盖 Identity/MD5 响应、`service=staff` 被命令行 `students` 覆盖、服务字段字节、无 IP、超时重发、忽略本机回送帧、成功后的心跳和畸形属性拒绝。预期 EAP-MD5 摘要由独立的 .NET MD5 计算。

本地 `scnunet-working-v1` 稳定基线已经过 SCNUNET 实际认证和持续在线验证，保留原位置。后续启动器和窗口交接修改也已由用户完成实际验收。公开仓库从当前源码快照开始，不上传原本地历史及该 tag；离线回归使用随附的纯源码基线。
