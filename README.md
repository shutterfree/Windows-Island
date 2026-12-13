<div align="center">

# Windows Island · 灵动岛

**专为中文桌面生态与 AI 连续操控深度打磨的 Windows 极简原生灵动岛（v4.0）**  
*A minimalist, tactile Dynamic Island for Windows 10/11 — built with .NET 8, WPF, HLSL Shaders, Codex-style Computer Use, Browser CDP & Bi-Directional MCP.*

[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)
[![Architecture](https://img.shields.io/badge/Arch-x64-success?style=flat-square)]()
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

## 项目简介

市面上大多数开源 Windows 灵动岛只适配了 Spotify 与标准 UWP 通知，在国内日常桌面环境下经常遇到**网易云没歌词进度、QQ 音乐不识别、微信 4.0 托盘后台不弹窗或乱报发件人、常驻顶部挡视线、液态玻璃白底看不清字**等痛点。

**Windows Island v4.0** 基于 **.NET 8 + WPF + Win32 / HLSL 着色器** 原生构建（零 WebView2 / Electron 套壳），融合 **DawnUI 启发式暗黑工业极简 + 破晓橙（`#FE4D00`）弹性微交互**，完整实现：
- **Codex 级原生 30 步连续 Computer Use + Edge/Chrome CDP 浏览器控制**（自动扫描电脑应用、窗口句柄绑定、编号无障碍控件树 + Set-of-Mark 窗口高清截图 + 操作后自动回传状态 + 纯文本模型自动兼容）
- **双向 MCP 协议**（既可挂载外部开源 MCP 工具，自身也是标准本地 MCP Server，供 Antigravity / Cursor / Claude / Muse 等外部 AI 直接向灵动岛推送胶囊提醒与文件）
- **DawnUI 弹性微交互 UI**（按压回弹按钮、弹性过冲拨动开关、精密仪表滑块、黑白高对比胶囊导航与脉冲步数胶囊）
- **自动隐藏幽灵模式 + 拖动文件自动弹出暂存岛**
- **微信 4.0 / QQ 精准隐私轻弹胶囊 + 网易云 / QQ 音乐双引擎逐句歌词**
- **双材质外观**：**纯黑深邃**（iPhone / macOS 灵动岛）与 **Win11 原生亚克力毛玻璃**（柔和背景虚化 + 微颗粒噪点纹理 + 白底自适应护眼着色）

---

## 核心特性

### 1. Codex 级 30 步连续 Computer Use + 原生浏览器 CDP 操控
- **原生 `window2` 桌面连续操控引擎**：借鉴 Codex Computer Use 的「观测 → 动作并自动刷新 → 验证」闭环：
  - **全机应用发现 & 窗口绑定**：自动扫描运行窗口与开始菜单已安装软件（`list_apps` / `launch_app`），所有操作按 `window_id` 自动前置激活目标窗口；
  - **编号无障碍控件树 + Set-of-Mark 窗口级高清截图**：`get_window_state` 一次提取编号 `[0][1][2]` 控件、当前焦点 `focused_element`、文档正文 `document_text` 及窗口高清截图（`PrintWindow` 优先）；
  - **按编号精准操作 & Act-and-Refresh 自动刷新**：`click(element_index)` / `set_value` / `perform_secondary_action` / `type_text` / `press_key` / `scroll` / `drag` 执行后自动等待并回传最新窗口状态，**单次任务支持最多 30 步丝滑连续操作**；
  - **纯文本模型自动兼容**：即使配置 `deepseek-chat` 等纯文本模型，也能自动降级为纯编号无障碍树 + DOM 模式零报错连操电脑；视觉模型自动启用 2 帧滑动窗口防上下文膨胀。
- **原生 Edge / Chrome CDP 浏览器接管**：零外部扩展依赖，内置 `browser_list_tabs` / `browser_open_url` / `browser_get_page` / `browser_click` / `browser_type` / `browser_scroll` / `browser_navigate_history`，首次调用自动拉起保留登录态的 AI 专用浏览器，像浏览器插件一样直接读 DOM、填表单、点击网页。
- **动态安全护栏 & DawnUI 脉冲胶囊**：安全查询自动放行；首次交互点 **「本次全程允许」** 即可 30 步全程无弹窗推进（遇到 PowerShell 或删除/支付等高危按钮仍自动二次拦截确认）；执行时顶部自动收起为 `356×54` **脉冲步数胶囊**，按 **`Esc`** 全局毫秒级急停。

<div align="center">
  <img src="docs/images/ai-panel.png" width="480" alt="AI 连续对话与 Computer Use 面板"/>
</div>

### 2. 双向 MCP 协议（`Streamable HTTP 2025-03-26` + `stdio`）
- **对外当 MCP Server（AI 的桌面显示屏）**：默认在 `http://127.0.0.1:47825/mcp` 提供 7 个标准工具（`island_notify`、`island_live_activity`、`island_stage_files`、`island_media_control`、`island_open_panel`、`island_get_status`、`island_set_theme`）。在 **设置 → AI · MCP** 中一键复制地址或 JSON，即可接入 **Antigravity / Cursor / Claude / Codex / Muse**，让外部 AI 在任务完成、请求权限或产出文件时直接推送到灵动岛。
- **对内当 MCP Client**：兼容标准 `mcp_servers.json`（支持 `stdio` 与 `HTTP/SSE`），内置 `CursorTouch Windows-MCP`、`Playwright`、`Filesystem` 一键模板，按需懒加载、待机零占用。

### 3. 现代极简菜单 & 自动隐藏幽灵模式
- **5 标签极简导航 + 4 分页设置**：主导航精简为 **`AI` · `音乐` · `暂存` · `桌面` · `设置`**；「桌面」内置 4 段子栏（`控制中心 | 消息 | 应用 | 天气`），「设置」拆分为 4 个直观子页（**`外观` | `AI · MCP` | `通知` | `系统`**），告别冗长翻页。
- **平常隐身不挡视线**：默认开启自动隐藏幽灵模式——空闲时自动上滑隐身并开启点击穿透；鼠标轻触屏幕顶部正中或按 **`Alt + Space`** 瞬间召唤，按 **`Esc`** 立刻收起。
- **默认支持截屏 / 录屏采集**：纯黑模式下 OBS、微信截图与系统截图均可正常捕捉灵动岛，设置中亦保留隐私隐藏开关。

### 4. 拖动文件自动弹出暂存岛（Drop Shelf）
- **全局拖拽自动感应**：在桌面或文件资源管理器中**只要开始拖动文件**，即使开启了自动隐藏，顶部也会立刻弹出 `340×76` 虚线文件投递小窗，松手即可暂存；未投递松手自动收回。
- **常驻拖放区 & 一键拖出**：「暂存」面板无论空或满始终展示清晰拖放区，切换窗口后按住单个文件或点 **「拖出全部」** 即可直接拖进微信、QQ 或浏览器上传框。

<div align="center">
  <img src="docs/images/drop-zone.png" width="480" alt="拖动文件自动弹出投递区"/>
  <br/>
  <img src="docs/images/drop-shelf.png" width="480" alt="文件暂存架面板"/>
</div>

### 5. 微信 4.0 / QQ 精准隐私轻弹胶囊
- **轻量直弹 & 严格隐私保护**：收到消息时顶部纯黑胶囊轻盈舒展为 `332×54` 专属通知条，内置高清矢量微信图标，仅显示 **「发件人 + 发来 N 条微信消息」**，不暴露聊天正文，4 秒后静默收回（悬停暂停，左键直达窗口，右键忽略）。
- **无侵入精准识别（v3.5 升级）**：采用 Windows 系统通知优先解析（支持自动从正文前缀提取微信 4.0 发件人）+ **UIA 未读快照 Diff 比对**（只认真正新增未读的联系人，彻底杜绝置顶旧未读群导致的乱报人名与内部弹窗误触）。

### 6. 网易云音乐 + QQ 音乐双引擎 & Win11 亚克力毛玻璃
- **双引擎歌词与 0ms 播控**：融合 SMTC、网易云 `cloudmusic.elog` 原生进度解析与 QQ 音乐双源歌词兜底；L2 悬停卡片展示专辑封面 + 歌名/歌词双行层次（自动过滤作词作曲元数据行）；60fps 专辑主色调 5 柱对称波形 + 256 点 Hann 窗真 FFT 28 柱频谱。
- **双原生视觉材质 & 独立音量 HUD**：
  - **纯黑深邃（默认）**：`#060608` 原生纯黑 + 极细顶部微光描边，待机接近 `0%` CPU。
  - **Win11 毛玻璃**：后台线程 0.5× 高斯模糊 + 程序化 `128×128` 亚克力微颗粒噪点 + 1px Fluent 高光描边 + 实时桌面亮度自适应护眼调色，无折射变形、在纯白网页上方文字依然清晰。
  - **独立音量 HUD 胶囊**：调节系统音量时直接轻弹为 `280×44` 紧凑胶囊（动态音量 Fluent 图标 + 丝滑进度条 + 百分比），告别多余空框。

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
前往右侧 **[Releases](https://github.com/shutterfree/Windows-Island/releases)** 下载最新版 **`Windows-Island-v4.0-win-x64.zip`**，解压后双击 `Island.exe` 即可运行（需安装 [.NET 8.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)）。

### 从源码编译

```powershell
git clone https://github.com/shutterfree/Windows-Island.git
cd Windows-Island

# 开发运行
dotnet run -c Release

# 发布单文件版本
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

> **使用小贴士**：
> - **召唤灵动岛**：默认开启自动隐藏，鼠标移至屏幕顶部正中停顿片刻，或按 `Alt + Space` 即可唤出；按 `Esc` 收起（AI 控电脑时按 `Esc` 立即急停）。
> - **接入其他 AI（MCP）**：在灵动岛 `设置 → AI · MCP` 中复制本机地址 `http://127.0.0.1:47825/mcp` 或标准 JSON，粘贴到 Antigravity / Cursor / Claude / Muse 即可联动。
> - **微信发件人识别**：建议在微信「设置 → 通知」与 Windows 系统通知中允许微信通知，以获得 100% 精准的发件人名称显示。

---

## 项目结构

```text
Windows-Island/
├── App.xaml / App.xaml.cs               # 单实例互斥锁、全局异常日志与共享 HttpClient
├── MainWindow.xaml                      # 4 层极简视觉树、AI 实时胶囊、固定底栏宿主与自定义控件模板
├── MainWindow.xaml.cs                   # 弹簧状态机、自动隐藏、Alt+Space 热键、全局拖拽与双向 MCP 分发
├── MainWindow.Panels.cs                 # 极简 5 标签面板、4 分页设置、固定底栏连续对话与 256 点 FFT 频谱
├── Rendering/
│   ├── LiquidGlassShader.cs             # 运行时 D3DCompile 编译 HLSL ps_2_0 折射着色器
│   ├── DisplacementMapGenerator.cs      # 胶囊态 / 面板态圆角 SDF 透镜位移贴图生成
│   ├── BackdropCaptureService.cs        # 后台 0.5× 降采样、3-Pass 高斯模糊与实时亮度采样
│   └── SpringAnimator.cs                # 可打断二阶阻尼弹簧物理引擎
└── Services/
    ├── AiAssistantService.cs            # OpenAI 兼容流式对话、30 步长链路闭环、2 帧视觉窗与纯文本自动降级
    ├── DesktopAutomationService.cs      # 零依赖原生 C# Codex 风格 window2 控电脑引擎（应用扫描 + 编号 UIA + 键鼠）
    ├── BrowserAutomationService.cs      # 零依赖原生 C# Edge/Chrome CDP 浏览器接管引擎（编号 DOM + 填表 + 滚动）
    ├── McpClientService.cs              # 标准 MCP Client（stdio + Streamable HTTP/SSE，按需懒加载）
    ├── IslandMcpServerService.cs        # 零依赖本机 Streamable HTTP MCP Server（对外暴露 7 工具）
    ├── ScreenVisionHelper.cs            # 全屏 / 框选 / PrintWindow 窗口级高清截图与 Set-of-Mark 编号标注
    ├── MessageIslandService.cs          # 微信 4.0 / QQ 精准隐私监听（Toast 优先 + UIA 未读 Diff）
    ├── MediaCoordinator.cs              # SMTC + 网易云 elog + QQ 音乐双引擎媒体总控
    ├── LyricsService.cs                 # 双源歌词调度、封面拉取与 LRC 解析
    ├── QQMusicLyrics.cs / Playback.cs   # QQ 音乐歌词接口与播控兜底
    ├── NetEaseLyrics.cs / LogReader.cs  # 网易云音乐歌词接口与原生日志进度解析
    ├── FileShelfService.cs              # 文件拖拽暂存架管理
    ├── HardwareAlertService.cs          # 电源、Caps Lock、蓝牙音频微提醒与全局 Esc 急停钩子
    ├── SystemMonitorService.cs          # 多屏/全屏检测、音量通知与后台网速采样
    ├── IconCacheService.cs              # Win32 异步图标提取与有界缓存
    └── ConfigService.cs                 # JSON 配置原子持久化
```

---

## 致谢与开源协议

- **灵感与基础架构来源**：本项目基于并受启发于 [yyyy-c77/Windows-Island](https://github.com/yyyy-c77/Windows-Island) 进行深度重构、界面美化与功能扩展，特此致谢原作者！
- **微交互与暗黑视觉灵感**：v4.0 的黑曜石极简配色、破晓橙（`#FE4D00`）单点视觉强调与弹性微交互风格受启发于 [csuyincs-creator/dawnui](https://github.com/csuyincs-creator/dawnui)（所有 WPF 模板与动画均为纯原生 C#/XAML 独立重制）。
- 网易云本地日志字节解码思路参考自 [Coooookies/netease-cloudmusic-detector](https://github.com/Coooookies/netease-cloudmusic-detector)（MIT License，完整声明保留于 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)）。
- 本项目基于 **MIT License** 开源，欢迎提 Issue、PR 或点亮一颗 **Star** 支持！
