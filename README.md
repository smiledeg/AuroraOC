# Aurora OC

**NVIDIA GeForce 显卡超频控制台**（Windows · C# / WPF · .NET 8 · 单文件 exe）

深色玻璃质感界面，实时监控 + 真实超频写入；支持托盘后台常驻、管理员开机自启动、关机前配置记忆，以及**异常关机自动回退到出厂预设**。

![Aurora OC 界面截图](docs/screenshot.png)

## 功能特性

- **真实超频写入**：通过 NVAPI P-State 2.0（`NvAPI_GPU_GetPstates20` / `NvAPI_GPU_SetPstates20`）写入核心频率偏移、显存频率偏移；通过 NVML 调整整卡功耗墙（W）。写入后回读 P-State 校验驱动实际接受的值。
- **实时监控**：NVML 读取核心/显存频率、GPU 温度、功耗、占用率、风扇；70 秒实时曲线支持「核心频率 / 显存频率 / GPU 温度 / 整卡功耗」切换，附当前、窗口最低/最高/平均统计。
- **两个预设**：`出厂预设`（核心 +0 / 显存 +0）与 `超频 +250`（核心 +250 MHz、显存 +250 MHz）；也可用滑块微调（界面范围：核心 -300 ~ +500 MHz、显存 -500 ~ +2000 MHz、功耗 123 ~ 145 W，受显卡驱动允许范围约束）。
- **后台常驻（系统托盘）**：点窗口 × 只隐藏到托盘，监控和超频保持生效；再次双击 exe 唤起已有窗口（单实例）；托盘右键可显示控制台 / 恢复出厂频率 / 退出并恢复默认。
- **开机自启动（管理员）**：一键创建 Windows 计划任务 `AuroraOC_AutoStart`（当前用户登录触发、延迟 8 秒、最高权限运行、无 UAC 弹窗），启动后隐藏驻留托盘并自动套用关机前配置。
- **关机记忆 / 异常回退**：
  - 正常关机、重启、注销、托盘退出 → 保留 `config.json`，下次启动（含自启动）自动套用关机前超频配置；
  - 异常关机（断电、强制关机、进程被强杀）→ 检测到残留 `session.lock`，**不套用旧配置，强制回退出厂预设并清空待应用配置**，界面与托盘气泡明确提示；
  - 过热保护：已超频且 GPU 温度 ≥ 88 °C 时自动回退出厂设置。
- **只读模式**：未以管理员身份运行时监控正常，但绝不写入任何显卡设置；点「以管理员身份重启」经 UAC 进入管理员模式。

## 下载

