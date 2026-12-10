<div align="center">

# Windows Island · 灵动岛

**专为中文桌面生态深度打磨的 Windows 原生灵动岛组件**  
*A native, ultra-lightweight Dynamic Island for Windows 10/11 — built with .NET 8, WPF & HLSL GPU Shaders.*

[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)
[![Architecture](https://img.shields.io/badge/Arch-x64-success?style=flat-square)]()
[![License](https://img.shields.io/badge/License-MIT-green?style=flat-square)](LICENSE)

<br/>

<img src="docs/images/wechat-capsule.png" width="520" alt="微信轻打开专属胶囊"/>
<br/>
<img src="docs/images/music-wave.png" width="520" alt="60fps 音乐歌词与对称波形"/>

</div>

---

## 项目简介

市面上大多数开源 Windows 灵动岛只适配了 Spotify 与标准 UWP 通知，在国内日常桌面环境下经常遇到**网易云没歌词进度、QQ 音乐不识别、微信 4.0 最小化到托盘后毫无反应、动画掉帧占资源**等痛点。

**Windows Island** 基于 **.NET 8 + WPF + Win32 / HLSL 着色器** 原生构建（无 WebView2 / Electron 套壳），在保持极低待机占用（纯黑待机接近 `0%` CPU）的同时，完整打通了**微信 4.0 / QQ 隐私轻弹通知、网易云音乐 + QQ 音乐双引擎逐句歌词、文件拖拽暂存架（Drop Shelf）、硬件状态微提醒**以及**可选 GPU 液态玻璃折射主题**。

---

## 核心特性

### 1. 微信 4.0 / QQ 专属「轻打开」隐私胶囊
- **轻量直弹，不乱撑状态栏**：收到新消息时，顶部纯黑胶囊轻盈舒展为 `332×54` 专属通知条，安静停留 4 秒后丝滑收起（鼠标悬停自动暂停收起，左键直达聊天窗口，右键即刻忽略）。
- **严格隐私保护**：内置高清矢量微信图标，仅展示**「谁发来新消息」**（同一联系人连发自动合并为 `发来 N 条微信消息`），不在屏幕顶部暴露具体聊天正文。
- **无侵入三通道引擎（安全不封号）**：不注入 DLL、不读内存——融合 `Windows 系统通知增量监听` + `任务栏闪烁 (HSHELL_FLASH) / WinEventHook` + `官方 UI Automation 辅助读取 & 托盘提示音感知`，完美兼容 **微信 4.0 (`Weixin.exe`)** 托盘后台唤醒。

### 2. 网易云音乐 + QQ 音乐双引擎上岛
- **多源无缝接管**：优先对接 Windows 系统媒体控制（SMTC），同时内置**网易云 `cloudmusic.elog` 原生精准进度解析**与 **QQ 音乐窗口 + WASAPI 音频峰值识别**，不开系统媒体控件也能稳定上岛。
- **双源歌词与 0ms 播控**：支持网易云 / QQ 音乐双歌词源交叉兜底与专辑封面提取；播控按钮采用 **0ms 乐观状态响应 + 全局媒体键兜底**，点击暂停/切歌零延迟。
- **iPhone 原生级波形**：胶囊态配备 **60fps 专辑主色调自适应 5 柱对称波形**（GPU `ScaleTransform` 驱动）；展开面板内置 **256 点 Hann 窗真 FFT 28 柱对称频谱**。

### 3. 文件拖拽暂存架（Drop Shelf）
- 灵感源自 macOS *BoringNotch*：将任意文件或文件夹拖到顶部黑胶囊，自动弹开虚线暂存区接住。
- 切换窗口后，在「暂存」面板按住单个文件或点击 **「拖出全部」**，即可直接拖进微信、QQ、浏览器上传框或任意文件夹。

<div align="center">
  <img src="docs/images/drop-zone.png" width="480" alt="文件拖拽自动弹开区"/>
  <br/>
  <img src="docs/images/drop-shelf.png" width="480" alt="文件暂存架面板"/>
</div>

### 4. 硬件状态微提醒 & 桌面效率工具箱
- **零轮询硬件轻弹**：插拔电源/充电状态（含电量百分比）、`Caps Lock` 大小写锁定切换、蓝牙耳机/音频输出设备连接时，自动轻弹 `268×46` 纯黑微胶囊 2 秒后收起。
- **一站式效率面板**：快捷 Bing 搜索、剪贴板一键翻译、专注番茄钟、快捷截图、应用快速检索启动、7 日天气预报、Wi-Fi / 蓝牙开关、音量与防抖屏幕亮度滑块。
- **多显示器与位置微调**：原生支持跨屏幕不同缩放比例（Per-Monitor DPI v2），可在设置中一键切换主/副屏并实时微调顶部距离与水平偏移；全屏游戏/观影时自动隐身。

<div align="center">
  <img src="docs/images/hardware-alert.png" width="480" alt="硬件状态轻弹胶囊"/>
</div>

### 5. 双视觉引擎：iPhone 纯黑灵动岛 & GPU 液态玻璃
- **纯黑灵动岛（默认）**：`#000000` 纯黑胶囊 + 极细暗色镜面边缘微光 + Apple Dark Mode 分组卡片，零桌面截屏开销。
- **液态玻璃（Liquid Glass 可选主题）**：通过 `WDA_EXCLUDEFROMCAPTURE` 零闪烁采集背后桌面，经高斯模糊（`σ ≈ 6.53`）与 `D3DCompiler_47` 动态编译的 **HLSL `ps_2_0` 位移贴图折射着色器**（位移强度 `43`）实时渲染边缘透镜弯曲与微色散，展开菜单时自动切换对应折射滤镜层。

<div align="center">
  <img src="docs/images/settings-dark.png" width="45%" alt="纯黑灵动岛设置面板"/>
  &nbsp;&nbsp;
  <img src="docs/images/liquid-glass.png" width="45%" alt="GPU 液态玻璃折射主题"/>
</div>

---

## 流畅度与低占用架构

- **可打断物理阻尼弹簧（`IslandSpringEngine`）**：基于 `CompositionTarget.Rendering` 子步积分，快速划入/划出无缝继承动量，静止后自动解绑渲染循环，待机 `0%` 动画开销。
- **零重排裁剪渲染**：采用固定宽度内容层 + GPU 几何裁剪（`_contentClip`）与无 `DropShadowEffect` 多层矢量柔边阴影，展开/收起期间内部面板控件**零 `Measure / Arrange` 布局抖动**。
- **后台异步解耦**：网速采样、全屏检测、WMI 亮度调节、应用图标提取全部在后台线程异步执行并做有界缓存。

---

## 快速开始

### 环境要求
- Windows 10 (2004 / 19041+) 或 Windows 11 (x64)
- [.NET 8.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（自行编译需安装 `.NET 8.0 SDK`）

### 编译与运行

```powershell
git clone https://github.com/shutterfree/Windows-Island.git
cd Windows-Island

# 开发运行
dotnet run -c Release

# 发布独立单目录版本
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

> **微信发件人识别小贴士**：  
> 即使不改任何微信设置，后台收到消息时灵动岛也能通过闪烁/托盘感知弹出微信提醒；若希望稳定显示**具体发件人名字**，建议在 **微信「设置 → 通知」** 中开启系统消息通知，并在 Windows「设置 → 系统 → 通知」中允许微信通知。

---

## 项目结构

```text
Windows-Island/
├── App.xaml / App.xaml.cs               # 单实例互斥锁、全局异常日志与共享 HttpClient
├── MainWindow.xaml                      # 4 层视觉树、Apple 风格开关/滑块模板与矢量图标
├── MainWindow.xaml.cs                   # 弹簧状态机、轻打开通知胶囊与拖拽交互
├── MainWindow.Panels.cs                 # 8 大功能面板与 256 点 FFT 频谱可视化
├── Rendering/
│   ├── LiquidGlassShader.cs             # 运行时 D3DCompile 编译 HLSL ps_2_0 折射着色器
│   ├── DisplacementMapGenerator.cs      # 胶囊态 / 面板态圆角 SDF 透镜位移贴图生成
│   ├── BackdropCaptureService.cs        # WDA_EXCLUDEFROMCAPTURE 零闪烁桌面切片采样
│   └── SpringAnimator.cs                # 可打断二阶阻尼弹簧物理引擎
└── Services/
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

- 网易云本地日志字节解码思路参考自 [Coooookies/netease-cloudmusic-detector](https://github.com/Coooookies/netease-cloudmusic-detector)（MIT License，完整声明保留于 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)）。
- 本项目基于 **MIT License** 开源，欢迎提 Issue、PR 或点亮一颗 **Star** 支持！
