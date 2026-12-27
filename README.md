<div align="center">

# Windows Island · 灵动岛

**轻量原生的 Windows 10/11 灵动岛 — AI 对话 · Computer Use 桌面操控 · 验证码 · 音乐歌词 · 文件暂存**

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0078D6?style=flat-square&logo=windows)](https://www.microsoft.com/windows)
[![Release](https://img.shields.io/badge/Release-v5.0.0-success?style=flat-square)](https://github.com/shutterfree/Windows-Island/releases)
[![License](https://img.shields.io/badge/License-MIT-green?style=flat-square)](LICENSE)

<br/>

<img src="docs/images/hero-morph.gif" width="720" alt="Windows Island 灵动岛动效展示"/>
<br/>
<img src="docs/images/tri-state.gif" width="720" alt="L1 胶囊 / L2 快捷栏 / L3 展开面板三态切换"/>

</div>

---

## 核心特性

- **AI 对话 & Computer Use 桌面操控**
  - 独立「对话 / 操控电脑」分段模式，右下角快捷切换模型与 4 档思考强度（低 / 中 / 高 / 极高）。
  - 原生内置 OpenSky 视觉桌面代理（无固定步数上限、内置长任务专用提示词、蓝光虚拟指针与顶部实时状态播报，随时按 `Esc` 或点「停止」中断）。
  - 支持本机反重力（`agy`）、ChatGPT（Codex）、Claude CLI / API、Gemini、DeepSeek、本地 Ollama 及任意 OpenAI 兼容接口；支持全屏 / 框选截图提问与 `whisper.cpp` 本地离线语音。
- **双向 MCP 与岛内权限审批**
  - 内置本机 Streamable HTTP MCP Server（默认关闭、支持 256-bit Bearer Token 鉴权），外部 AI 可直接推送通知与高危命令弹窗审批；同时可作为 MCP Client 挂载外部工具（示例见 [examples/antigravity-hooks/](examples/antigravity-hooks/)）。
- **验证码提取与微信 / QQ 隐私提醒**
  - 原生 IMAP 实时邮箱（QQ / Gmail / 163 / 阿里等）+ Windows 系统通知双通道识别验证码，授权码经 DPAPI 本地加密。
  - 微信 4.0 / QQ 仅显示发件人与条数不露正文，点击安全唤醒主窗，前台聊天自动静默。
- **音乐歌词、文件暂存与控制中心**
  - 网易云 / QQ 音乐逐句歌词与动态波形；顶部拖拽文件暂存架（拖窗 / 选字零误触）；智能剪贴板（AI 诊断报错 / 翻译 / 色值 / 离线二维码）。
  - 极简 Bento 控制中心（Wi-Fi / 蓝牙、音量 / 亮度、电池、番茄钟、快捷网页搜索）与 7 天多色矢量天气；纯黑 / Win11 毛玻璃双原生材质。
- **内置更新与无缝升级**
  - 「设置 → 通知与通用 → 关于与更新」支持检查 GitHub Releases、一键下载校验并自动替换重启；新版启动自动接管旧版运行实例并同步开机自启动路径。

---

## 下载与使用

前往 **[Releases](https://github.com/shutterfree/Windows-Island/releases)** 下载 **v5.0.0** 单文件版，双击即可运行：

| 版本 | 体积 | 说明 |
| :--- | :---: | :--- |
| **`Island.exe`（独立版，推荐）** | ~71 MB | 内置 .NET 8 运行时，开箱即用 |
| **`Island-slim.exe`（轻量版）** | ~29 MB | 需本机已安装 .NET 8 Desktop Runtime |

> 详细更新记录请查阅 **[CHANGELOG.md](CHANGELOG.md)**。

### 常用快捷键与交互

| 操作 | 功能 |
| :--- | :--- |
| `Alt + Space` | 随时唤出灵动岛 / 快捷输入 |
| `Alt + Shift + Space` | 开始 / 停止本地语音输入 |
| `Ctrl + ,` | 直达设置面板 |
| `Esc` | 收起面板或立即停止正在运行的 Computer Use |
| 右键顶部胶囊 | 单次隐藏（听歌防打扰） |
| 拖动胶囊空白处 | 左右微调顶部水平位置（居中自动磁吸） |

---

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows 10/11 x64）：

```powershell
git clone https://github.com/shutterfree/Windows-Island.git
cd Windows-Island

# 编译并运行自动化测试（30 项）
dotnet build Island.csproj -c Release
dotnet run --project Tests/Island.Tests/Island.Tests.csproj -c Release

# 发布独立单文件版（免装运行时）
dotnet publish Island.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish-v5.0

# 发布轻量单文件版（依赖本机 .NET 8 Runtime）
dotnet publish Island.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish-v5.0-slim
```

---

## 致谢与开源协议

- 灵感与基础架构源自 [yyyy-c77/Windows-Island](https://github.com/yyyy-c77/Windows-Island)，Computer Use 设计受启发于 [saadkamal/opensky](https://github.com/saadkamal/opensky)（MIT），部分微交互参考自 [csuyincs-creator/dawnui](https://github.com/csuyincs-creator/dawnui)，网易云日志解析思路参考自 [Coooookies/netease-cloudmusic-detector](https://github.com/Coooookies/netease-cloudmusic-detector)。
- 使用的第三方组件（`MailKit`、`NAudio` 等）完整声明见 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。
- 本项目基于 **[MIT License](LICENSE)** 开源。
