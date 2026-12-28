# Strata Reverse AI Studio

基于 **C# / WPF / MVVM / SQLite FTS5** 的本地大模型只读软件静态分析与代码理解工作台，直接对接本地 Strata 模型平台，无需重搭推理环境、运行期无需联网。

> **使用范围声明**：本项目严格限定用于自有软件或已获合法授权软件的只读静态分析、源码维护、代码理解与兼容性研究。禁止执行目标程序、调试附加、修改二进制、绕过保护、漏洞挖掘或自动利用。

## 授权许可 (License)

**个人和机构非商业使用免费，商业用途须事先取得作者的书面授权。**

详见仓库根目录 [`LICENSE`](./LICENSE) 文件（中文条款为准，附英文摘要）。

## 核心特性（全 34 模块实现）

- **本地 Strata 接口安全对接**：严格仅允许 `127.0.0.1` 或 `[::1]`，禁用代理与自动重定向；凭据按地址隔离保存（Windows 使用 Windows Credential Manager），日志与导出绝不输出密钥。
- **能力矩阵实测门控**：逐项探测 `models / chat / stream / usage / vision / embeddings / modelSwitch / unload / context / draft`，未知能力保持禁用，绝不伪造卸载、显存控制或 DFlash 支持。
- **三平台只读静态分析**：
  - **Windows PE / EXE / DLL / C++**：`PEReader` 边界检查解析（禁 `LoadLibrary`）、Ghidra Headless 固定导出脚本 `ExportFunctions.java`、IDA/DIE/Dependencies/ImHex 外部文本报告导入。
  - **.NET / C# / IL**：`System.Reflection.Metadata` 只读元数据与 IL 反汇编（禁 `Assembly.Load`），`ilspycmd` 源码导出并以 `MVID + metadata token` 关联重载、泛型与异步状态机。
  - **Android APK / DEX / ARM64 SO / JNI**：归档路径穿越/符号链接/重名/5 万条目/2 GiB 解压总量安全门禁、多 DEX 完整方法描述符解析、ELF ARM64 `Java_*` JNI 静态关联与置信度标注、可选 JADX/Apktool 集成。
- **多模型调度与独立复核**：默认单模型推理并发，支持 Qwen4 主力初析、NemoChonk-95B 独立复核（不展示初析结论，仅提供相同证据）、Muse-Glimmer 短任务辅助，全部可手动指定；严禁自动将模型意见写为已确认事实。
- **硬件资源保护（针对 7900X3D + RTX 4080 16GB + 48GB RAM）**：每 2 秒真实采样整卡显存（`nvidia-smi`）与系统内存；剩余显存 `< 1.5 GiB` 或可用内存 `< 5 GiB` 持续 10 秒自动暂停新后台任务，恢复到 `2.5 GiB / 7 GiB` 持续 15 秒后继续；支持 8K / 16K / 32K 上下文档位与 SQLite 推理缓存。
- **本地知识库、调用图与只读 MCP**：SQLite WAL 项目隔离、FTS5 中英混合分词 + 可选本地向量 RRF 融合（无嵌入自动回退全文检索）、100 节点首屏可缩放调用图（循环去重 + 未知间接目标保留）、可选本地只读 MCP stdio 服务（仅开放 6 个项目内查询工具）。
- **四种离线报告导出**：UTF-8 Markdown、无脚本离线 HTML（严格转义 + CSP）、JSON、可打印 PDF 1.4；默认隐藏绝对路径、脱敏密钥、禁止覆盖原件。

## 仓库目录结构

```text
StrataWorkbench.sln
├── src/
│   ├── StrataWorkbench.Core/       # 01,02,06,07,15,16,17,29,31 (环境自检/凭据/SQLite/队列/调用图/FTS5/RAG/资源监控/报告导出)
│   ├── StrataWorkbench.Strata/     # 03,04,05,18,19,20,21,22,30 (Strata客户端/SSE/能力探测/上下文/分析/复核/路由/视觉/跑分)
│   ├── StrataWorkbench.Analyzers/  # 08,09,10,11,12,13,14,23 (分类器/外部工具隔离/PE&ELF/Ghidra/导入/CLR/APK&DEX/只读MCP)
│   ├── StrataWorkbench.App/        # 24,25,26,27,28 (简体中文 WPF MVVM 三栏界面 + 深浅主题)
│   └── StrataWorkbench.Cli/        # 跨平台 CLI（自检/探测/导入/MCP/跑分/导出）
├── tests/StrataWorkbench.Tests/    # 32,33 (三平台自编样例 + 离线/模拟集成测试)
├── Packaging/Publish.ps1           # 34 (Windows x64 自包含打包发布与离线自检)
├── scripts/                        # probe.ps1 / build-windows.ps1 / run-benchmarks.ps1
└── docs/                           # 34模块验收清单 / Strata对接指南 / 依赖清单 / 跑分与优化对比模板
```

## Windows 快速开始（PowerShell）

```powershell
# 1. 克隆仓库
git clone https://github.com/airongrong/strata-reverse-ai-studio.git
cd strata-reverse-ai-studio

# 2. 匿名只读检测本机 Strata 端口（按实际端口替换 13196）
.\scripts\probe.ps1 -Port 13196

# 3. 编译并运行离线测试 + 生成 Windows x64 自包含发布包（含桌面 EXE 与 CLI）
.\scripts\build-windows.ps1 -Configuration Release

# 4. 启动桌面工作台
.\publish\win-x64\app\StrataReverseAIStudio.exe

# 5. 运行三模型专项能力与性能跑分（需先确认 Strata 本地 API 与凭据）
.\scripts\run-benchmarks.ps1 -BaseUrl "http://127.0.0.1:13196/v1/"
```

## 文档索引

- [`PROGRESS.md`](./PROGRESS.md) — 跨会话开发进度、已验证测试证据与 Windows 真机待验证项
- [`docs/acceptance-checklist.md`](./docs/acceptance-checklist.md) — 全部 34 个模块逐项验收清单
- [`docs/strata-setup.md`](./docs/strata-setup.md) — Strata 0.2.44 对接与 HTTP 401 认证配置说明
- [`docs/dependencies.md`](./docs/dependencies.md) — NuGet 与可选第三方只读工具依赖版本表
- [`docs/benchmark-template.md`](./docs/benchmark-template.md) — 三模型 100 分权重跑分与优化前后对比报告模板