<div align="center">

# Windows Island · 灵动岛

**专为中文桌面生态与 AI 协同深度打磨的 Windows 极简原生灵动岛（v4.1）**  
*A minimalist, tactile Dynamic Island for Windows 10/11 — built with .NET 8, WPF, Native IMAP OTP, Privacy Micro-Peek, Smart Clipboard, Codex-style Computer Use & Bi-Directional MCP.*

[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)
[![Architecture](https://img.shields.io/badge/Arch-x64%20Standalone-success?style=flat-square)]()
[![MCP](https://img.shields.io/badge/MCP-Streamable%20HTTP%202025--03--26-7C3AED?style=flat-square)](https://modelcontextprotocol.io/)
[![License](https://img.shields.io/badge/License-MIT-green?style=flat-square)](LICENSE)

<br/>

<img src="docs/images/ai-quick-bar.png" width="520" alt="悬停 AI 快捷提问与看屏幕"/>
<br/>
<img src="docs/images/volume-hud.png" width="360" alt="独立紧凑音量调节 HUD 胶囊"/>
<br/>
<img src="docs/images/wechat-capsule.png" width="520" alt="微信轻打开专属胶囊"/>
<br/>
<img src="docs/images/music-wave.png" width="520" alt="60fps 音乐歌词与对称波形"/>

</div>

---

## v4.1 重磅更新

- **邮箱实时监听 + 验证码一键自动提取（QQ / Gmail / 163 / Outlook / 任意 IMAP）**：基于官方 `MailKit + MimeKit` 引擎，支持 IMAP IDLE 零延迟推送与代理自适应、Windows DPAPI 本地加密保存授权码、收到中英文验证码立刻上岛并可选自动复制（45 秒后自动清空剪贴板防隐私残留）。
- **岛内交互式 AI 权限审批（`允许 / 拒绝`）+ 前台静默 & 通知去重**：新增 `/api/approval` 与 `island_request_approval` MCP 工具，外部 AI 工具高危确认可直接从灵动岛一键审批（岛未启动自动安全降级）；当你正停留在 Antigravity / 微信 / QQ 窗口时自动前台静默，并抑制重复 Windows 系统 Toast。
- **相机 / 麦克风隐私指示灯 + 顶边微露胶囊 & 一键闭麦**：实时监听系统摄像头与麦克风权限状态，开启瞬间弹出提示；在自动隐藏模式下自动显示 `58×20` 顶部微露隐私胶囊，悬停快捷栏支持一键全局静音麦克风。
- **智能剪贴板胶囊（Smart Clipboard）**：复制报错日志一键问 AI、复制英文一键翻译、复制 `#HEX` / `rgb()` 色值实时色块与格式互转、复制链接离线生成原生二维码扫码。
- **下载进度实时活动 + 快捷倒计时 + IP 自动定位天气**：监测系统下载文件夹并在完成后自动暂存文件；支持 `5m / 15m / 25m` 倒计时与 L1 实时活动胶囊；天气支持国内直连优先的 IP 自动定位。
- **全场景截屏友好 & 微信 4.0 托盘直唤修复**：
  - Win11 毛玻璃模式下关闭「录屏/截屏时隐藏」即可正常被系统/微信/QQ/OBS 截屏，自动识别截屏浮层不收起，面板右上角新增 **📌 钉住** 按钮；
  - 修复点击微信 4.0 通知偶发多开新登录窗口与跳转后灵动岛不自动收起的问题；
  - 移除旧版 .NET 4.6 音频库，改用原生 NAudio + Win32 COM 切换输出设备，实现零编译警告。

---

## 项目简介

市面上大多数开源 Windows 灵动岛只适配了 Spotify 与标准 UWP 通知，在国内日常桌面环境下经常遇到**网易云没歌词进度、QQ 音乐不识别、微信 4.0 托盘后台不弹窗或乱报发件人、收验证码还要反复切邮箱、常驻顶部挡视线**等痛点。

**Windows Island v4.1** 基于 **.NET 8 + WPF + Win32** 原生构建（零 WebView2 / Electron 套壳），遵循 **Apple Human Interface Guidelines (Dark Mode / Dynamic Island) + Windows 11 Fluent 2** 统一设计语言，融合克制触感微交互，将 **AI 协同、验证码收件箱、隐私防护、智能剪贴板、音乐歌词、文件暂存与微信/QQ 通知** 融为一体。

---

## 核心特性

### 1. 原生 IMAP 实时邮箱 & 验证码自动提取
- **主力覆盖 QQ 邮箱 / Gmail / 163 / Outlook 及任意 IMAP 服务器**：内置官方 `MailKit 5.1` 协议栈，自动识别系统代理与直连回退，支持 `IDLE` 长连接实时推送。
- **验证码秒级上岛**：自动识别中英文验证码邮件，弹出专属蓝色验证码胶囊，支持一键复制或自动复制并在 45 秒后自动清除剪贴板；可在 **桌面 → 消息** 随时浏览最近邮件并直达网页邮箱。
- **本地加密**：所有邮箱授权码均经 Windows DPAPI 加密后写入本地配置，绝不上传云端。

### 2. 双向 MCP 协议 & 岛内交互式权限审批
- **对外当 MCP Server（AI 的桌面显示屏与审批台）**：默认在 `http://127.0.0.1:47825/mcp` 暴露 8 个标准工具（`island_notify`、`island_request_approval`、`island_live_activity`、`island_stage_files`、`island_media_control`、`island_open_panel`、`island_get_status`、`island_set_theme`），在 **设置 → AI · MCP** 一键复制地址或 JSON 即可接入 **Antigravity / Cursor / Claude / Codex / Muse**。
- **可选 Antigravity Hook 联动示例**：仓库内置脱敏示例 [examples/antigravity-hooks/](examples/antigravity-hooks/)，3 步即可开启「灵动岛内直接点允许/拒绝 AI 高危命令」与「任务完成前台静默播报」。
- **对内当 MCP Client**：兼容标准 `mcp_servers.json`（支持 `stdio` 与 `HTTP/SSE`），内置 `CursorTouch Windows-MCP`、`Playwright`、`Filesystem` 一键模板，按需懒加载。

### 3. Codex 级 30 步连续 Computer Use + 原生浏览器 CDP 操控
- **原生 `window2` 桌面连续操控引擎**：全机应用扫描与窗口绑定 + 编号无障碍控件树 + `PrintWindow` Set-of-Mark 高清截图 + 动作后自动刷新状态，单次任务支持最多 **30 步** 连续操作；纯文本模型自动降级零报错。
- **原生 Edge / Chrome CDP 浏览器接管**：零外部扩展依赖，内置读 DOM、点击、填表、滚动与前进后退，自动复用登录态。
- **安全护栏 & 毫秒急停**：首次交互点「本次全程允许」可顺滑推进，高危操作二次拦截；执行期间顶部收起为脉冲步数胶囊，按 **`Esc`** 全局急停。

<div align="center">
  <img src="docs/images/ai-panel.png" width="480" alt="AI 连续对话与 Computer Use 面板"/>
</div>

### 4. 隐私微露胶囊、智能剪贴板与实时活动
- **相机 / 麦克风隐私守护**：检测到摄像头或麦克风被程序调用时，弹出醒目提示胶囊；自动隐藏模式下在屏幕顶边露出 `58×20` 精致微露胶囊（绿点=相机 / 橙点=麦克风），悬停快捷栏可一键静音麦克风。
- **智能剪贴板胶囊（Smart Clipboard）**：
  - 复制代码报错栈 → 一键发给 AI 诊断；
  - 复制英文段落 → 一键中文翻译；
  - 复制 `#HEX` / `rgb()` 颜色 → 色块预览与格式互转；
  - 复制 URL 链接 → 离线生成原生二维码直接手机扫码。
- **下载进度 & 快捷倒计时**：自动监听浏览器/系统下载进度并在完成后自动入架暂存；控制中心提供 `5m / 15m / 25m` 一键倒计时，收起后在 L1 胶囊实时滚动剩余时间。

### 5. 微信 4.0 / QQ 精准隐私轻弹胶囊 & 拖动文件暂存岛
- **精准隐私轻弹 + 托盘直唤**：仅显示「发件人 + 发来 N 条微信消息」不暴露正文，4 秒自动收回；点击直达后台已登录的微信 4.0 / QQ 主窗口（杜绝误开第二个登录窗）并立即自动收起灵动岛；正在微信/QQ 前台聊天时自动静默不打扰。
- **全局拖拽自动感应（Drop Shelf）**：桌面或资源管理器拖动文件瞬间自动弹出 `340×76` 投递区，松手即暂存，支持单个或一键拖出全部到微信、QQ 与网页上传框。

<div align="center">
  <img src="docs/images/drop-zone.png" width="480" alt="拖动文件自动弹出投递区"/>
  <br/>
  <img src="docs/images/drop-shelf.png" width="480" alt="文件暂存架面板"/>
</div>

### 6. 网易云 + QQ 音乐双引擎、Win11 毛玻璃与截屏友好
- **双引擎逐句歌词 & 60fps 频谱**：融合 SMTC、网易云 `cloudmusic.elog` 原生进度解析与 QQ 音乐歌词兜底；60fps 专辑主色调对称波形 + 256 点 Hann 窗真 FFT 28 柱频谱。
- **双原生视觉材质 + 全模式可截屏**：
  - **纯黑深邃**：`#060608` 原生纯黑 + Live Activity 1px 顶部微光描边，待机接近 `0%` CPU；
  - **Win11 毛玻璃**：后台 0.5× 高斯模糊 + `128×128` 亚克力微颗粒噪点 + 实时桌面亮度护眼调色；关闭「录屏/截屏时隐藏」后保持 `WDA_NONE`，系统截图、微信截图、Snipaste 与 OBS 均可完整采集，面板右上角支持 **📌 钉住**。
- **5 标签极简导航 & 5 分页设置**：主导航精简为 **`AI` · `音乐` · `暂存` · `桌面` · `设置`**；「桌面」含 `控制中心 | 消息 | 应用 | 天气`（支持 IP 智能定位），「设置」含 **`外观` | `AI · MCP` | `邮箱` | `通知` | `系统`**。

<div align="center">
  <img src="docs/images/music-panel.png" width="45%" alt="Apple Music 风格音乐与歌词面板"/>
  &nbsp;&nbsp;
  <img src="docs/images/control-center.png" width="45%" alt="Apple Bento 控制中心"/>
</div>
<br/>
<div align="center">
  <img src="docs/images/weather-panel.png" width="45%" alt="7日天气渐变温度条面板"/>
  &nbsp;&nbsp;
  <img src="docs/images/settings-dark.png" width="45%" alt="极简分组设置面板"/>
</div>

---

## 快速开始

### 直接下载体验（推荐）
前往右侧 **[Releases](https://github.com/shutterfree/Windows-Island/releases)** 下载最新版 **`Island.exe`**（v4.1 独立压缩单文件版，约 70 MB，**无需安装 .NET 运行时**，双击即可运行）。

### 从源码编译

```powershell
git clone https://github.com/shutterfree/Windows-Island.git
cd Windows-Island

# 开发运行
dotnet run -c Release

# 发布压缩独立单文件版（免装 .NET 运行时）
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish-release
```

> **使用小贴士**：
> - **召唤与快捷键**：鼠标移至屏幕顶部正中或按 `Alt + Space` 随时唤出，`Ctrl + ,` 直达设置，按 `Esc` 收起或急停 AI 任务。
> - **配置邮箱验证码**：打开 `设置 → 邮箱`，选择 QQ / Gmail 预设填入 **16 位授权码 / 应用专用密码**（非登录密码）并点「测试连接」即可开启实时监听。
> - **接入外部 AI（MCP / Hook）**：在 `设置 → AI · MCP` 复制 `http://127.0.0.1:47825/mcp` 配置到任意支持 MCP 的 AI 客户端；Antigravity 用户可按 [examples/antigravity-hooks/README.md](examples/antigravity-hooks/README.md) 开启岛内审批与任务完成播报。

---

## 项目结构

```text
Windows-Island/
├── App.xaml / App.xaml.cs               # 单实例互斥锁、全局异常日志与共享 HttpClient
├── MainWindow.xaml                      # 极简视觉树、审批/验证码/剪贴板/微露隐私胶囊与面板钉住按钮
├── MainWindow.xaml.cs                   # 弹簧状态机、自动隐藏、Alt+Space 热键、截屏守护与双向 MCP 分发
├── MainWindow.Panels.cs                 # 5 标签面板、5 分页设置、邮箱管理、固定底栏对话与 256 点 FFT 频谱
├── Rendering/
│   ├── BackdropCaptureService.cs        # 后台 0.5× 高斯模糊、实时亮度采样与瞬时无闪烁 WDA 截屏兼容
│   ├── LiquidGlassShader.cs             # 运行时 HLSL 着色器辅助
│   ├── DisplacementMapGenerator.cs      # 圆角 SDF 位移贴图生成
│   └── SpringAnimator.cs                # 可打断二阶阻尼弹簧物理引擎
├── Services/
│   ├── MailMonitorService.cs            # 官方 MailKit IMAP IDLE 实时邮箱监听、代理自适应与验证码提取
│   ├── PrivacyMonitorService.cs         # 系统 ConsentStore + WASAPI 相机/麦克风监听与一键静音
│   ├── SmartClipboardService.cs         # 智能剪贴板识别（报错/翻译/色值/离线 ISO 18004 二维码）
│   ├── DownloadMonitorService.cs        # 下载文件夹实时进度监控与完成自动入架暂存
│   ├── IslandMcpServerService.cs        # 零依赖本机 Streamable HTTP MCP Server（8 工具 + /api/approval）
│   ├── AiAssistantService.cs            # OpenAI 兼容流式对话、30 步长链路闭环与纯文本自动降级
│   ├── DesktopAutomationService.cs      # 原生 C# Codex 风格 window2 控电脑引擎
│   ├── BrowserAutomationService.cs      # 原生 C# Edge/Chrome CDP 浏览器接管引擎
│   ├── McpClientService.cs              # 标准 MCP Client（stdio + Streamable HTTP/SSE，按需懒加载）
│   ├── ScreenVisionHelper.cs            # 全屏 / 框选 / PrintWindow 高清截图与 Set-of-Mark 标注
│   ├── MessageIslandService.cs          # 微信 4.0 / QQ 隐私监听、前台静默与 Antigravity Toast 去重
│   ├── MediaCoordinator.cs              # SMTC + 网易云 elog + QQ 音乐双引擎媒体总控
│   ├── LyricsService.cs                 # 双源歌词调度、封面拉取与 LRC 解析
│   ├── QQMusicLyrics.cs / Playback.cs   # QQ 音乐歌词接口与播控兜底
│   ├── NetEaseLyrics.cs / LogReader.cs  # 网易云音乐歌词接口与原生日志进度解析
│   ├── FileShelfService.cs              # 文件拖拽暂存架管理
│   ├── HardwareAlertService.cs          # 电源、Caps Lock、蓝牙音频微提醒与全局 Esc 急停钩子
│   ├── SystemMonitorService.cs          # 微信/QQ 托盘直唤、截屏识别、原生 NAudio+COM 音频切换与网速采样
│   ├── IconCacheService.cs              # Win32 异步图标提取与有界缓存
│   └── ConfigService.cs                 # JSON 原子持久化与 DPAPI 凭据加密
└── examples/
    └── antigravity-hooks/               # 可选 Antigravity Hook 联动示例（岛内权限审批 + 任务完成播报）
```

---

## 致谢与开源协议

- **灵感与基础架构来源**：本项目基于并受启发于 [yyyy-c77/Windows-Island](https://github.com/yyyy-c77/Windows-Island) 进行深度重构、界面美化与功能扩展，特此致谢原作者！
- **微交互灵感**：按压反馈与状态胶囊微交互部分受启发于 [csuyincs-creator/dawnui](https://github.com/csuyincs-creator/dawnui)，并结合 Apple HIG Dark Mode 与 Windows 11 Fluent 2 规范在纯原生 WPF 中独立重制。
- **第三方开源库**：使用了 `MailKit` / `MimeKit`、`NAudio`、`System.Management` 及网易云日志解码思路（参考自 [Coooookies/netease-cloudmusic-detector](https://github.com/Coooookies/netease-cloudmusic-detector)），完整声明保留于 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。
- 本项目基于 **MIT License** 开源，欢迎提 Issue、PR 或点亮一颗 **Star** 支持！
