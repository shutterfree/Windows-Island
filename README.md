<div align="center">

# Windows Island · 灵动岛

**专为中文桌面生态与 AI 协同深度打磨的 Windows 原生灵动岛（v4.3）**  
*A tactile, Apple HIG–crafted Dynamic Island for Windows 10/11 — built with .NET 8, WPF, Native IMAP & Toast OTP, Live Weather Vector Icons, Smart Drop Shelf, Privacy Micro-Peek & Bi-Directional MCP.*

[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)
[![Release](https://img.shields.io/badge/Release-v4.3%20Standalone%20(~70%20MB)-success?style=flat-square)](https://github.com/shutterfree/Windows-Island/releases)
[![MCP](https://img.shields.io/badge/MCP-Streamable%20HTTP%202025--03--26-7C3AED?style=flat-square)](https://modelcontextprotocol.io/)
[![License](https://img.shields.io/badge/License-MIT-green?style=flat-square)](LICENSE)

<br/>

<img src="docs/images/hero-morph.gif" width="760" alt="Windows Island 灵动岛动效展示"/>
<br/>
<img src="docs/images/tri-state.gif" width="760" alt="L1 胶囊 / L2 快捷栏 / L3 展开面板三态丝滑切换"/>

</div>

---

## v4.3 核心更新

- **Apple HIG 视觉与交互全面进化**：
  - **L1 精简常驻仪表胶囊**：非自动隐藏态告别“空白黑条”，常驻展示等宽时间 + 多色矢量天气图标与温度 + 未读/暂存蓝微点；
  - **5 层动态扩散柔影 & 顶部光学微高光**：阴影随 L1 → L3 高度平滑扩散，Win11 毛玻璃模式下 Bento 卡片具备通透层级，白底网页上依旧清晰锐利；
  - **粘性二级分段导航 & 丝滑切页动效**：滚动页面时二级页签始终吸顶不消失，主/子标签切换加入 150ms 轻柔淡入上浮（遵循系统减弱动态效果）；
  - **L2 内联微胶囊徽章**：消息与暂存数量改为 `[🔔 19]` 并排微胶囊，彻底消除数字角标遮挡图标；
  - **AI 富文本渲染**：助手回复支持原生渲染 `**加粗**`、`` `行内代码` `` 与标题列表，告别原始星号与反引号。
- **核心体验打磨与防误触**：
  - **彻底修复拖动窗口误触暂存投递区**：引入 Win32 `GUI_INMOVESIZE` 窗口移动/缩放拦截与可见 Shell `SysDragImage` 顶部接近区校验，拖窗、拖浏览器标签页、选字均 **0 误触**，只有真正把文件拖向屏幕顶中灵动岛时才弹出投递区；
  - **180ms 悬停防误触延迟（可调）+ 直接水平拖动**：划过浏览器顶部标签页不误触炸开，点击胶囊始终 0ms 瞬开；按住 L1/L2 空白处可直接左右拖动位置（±12px 自动磁吸居中）；
  - **`Esc` 一键回 L1 + 托盘左键显隐 + 截图前自动收起**：按 `Esc` 稳定直接收起回 L1 不反弹；点击系统托盘图标左键一键显隐/唤出；点控制中心「截图」先自动收起面板再启动系统截图。
- **架构重构与瘦身**：
  - **移除冗余「应用」模块**：桌面二级栏精简为 **`控制中心 | 消息 | 天气`**，同时彻底清理后台窗口定时扫描；
  - **重构控制中心与设置归属**：将 **电池电量胶囊、音量/亮度滑块、音频输出一键秒切（零延迟热缓存）、锁屏/睡眠/清空回收站、可复制内联翻译卡片** 统一归入「控制中心」；「设置」聚焦为 **`外观 | AI · MCP | 邮箱 | 通知与通用`** 4 页纯偏好，并在底部补齐「退出 Windows Island」；
  - **天气升级**：全套纯 WPF 多色矢量天气图标（彻底杜绝雪花等缺字方框）、修复 `-0°` 负零显示、7 天预报全屏零裁切右对齐展示、新增每 30 分钟自动刷新与手动刷新按钮；
  - **安装包瘦身 5 MB+**：裁剪多余卫星语言包并清理历史着色器死代码，独立单文件 `Island.exe` 从 `75.6 MB` 降至 **`70.5 MB`**。

---

## 核心特性一览

### 1. 双向 MCP 协议 & 岛内交互式 AI 权限审批
- **对外当 MCP Server（外部 AI → 灵动岛）**：默认在 `http://127.0.0.1:47825/mcp` 暴露 8 个标准工具（`island_notify`、`island_request_approval`、`island_live_activity`、`island_stage_files`、`island_media_control`、`island_open_panel`、`island_get_status`、`island_set_theme`），在 **设置 → AI · MCP** 一键复制地址或 JSON 即可接入 **Antigravity / Cursor / Claude / Codex / Muse**。
- **可选 Antigravity Hook 联动示例**：仓库内置脱敏示例 [examples/antigravity-hooks/](examples/antigravity-hooks/)，3 步开启「灵动岛内直接点允许/拒绝 AI 高危命令」与「任务完成前台静默播报」。
- **岛内快捷问答 + 看屏幕识图 + 外部 MCP 客户端**：在灵动岛输入框直接调用自己配置的 OpenAI 兼容 API（支持全屏/框选截图提问与富文本回复）；兼容标准 `mcp_servers.json`（`stdio` 与 `HTTP/SSE`），内置 `Playwright-MCP`、`CursorTouch Windows-MCP`、`Filesystem` 一键模板。

<div align="center">
  <img src="docs/images/ai-approval.gif" width="680" alt="AI 权限请求直达灵动岛交互式审批"/>
  <br/><br/>
  <img src="docs/images/ai-quick-bar.png" width="520" alt="Win11 毛玻璃 L2 悬停快捷栏与并排微胶囊徽章"/>
</div>

### 2. 原生 IMAP 实时邮箱 + 系统通知双通道验证码提取
- **主力覆盖 QQ 邮箱 / Gmail / 网易 163 / 阿里邮箱及任意 IMAP 服务器**：内置官方 `MailKit 5.1` 协议栈，自动识别系统代理与直连回退，支持 `IDLE` 长连接实时推送。
- **Outlook 零配置兜底 + 微软「一次性代码」精准识别**：完整识别微软「一次性代码 / 单次使用代码 / 安全代码 / single-use code」、Google `G-` 码、OpenAI `code is` 等格式；个人版 Outlook/Hotmail 开启 Windows 桌面通知即可零配置自动提取上岛。
- **一键复制 & 可控清理**：支持自动复制并在 45 秒后自动清除剪贴板；胶囊支持 `×` 或右键秒关；「桌面 → 消息」支持单条删除与一键清空；所有授权码经 Windows DPAPI 本地加密保存。

<div align="center">
  <img src="docs/images/otp-copy.gif" width="680" alt="邮件与系统通知验证码自动提取并一键复制"/>
</div>

### 3. 智能文件暂存岛（Drop Shelf）与智能剪贴板
- **零误触全局文件拖拽感应**：从资源管理器或桌面把文件拖向屏幕顶部灵动岛时自动弹出 `340×76` 投递区，松手即暂存，支持单个或一键拖出全部到微信、QQ 与网页上传框（拖动窗口、浏览器标签页与选中文本绝不误触）。
- **智能剪贴板微动作（Smart Clipboard）**：
  - 复制代码报错栈 → 一键发给 AI 诊断；
  - 复制英文段落 → 翻译并在控制中心生成**可复制内联翻译卡片**；
  - 复制 `#HEX` / `rgb()` 颜色 → 色块预览与格式互转；
  - 复制 URL 链接 → 离线生成原生二维码手机扫码直达。

<div align="center">
  <img src="docs/images/drop-clipboard.gif" width="680" alt="文件拖拽暂存架与智能剪贴板微动作"/>
</div>

### 4. 微信 4.0 / QQ 精准隐私轻弹、双引擎音乐与隐私微露灯
- **精准隐私轻弹 + 托盘安全唤醒**：仅显示「发件人 + 发来 N 条微信消息」不泄正文；点击通过 4 级原生托盘安全机制直达后台微信 4.0 / QQ 主窗口（无白屏卡死、不多开）并立即收起；前台聊天时自动静默不打扰。
- **网易云 + QQ 音乐双引擎逐句歌词 & 60fps 频谱**：融合 SMTC、网易云 `cloudmusic.elog` 原生进度解析与 QQ 音乐歌词库；60fps 专辑主色调对称波形 + 256 点真 FFT 频谱。
- **单次隐藏 / 暂不打扰 + 隐私微露胶囊**：听歌时右键顶部胶囊或点眼睛图标即可**单次隐藏**；麦克风或摄像头开启时自动弹出提醒，自动隐藏态在顶边露出精致隐私微露胶囊并支持一键闭麦。

<div align="center">
  <img src="docs/images/wechat-music-privacy.gif" width="680" alt="微信隐私轻弹、音乐歌词波形与隐私微露灯"/>
</div>

### 5. Apple Bento 控制中心、7 天矢量天气与极简分组设置
- **纯黑深邃** 与 **Win11 毛玻璃** 双原生材质，全模式支持系统截图、微信截图、Snipaste 与 OBS 完整采集，面板右上角支持 **📌 钉住**。
- **桌面（3 粘性页签）**：`控制中心`（Wi-Fi/蓝牙、5/15/25/45m 番茄钟、截图/翻译、电量+音量/亮度+音频输出秒切、Spotlight 网页搜索、锁屏/睡眠/回收站）· `消息`（邮箱收件箱 + 微信/QQ/系统通知）· `天气`（IP 自动定位 + 30 分钟自动刷新 + 多色矢量 7 天预报）。
- **设置（4 粘性页签）**：`外观`（材质、显隐、悬停防误触延迟、多屏与水平偏移）· `AI · MCP` · `邮箱` · `通知与通用`（含开机自启、剪贴板历史与退出应用）。

<div align="center">
  <img src="docs/images/control-center.png" width="46%" alt="v4.3 Apple Bento 控制中心与音频输出秒切"/>
  &nbsp;&nbsp;
  <img src="docs/images/weather-panel.png" width="46%" alt="v4.3 Win11 毛玻璃 7 天多色矢量天气面板"/>
</div>
<br/>
<div align="center">
  <img src="docs/images/ai-panel.png" width="46%" alt="v4.3 AI 快捷问答与多模态识图面板"/>
  &nbsp;&nbsp;
  <img src="docs/images/settings-dark.png" width="46%" alt="v4.3 粘性 4 页签极简分组设置与悬停防误触"/>
</div>

---

## 快速开始

### 直接下载体验（推荐）
前往右侧 **[Releases](https://github.com/shutterfree/Windows-Island/releases)** 下载最新版 **`Island.exe`**（v4.3 独立压缩单文件版，约 **70.5 MB**，**无需安装 .NET 运行时**，双击即可运行）。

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
> - **召唤、拖拽与单次隐藏**：鼠标停靠顶边、点击托盘图标或按 `Alt + Space` 随时唤出，`Ctrl + ,` 直达设置，`Esc` 直接收起回 L1；按住 L1/L2 空白区可直接左右拖动；放歌不想被打扰时**右键点顶部胶囊**即可单次隐藏。
> - **配置邮箱验证码**：打开 `设置 → 邮箱`，选择 QQ / Gmail / 163 / 阿里预设填入 **16 位授权码 / 应用专用密码**（非登录密码）并点「测试连接」；Outlook 用户保持 Windows 桌面通知开启即可自动提取一次性代码。
> - **接入外部 AI（MCP / Hook）**：在 `设置 → AI · MCP` 复制 `http://127.0.0.1:47825/mcp` 配置到任意支持 MCP 的 AI 客户端；Antigravity 用户可按 [examples/antigravity-hooks/README.md](examples/antigravity-hooks/README.md) 开启岛内审批与任务完成播报。

---

## 项目结构

```text
Windows-Island/
├── App.xaml / App.xaml.cs               # 单实例互斥锁、二次启动唤醒信号与全局异常日志
├── MainWindow.xaml                      # 5 层动态阴影、顶光微折射、L1 仪表胶囊、粘性二级导航与交互胶囊
├── MainWindow.xaml.cs                   # 弹簧状态机、悬停防误触、水平拖拽、窗拖防误触、托盘左键与双向 MCP
├── MainWindow.Panels.cs                 # 5 主标签、粘性子导航、控制中心、7 天矢量天气、Markdown AI 对话与 4 页设置
├── Rendering/
│   ├── BackdropCaptureService.cs        # 后台 0.5× 高斯模糊、128×128 亚克力噪点、实时亮度护眼与无闪烁 WDA 截屏
│   └── SpringAnimator.cs                # 可打断二阶阻尼弹簧物理引擎（60fps 零待机开销）
├── Services/
│   ├── MailMonitorService.cs            # 官方 MailKit IMAP IDLE 实时邮箱监听、代理自适应与高精度验证码提取
│   ├── PrivacyMonitorService.cs         # 系统 ConsentStore + WASAPI 相机/麦克风监听与一键静音
│   ├── SmartClipboardService.cs         # 智能剪贴板识别（报错/翻译/色值/离线 ISO 18004 二维码）
│   ├── DownloadMonitorService.cs        # 下载文件夹实时进度监控与完成自动入架暂存
│   ├── IslandMcpServerService.cs        # 零依赖本机 Streamable HTTP MCP Server（8 工具 + /api/approval）
│   ├── AiAssistantService.cs            # OpenAI 兼容流式对话、看屏幕识图与外部 MCP 工具调度
│   ├── McpClientService.cs              # 标准 MCP Client（stdio + Streamable HTTP/SSE，按需懒加载）
│   ├── ScreenVisionHelper.cs            # 全屏 / 框选高清截图辅助
│   ├── MessageIslandService.cs          # 微信 4.0 / QQ 隐私监听、权限热挂接、前台静默与系统通知验证码提取
│   ├── MediaCoordinator.cs              # SMTC + 网易云 elog + QQ 音乐双引擎媒体总控
│   ├── LyricsService.cs                 # 双源歌词调度、封面拉取与 LRC 解析
│   ├── QQMusicLyrics.cs / Playback.cs   # QQ 音乐歌词接口与播控兜底
│   ├── NetEaseLyrics.cs / LogReader.cs  # 网易云音乐歌词接口与原生日志进度解析
│   ├── FileShelfService.cs              # 文件拖拽暂存架管理
│   ├── HardwareAlertService.cs          # 电源、Caps Lock、蓝牙音频微提醒与全局 Esc 钩子
│   ├── SystemMonitorService.cs          # 微信/QQ 4 级托盘唤醒、截屏识别、热缓存 NAudio+COM 音频切换与锁屏/睡眠
│   ├── IconCacheService.cs              # Win32 异步图标提取与有界缓存
│   └── ConfigService.cs                 # JSON 原子持久化与 Windows DPAPI 凭据加密
└── examples/
    └── antigravity-hooks/               # 可选 Antigravity Hook 联动示例（岛内权限审批 + 任务完成播报）
```

---

## 致谢与开源协议

- **灵感与基础架构来源**：本项目基于并受启发于 [yyyy-c77/Windows-Island](https://github.com/yyyy-c77/Windows-Island) 进行深度重构、界面美化与功能扩展，特此致谢原作者！
- **微交互灵感**：按压反馈与状态胶囊微交互部分受启发于 [csuyincs-creator/dawnui](https://github.com/csuyincs-creator/dawnui)，并结合 Apple Human Interface Guidelines (Dark Mode / Dynamic Island) 与 Windows 11 Fluent 2 规范在纯原生 WPF 中独立重制。
- **第三方开源库**：使用了 `MailKit` / `MimeKit`、`NAudio`、`System.Management` 及网易云日志解码思路（参考自 [Coooookies/netease-cloudmusic-detector](https://github.com/Coooookies/netease-cloudmusic-detector)），完整声明保留于 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。
- 本项目基于 **MIT License** 开源，欢迎提 Issue、PR 或点亮一颗 **Star** 支持！
