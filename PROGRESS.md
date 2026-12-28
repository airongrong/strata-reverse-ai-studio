# 开发进度与验证记录 (PROGRESS.md)

- **更新日期**：2026-12-29
- **构建环境（当前盒内 Linux）**：Debian GNU/Linux 13 (trixie) x64，.NET SDK 8.0.428
- **目标实机环境（用户 Windows PC）**：AMD Ryzen 9 7900X3D + NVIDIA RTX 4080 16GB + 48GB RAM，.NET SDK 11.0.101，ilspycmd 10.0.1.8346，Strata 0.2.44

## 已完成模块（01–34 全部源码实现）
- 核心与存储层：01, 02, 06, 07, 15, 16, 17, 29, 31（`StrataWorkbench.Core`）
- Strata 与 AI 分析层：03, 04, 05, 18, 19, 20, 21, 22, 30（`StrataWorkbench.Strata`）
- 静态分析与只读 MCP：08, 09, 10, 11, 12, 13, 14, 23（`StrataWorkbench.Analyzers`）
- 简体中文 WPF MVVM 桌面端：24, 25, 26, 27, 28（`StrataWorkbench.App`）
- 测试样例、集成套件与打包脚本：32, 33, 34（`StrataWorkbench.Tests` + `Packaging/Publish.ps1`）

## Linux 实测编译与测试证据
- `dotnet build StrataWorkbench.sln -c Release -p:EnableWindowsTargeting=true`：**通过（6/6 工程含 WPF，0 Warning, 0 Error）**
- `dotnet test tests/StrataWorkbench.Tests/StrataWorkbench.Tests.csproj -c Release --no-build`：**通过（16/16 离线/模拟测试全部通过）**
- `dotnet run --project src/StrataWorkbench.Cli -- self-check`：**通过（真实输出 Linux 内存、CPU 与工具缺失检测）**

## 未实测 / 需在 Windows 真机验证项
1. Windows 真机运行 `StrataReverseAIStudio.exe` WPF 桌面端（三栏交互、拖放导入、深浅主题切换、Windows Credential Manager 读写）。
2. 运行 `Packaging/Publish.ps1` 生成 `win-x64` 自包含发布包并在干净目录执行离线自检。
3. 对接本机 Strata 0.2.44（127.0.0.1:13196 或设置中确认的实际端口），解决 HTTP 401 认证并探测真实能力表。
4. 在 RTX 4080 16GB 上对 Qwen4 / NemoChonk-95B / Muse-Glimmer 运行 `scripts/run-benchmarks.ps1` 产出真实 3 模型跑分与 8K/16K/32K 优化前后对比数据。
5. Windows 本地配置 `ilspycmd`、JDK/JADX/Apktool、Ghidra `analyzeHeadless` 后的外部只读工具实测。