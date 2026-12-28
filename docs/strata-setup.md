# Strata 本地模型平台对接配置说明

## 1. 现场已知信息与安全边界
- Strata 版本：`0.2.44`（安装目录 `D:\Strata`，数据目录 `G:\Documents\Strata`）。
- 本工作台**只调用 Strata 公开支持的本机 HTTP API**，绝不修改 Strata 内部文件、不复制或删除模型、不从私有配置或日志中提取密钥。
- 安全策略仅允许 `127.0.0.1` 或 `[::1]`，强制关闭系统代理与自动重定向。

## 2. 连接排查顺序（针对 127.0.0.1:13196 返回 HTTP 401）
1. 打开 Strata 桌面端设置，确认「本地 API 服务」已开启，核对实际监听端口与是否需要 Bearer Token 认证。
2. 在 PowerShell 运行匿名只读探测脚本（将端口替换为实际端口）：
   ```powershell
   .\scripts\probe.ps1 -Port 13196
   ```
   - `HTTP 401`：需要认证凭据（请到工作台「设置与探测」填入本地 API Key，自动存入 Windows Credential Manager）。
   - `HTTP 403`：权限不足，核对 Strata API 权限配置。
   - `HTTP 404`：核对 baseUrl 是否包含 `/v1/`。
   - `HTTP 200`：检查返回的 `Model IDs found` 数量；若为 0，可手动填写模型 ID（目录名不可直接当模型 ID）。
3. 在工作台点击「测试连接并探测能力表」，通过一次最小问答（`只回复 OK`）后才点亮「推理可用」。

## 3. 推荐三模型分工
- **主力初析**：`Qwen4-35B-A3B GSQ-RCO-Q4_K_S-ABLITERATED`
- **独立复核**：`NemoChonk-Nano-95B-A7B GSQ-RCO-IQ3_S`
- **短任务辅助**：`Muse-Glimmer-1.5-30B GSQ-RCO-IQ3_XXS`

> 若 Strata 当前未核实支持通过 `model` 参数自动切换模型，工作台会显示“未核实”、暂停自动复核并提示在 Strata 中手动切换。