前往 [Releases](https://github.com/smiledeg/AuroraOC/releases/latest) 下载 `AuroraOC.exe`（单文件、自带 .NET 运行时，约 66 MB，无需安装 Python / .NET / 驱动 SDK）。

| 文件 | 说明 |
| --- | --- |
| `AuroraOC.exe` | 主程序（Windows 10/11 x64） |
| `selftest-admin.cmd` | 可选：以管理员身份跑一次写入自检并输出 `selftest-result.txt` |
| `USAGE.zh-CN.md` | 离线版使用说明 |

## 使用方法

1. 双击 `AuroraOC.exe` 打开界面（初始为只读模式，可查看实时监控）。
2. 点击右上角「以管理员身份重启」（或右键 exe → 以管理员身份运行），UAC 弹窗点「是」。
3. 在「超频调校」中选择预设 **出厂预设** / **超频 +250**（或拖动滑块），点击 **应用超频**；点 **恢复默认** 一键写回出厂值。
4. 点关闭按钮 × 会隐藏到系统托盘后台继续运行；真正退出请用托盘右键菜单「退出 Aurora OC（恢复默认）」。
5. 需要开机自启动：在调校面板底部打开 **开机自启动** 开关（需管理员模式），之后每次登录 Windows 自动在后台运行并按关机前配置恢复超频。
   - 如果移动了 exe 路径，请把该开关关闭再打开一次，以更新计划任务路径。

完整说明见 [`使用说明.md`](使用说明.md)。

## 状态与判定逻辑

状态文件位于 `%LOCALAPPDATA%\AuroraOC\`：

- `config.json`：期望保留的超频配置（核心偏移 / 显存偏移 / 功耗墙）。
- `session.lock`：运行期会话锁；正常退出时删除。

| 上次退出方式 | 判定依据 | 本次启动行为 |
| --- | --- | --- |
| 正常退出（托盘退出）/ 点 × 留后台 / Windows 正常关机或注销 | 无 `session.lock` | 自动套用 `config.json` 保存的配置，提示「按关机前配置自动超频」 |
| 异常关机（断电、强制关机、蓝屏、进程被强杀） | 残留 `session.lock` | **回退出厂预设**、清空 `config.json` 中待应用配置，提示「检测到上次为异常关机」 |
| 保存的配置为出厂值 | 核心 0 / 显存 0 | 保持出厂预设，不写入 |

> 注意：程序在托盘后台运行时直接断电、强制关机或强杀进程都会被判定为异常关机，下次启动将回退出厂预设。
> 程序异常崩溃（未处理异常）时也会尝试恢复默认频率并把待应用配置清零。

## 从源码构建

环境：Windows 10/11 x64、.NET 8 SDK。

```powershell
# 调试构建
dotnet build AuroraOC/AuroraOC.csproj -c Release

# 发布单文件 exe（输出到 dist/）
dotnet publish AuroraOC/AuroraOC.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
```

`AuroraOC.csproj` 已预置 `SelfContained` / `PublishSingleFile` / `EnableCompressionInSingleFile` / `win-x64` 等发布参数。

## 仓库结构

```
AuroraOC/                主程序（C# / WPF，.NET 8）
  Interop/NvApi.cs       NVAPI P-State 2.0 封装（核心/显存偏移读写、能力探测）
  Interop/NvMl.cs        NVML 封装（实时监控、功耗墙）
  Controls/MetricChart.cs  自绘平滑曲线图控件
  Controls/RingGauge.cs    圆弧温度仪表控件
  Persistence.cs         配置持久化 + 会话锁（正常/异常关机判定）
  AutoStart.cs           计划任务（管理员登录自启动）
  MainWindow.xaml(.cs)   界面与交互、托盘后台、安全保护
  App.xaml(.cs)          单实例互斥、进程交接、自检模式
  Assets/app.ico         应用图标
tools/NvapiProbe/        NVAPI 能力探测控制台工具（导出当前 P-State/偏移/允许范围）
docs/screenshot.png      界面截图
使用说明.md               详细使用说明
```

## 技术要点

- **超频写入**：`nvapi64.dll!nvapi_QueryInterface` 取接口指针；`NvAPI_GPU_GetPstates20`（`0x6FF81213`）/ `NvAPI_GPU_SetPstates20`（`0x0F4DAE6B`），结构体为 V2 布局（version 3，7416 字节）：
  - P0 核心时钟域 `domainId = 0`、显存时钟域 `domainId = 4`；偏移字段 `freqDelta_kHz`（MHz × 1000）；
  - 时钟项 44 字节、P-State 456 字节；顶部 20 字节表头后为 16 个 P-State。
  - 写入需要管理员令牌，否则返回 `-137 NVAPI_INVALID_USER_PRIVILEGE`。
- **监控 / 功耗墙**：`nvml.dll`（驱动自带）读取频率、温度、功耗、占用、风扇、P-State；`nvmlDeviceSetPowerManagementLimit` 设置功耗上限。
- **开机自启动**：`schtasks.exe /Create /SC ONLOGON /RL HIGHEST /RU <user> /DELAY 0000:08`，任务名 `AuroraOC_AutoStart`，启动参数 `--autostart`；删除用 `/Delete /TN AuroraOC_AutoStart /F`。
- **单实例与管理员交接**：命名互斥量 `AuroraOC_SingleInstance` + 命名事件 `AuroraOC_ShowWindow`（托盘后台时再次启动 exe 会唤起已有窗口）；只读窗口点「以管理员身份重启」时主动释放会话锁与互斥量，新管理员实例接管，不会误判为异常关机。
- **界面**：纯 WPF 自绘（无第三方 NuGet 依赖）；托盘图标/气泡使用 WinForms `NotifyIcon`；Win11 圆角与深色标题栏通过 `DwmSetWindowAttribute` 设置。

## 兼容性与实测

- 仅支持 **NVIDIA GeForce** 显卡（需安装 NVIDIA 驱动，系统含 `nvapi64.dll` 与 `nvml.dll`）。
- 开发与实测环境：**RTX 5060 / 驱动 617.42（Windows 11）**，管理员自检结果：`+250/+250 MHz` 写入回读一致（显存频率 14001 → 14251 MHz），功耗墙 123 W 写入成功，随后正确恢复出厂值。
- 不同显卡/驱动暴露的可调范围以驱动返回的 P-State 范围为准；界面会自动按驱动范围裁剪。

## 免责声明

- 超频有风险：可能导致游戏/应用崩溃、驱动重置（黑屏闪烁）、温度升高或硬件不稳定，极端情况下可能缩短硬件寿命或损坏硬件。
- 本程序不修改 BIOS 或注册表，也不设置传统开机启动项；「开机自启动」开关仅创建/删除名为 `AuroraOC_AutoStart` 的 Windows 计划任务。
- 使用本软件即表示你理解并自行承担超频带来的风险与后果。
