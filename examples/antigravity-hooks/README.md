# Antigravity / AI Hook 联动示例（可选）

本目录提供与 **Windows Island v4.4** 配套的本地 Hook 示例脚本，启用后可获得两项原生体验：
1. **岛内交互式权限审批**：AI 执行高危命令时直接在灵动岛弹出 **「允许 / 拒绝」** 胶囊（支持并发审批排队），无需切回 IDE 窗口；若灵动岛未启动，自动安全降级回宿主原弹窗。
2. **任务完成播报 + 前台静默**：AI 完成一轮编码或等待提问时自动轻弹胶囊提醒；若当前你正在盯着 Antigravity 窗口，则自动静默不打扰。

## 快速配置（3 步）

1. 确保 Windows Island 已运行且在 **设置 → AI · MCP** 中开启本机 MCP 服务（默认 `http://127.0.0.1:47825`）。
   - v4.4 启用 **Bearer Token 鉴权** 时，脚本会自动读取 `%APPDATA%\IslandWidget\mcp_token`（仅当前用户可读）并附带 `Authorization: Bearer <token>` 请求头，无需手动填写密钥。
2. 将本目录下的 `auto_guard_hook.js` 与 `island_bridge_hook.js` 复制到你的 Hook 目录（例如 `~/.gemini/config/hooks/`）。
3. 参考 `hooks.example.json`，把其中的 `<YOUR_HOOKS_DIR>` 替换为你的实际路径后合并到 `~/.gemini/config/hooks.json` 即可生效（需本机已安装 Node.js）。
