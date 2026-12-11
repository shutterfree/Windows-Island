<div align="center">

# Windows Island · 灵动岛

**专为中文桌面生态深度打磨的 Windows 原生灵动岛组件（v3.5）**  
*A native, ultra-lightweight Dynamic Island for Windows 10/11 — built with .NET 8, WPF & HLSL GPU Shaders.*

[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)
[![Architecture](https://img.shields.io/badge/Arch-x64-success?style=flat-square)]()
[![License](https://img.shields.io/badge/License-MIT-green?style=flat-square)](LICENSE)

<br/>

<img src="docs/images/ai-quick-bar.png" width="520" alt="悬停 AI 快捷提问与看屏幕"/>
<br/>
<img src="docs/images/wechat-capsule.png" width="520" alt="微信轻打开专属胶囊"/>
<br/>
<img src="docs/images/music-wave.png" width="520" alt="60fps 音乐歌词与对称波形"/>

</div>

---

## 项目简介

市面上大多数开源 Windows 灵动岛只适配了 Spotify 与标准 UWP 通知，在国内日常桌面环境下经常遇到**网易云没歌词进度、QQ 音乐不识别、微信 4.0 最小化到托盘后毫无反应、常驻顶部遮挡视野、动画掉帧占资源**等痛点。

**Windows Island** 基于 **.NET 8 + WPF + Win32 / HLSL 着色器** 原生构建（无 WebView2 / Electron 套壳），采用 **Apple Bento 暗黑卡片设计语言**，在保持极低待机占用（纯黑待机接近 `0%` CPU）的同时，完整打通了 **AI 快捷问答与「看屏幕」多模态识图、自动隐藏幽灵模式、拖动文件自动弹出暂存岛、微信 4.0 / QQ 隐私轻弹通知、网易云 + QQ 音乐双引擎逐句歌词**以及**可选 GPU 液态玻璃折射主题**。

---

## 核心特性

### 1. AI 快捷问答 &「看屏幕」多模态识图（v3.5 新增）
- **悬停即问**：鼠标展开灵动岛或按下全局快捷键 `Alt + Space`，即可直接在顶部输入栏向 AI 提问并实时流式（SSE）输出回答，按 `Esc` 立刻收起。
- **一键「看屏幕」**：点击右侧「看屏幕」按钮（左键**一键截取当前屏幕**，右键**自由框选局部区域**），截图仅存内存不落盘、发完即清，AI 直接看懂你的报错弹窗、外语文档或图表并作答。
- **兼容主流大模型**：内置 OpenAI、DeepSeek、通义千问（Qwen-VL）、智谱（GLM-4V）、Gemini 与本地 Ollama 预设，自由填写任意 OpenAI 兼容接口即可使用。

<div align="center">
  <img src="docs/images/ai-panel.png" width="480" alt="AI 流式问答与识图面板"/>
</div>

### 2. 自动隐藏幽灵模式 & 录屏可见（v3.5 新增）
- **平常完全隐身不挡视线**：默认开启自动隐藏模式——空闲时自动向上滑出屏幕并启用 `WS_EX_TRANSPARENT` 鼠标穿透，完全不影响顶部标签页点击与观感。
- **双方式瞬间召唤**：鼠标轻触屏幕顶部正中边缘（约 `95ms`）或随时按 `Alt + Space` 即可丝滑唤出；播放音乐、来微信/QQ 消息或拖动文件时也会自动现身。
- **支持截屏 / 录屏采集**：纯黑灵动岛默认支持系统截图、微信截图与 OBS 录屏捕捉，同时在设置中保留「录屏/截屏时隐藏灵动岛」隐私开关。

### 3. 拖动文件自动弹出暂存岛（Drop Shelf）
- **全局拖拽自动感应**：在桌面或资源管理器中**只要按住拖动任意文件**，即使灵动岛处于自动隐藏状态，顶部也会立即弹出 `340×76` 虚线文件投递小窗，松手即可暂存；未投递时松开鼠标自动收回。
- **跨窗口一键拖出**：「暂存」面板常驻虚线拖放区与文件列表，切换窗口后按住单个文件或点击 **「拖出全部」**，即可直接拖进微信、QQ、浏览器上传框或任意文件夹。

<div align="center">
  <img src="docs/images/drop-zone.png" width="480" alt="拖动文件自动弹出投递区"/>
  <br/>
  <img src="docs/images/drop-shelf.png" width="480" alt="文件暂存架面板"/>
</div>

### 4. 微信 4.0 / QQ 专属「轻打开」隐私胶囊
- **轻量直弹，不乱撑状态栏**：收到新消息时，顶部纯黑胶囊轻盈舒展为 `332×54` 专属通知条，安静停留 4 秒后丝滑收起（鼠标悬停暂停收起，左键直达聊天窗口，右键即刻忽略）。
- **严格隐私保护**：内置高清矢量微信图标，仅展示**「谁发来新消息」**（同一联系人连发自动合并为 `发来 N 条微信消息`），不在屏幕顶部暴露具体聊天正文。
- **无侵入三通道引擎（安全不封号）**：不注入 DLL、不读内存——融合 `Windows 系统通知增量监听` + `任务栏闪烁 (HSHELL_FLASH) / WinEventHook` + `官方 UI Automation 辅助读取 & 托盘提示音感知`，完美兼容 **微信 4.0 (`Weixin.exe`)** 托盘后台唤醒。

### 5. 网易云音乐 + QQ 音乐双引擎上岛
- **多源无缝接管**：优先对接 Windows 系统媒体控制（SMTC），同时内置**网易云 `cloudmusic.elog` 原生精准进度解析**与 **QQ 音乐窗口 + WASAPI 音频峰值识别**，不开系统媒体控件也能稳定上岛。
- **双源歌词与 0ms 播控**：支持网易云 / QQ 音乐双歌词源交叉兜底与专辑封面氛围光；播控按钮采用 **0ms 乐观状态响应 + 全局媒体键兜底**，点击暂停/切歌零延迟。
- **iPhone 原生级波形**：胶囊态配备 **60fps 专辑主色调自适应 5 柱对称波形**；展开面板内置 **256 点 Hann 窗真 FFT 28 柱对称频谱**。

<div align="center">
  <img src="docs/images/music-panel.png" width="45%" alt="Apple Music 风格音乐与歌词面板"/>
  &nbsp;&nbsp;
  <img src="docs/images/control-center.png" width="45%" alt="Apple Bento 控制中心"/>
</div>

### 6. Apple Bento 控制中心、硬件微提醒 & 双视觉引擎
- **零轮询硬件轻弹**：插拔电源/充电状态（含电量百分比）、`Caps Lock` 大小写锁定切换、蓝牙耳机/音频输出设备连接时，自动轻弹 `268×46` 纯黑微胶囊 2 秒后收起。
- **精简单行导航 + Bento 卡片**：集成 2×2 Apple 控制中心、快捷搜索、剪贴板翻译、专注番茄钟、7 日彩色温差天气卡片、多显示器 Per-Monitor DPI 切换与位置微调。
- **双视觉主题**：默认 **iPhone 原生纯黑灵动岛（`#000000`）**，并可在设置中切换为 **GPU 液态玻璃（Liquid Glass）**（`D3DCompiler_47` 编译 HLSL `ps_2_0` 位移折射着色器，模糊 `σ ≈ 6.53`、位移强度 `43`）。

<div align="center">
  <img src="docs/images/weather-panel.png" width="45%" alt="7日天气渐变温度条面板"/>
  &nbsp;&nbsp;
  <img src="docs/images/settings-dark.png" width="45%" alt="iOS 风格设置面板"/>
</div>

---

## 流畅度与低占用架构

- **可打断物理阻尼弹簧（`IslandSpringEngine`）**：基于 `CompositionTarget.Rendering` 子步积分，快速划入/划出无缝继承动量，静止后自动解绑渲染循环，待机 `0%` 动画开销。
- **零重排裁剪渲染**：采用固定宽度内容层 + GPU 几何裁剪（`_contentClip`）与无 `DropShadowEffect` 多层矢量柔边阴影，展开/收起期间内部面板控件**零 `Measure / Arrange` 布局抖动**。
- **后台异步解耦**：网速采样、全屏检测、WMI 亮度调节、应用图标提取全部在后台线程异步执行并做有界缓存。

---

## 快速开始

### 直接下载体验（推荐）
前往右侧 **[Releases](https://github.com/shutterfree/Windows-Island/releases)** 下载最新版 `Windows-Island-v3.5-win-x64.zip`，解压后双击 `Island.exe` 即可运行（需安装 [.NET 8.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)）。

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
> - **召唤灵动岛**：默认开启自动隐藏，鼠标移至屏幕顶部正中停顿片刻，或按 `Alt + Space` 即可弹出；按 `Esc` 收起。
> - **微信发件人识别**：即使不改设置也能通过闪烁/托盘感知提醒；若希望稳定显示具体发件人名字，建议在微信「设置 → 通知」与 Windows 系统通知中允许微信通知。

---

## 项目结构

```text
Windows-Island/
├── App.xaml / App.xaml.cs               # 单实例互斥锁、全局异常日志与共享 HttpClient
├── MainWindow.xaml                      # 4 层视觉树、Apple 风格开关/滑块/输入框模板
├── MainWindow.xaml.cs                   # 弹簧状态机、自动隐藏、Alt+Space 热键与全局文件拖拽感应
├── MainWindow.Panels.cs                 # 8 大 Apple Bento 面板与 256 点 FFT 频谱可视化
├── Rendering/
│   ├── LiquidGlassShader.cs             # 运行时 D3DCompile 编译 HLSL ps_2_0 折射着色器
│   ├── DisplacementMapGenerator.cs      # 胶囊态 / 面板态圆角 SDF 透镜位移贴图生成
│   ├── BackdropCaptureService.cs        # 零闪烁桌面切片采样与采集排他控制
│   └── SpringAnimator.cs                # 可打断二阶阻尼弹簧物理引擎
└── Services/
    ├── AiAssistantService.cs            # OpenAI 兼容 SSE 流式对话与多模态识图服务
    ├── ScreenVisionHelper.cs            # 截全屏 / 自由框选区域截图（仅内存、发完即清）
    ├── MessageIslandService.cs          # 微信 4.0 / QQ / 系统通知三通道无侵入监听
    ├── MediaCoordinator.cs              # SMTC + 网易云 elog + QQ 音乐双引擎媒体总控
    ├── LyricsService.cs                 # 双源歌词调度、封面拉取与 LRC 解析
    ├── QQMusicLyrics.cs / Playback.cs   # QQ 音乐歌词接口与播控兜底
    ├── NetEaseLyrics.cs / LogReader.cs  # 网易云音乐歌词接口与原生日志进度解析
    ├── FileShelfService.cs              # 文件拖拽暂存架管理
    ├── HardwareAlertService.cs          # 电源、Caps Lock 与蓝牙音频微提醒服务
    ├── SystemMonitorService.cs          # 多屏/全屏检测、音量通知与后台网速采样
    ├── IconCacheService.cs              # Win32 异步图标提取与有界缓存
    └── ConfigService.cs                 # JSON 配置原子持久化
```

---

## 致谢与开源协议

- **灵感与基础架构来源**：本项目基于并受启发于 [yyyy-c77/Windows-Island](https://github.com/yyyy-c77/Windows-Island) 进行深度重构、界面美化与功能扩展，特此致谢原作者！
- 网易云本地日志字节解码思路参考自 [Coooookies/netease-cloudmusic-detector](https://github.com/Coooookies/netease-cloudmusic-detector)（MIT License，完整声明保留于 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)）。
- 本项目基于 **MIT License** 开源，欢迎提 Issue、PR 或点亮一颗 **Star** 支持！
