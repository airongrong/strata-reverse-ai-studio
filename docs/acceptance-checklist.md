# 全部 34 个模块验收清单

状态说明：**已通过（离线/模拟）** = 已在 Linux 环境通过真实编译与 xUnit 自动化测试；**已编译（需 Windows 真机验证）** = 已在 Linux 通过 `EnableWindowsTargeting=true` 编译但需在 Windows 真机验证运行期行为。

| 编号 | 模块文件 | 核心方法 | 当前状态 | 验证说明 |
| --- | --- | --- | --- | --- |
| 01 | `src/StrataWorkbench.Core/Host/EnvironmentCheck.cs` | `InspectAsync` | 已通过（离线/模拟） | xUnit + CLI `self-check` 实测通过 |
| 02 | `src/StrataWorkbench.Core/Host/SecretStore.cs` | `Read`, `Write` | 已通过（离线/模拟） | 地址隔离与日志脱敏通过；Windows Credential Manager P/Invoke 需真机复核 |
| 03 | `src/StrataWorkbench.Strata/Strata/Client.cs` | `ListModelsAsync`, `ChatAsync` | 已通过（离线/模拟） | 401/403/404/429/302/外部域名拒绝全部通过；真实 Strata 端口需真机复核 |
| 04 | `src/StrataWorkbench.Strata/Strata/SseReader.cs` | `ReadAsync` | 已通过（离线/模拟） | 2 字节拆包中文 UTF-8 与断流标记不完整测试通过 |
| 05 | `src/StrataWorkbench.Strata/Strata/Capabilities.cs` | `ProbeAsync` | 已通过（离线/模拟） | 未知能力保持禁用测试通过 |
| 06 | `src/StrataWorkbench.Core/Core/ProjectStore.cs` | `Open`, `Migrate`, `Snapshot` | 已通过（离线/模拟） | SQLite WAL、外键、快照备份、重启恢复通过 |
| 07 | `src/StrataWorkbench.Core/Core/JobQueue.cs` | `Enqueue`, `Resume`, `Cancel` | 已通过（离线/模拟） | 幂等入队、检查点持久化、取消测试通过 |
| 08 | `src/StrataWorkbench.Analyzers/Import/Classifier.cs` | `IdentifyAsync` | 已通过（离线/模拟） | 伪扩展名 PE 与截断 DEX 识别、原件 SHA-256 不变通过 |
| 09 | `src/StrataWorkbench.Analyzers/Import/ToolRunner.cs` | `RunAsync` | 已通过（离线/模拟） | 固定路径 + ArgumentList 无 shell、限时限量与进程树清理实现 |
| 10 | `src/StrataWorkbench.Analyzers/Import/NativeReader.cs` | `ReadPe`, `ReadElf` | 已通过（离线/模拟） | 合成 x64 PE 与 ARM64 ELF（含 JNI 导出）实测解析通过 |
| 11 | `src/StrataWorkbench.Analyzers/Tools/ExportFunctions.java` | `run` | 需 Windows 真机配置 Ghidra 验证 | 已按 contracts.md schema=1 JSONL 格式完整实现 |
| 12 | `src/StrataWorkbench.Analyzers/Import/ExportReader.cs` | `ReadJsonl`, `ReadText` | 已通过（离线/模拟） | Ghidra JSONL 与文本报告导入测试通过 |
| 13 | `src/StrataWorkbench.Analyzers/Import/ClrReader.cs` | `ReadMetadata`, `ExportSource` | 已通过（离线/模拟） | 真实 .NET 程序集重载/泛型/异步状态机元数据解析通过；`ilspycmd` 需真机复核 |
| 14 | `src/StrataWorkbench.Analyzers/Import/AndroidReader.cs` | `ListArchive`, `ReadDex`, `ExportResources` | 已通过（离线/模拟） | 多 DEX、JNI 关联、路径穿越拦截、超限条目拦截全部通过 |
| 15 | `src/StrataWorkbench.Core/Core/CallGraph.cs` | `GetNeighbors`, `ResolveReference` | 已通过（离线/模拟） | 循环调用去重、未知间接目标保留、100 节点首屏上限通过 |
| 16 | `src/StrataWorkbench.Core/Search/Index.cs` | `Upsert`, `Search` | 已通过（离线/模拟） | 驼峰/下划线拆分 + 中文分词 + 版本隔离测试通过 |
| 17 | `src/StrataWorkbench.Core/Search/Embedding.cs` | `EmbedAsync`, `Fuse` | 已通过（离线/模拟） | RRF 融合与无嵌入自动回退全文检索测试通过 |
| 18 | `src/StrataWorkbench.Strata/AI/ContextBuilder.cs` | `Build`, `Trim` | 已通过（离线/模拟） | 预算分配、估算标注、文档提示注入数据化防御测试通过 |
| 19 | `src/StrataWorkbench.Strata/AI/Analysis.cs` | `Explain`, `Rename`, `Infer`, `Annotate`, `Reconstruct` | 已通过（离线/模拟） | 结构化 JSON 解析、无效证据引用标红、缓存命中测试通过 |
| 20 | `src/StrataWorkbench.Strata/AI/Review.cs` | `CompareAsync` | 已通过（离线/模拟） | 未验证自动切换阻断 + 双模型独立复核分歧检出通过 |
| 21 | `src/StrataWorkbench.Strata/AI/Router.cs` | `Select`, `Verify` | 已通过（离线/模拟） | 手动指定与未核实模型保护测试通过 |
| 22 | `src/StrataWorkbench.Strata/AI/Vision.cs` | `DescribeAsync` | 已通过（离线/模拟） | 视觉能力未验证时门控禁用测试通过 |
| 23 | `src/StrataWorkbench.Analyzers/Tools/ReadOnlyMcp.cs` | `ServeStdio` | 已通过（离线/模拟） | 6 个只读工具、拒绝跨项目、拒绝未授权工具与 SQL 参数全部通过 |
| 24 | `src/StrataWorkbench.App/UI/MainWindow.xaml` | `OpenProject` | 已编译（需 Windows 真机验证） | 中文三栏、拖放、主题、2 秒监控已编译通过 |
| 25 | `src/StrataWorkbench.App/UI/CodeView.xaml` | `Jump`, `Compare` | 已编译（需 Windows 真机验证） | 虚拟列表、双栏对照、证据跳转标红已编译通过 |
| 26 | `src/StrataWorkbench.App/UI/GraphView.xaml` | `Expand`, `Collapse` | 已编译（需 Windows 真机验证） | 可缩放画布与按需展开已编译通过 |
| 27 | `src/StrataWorkbench.App/UI/ReviewView.xaml` | `Confirm`, `Reject` | 已编译（需 Windows 真机验证） | 确认/驳回/撤回可追溯写入 notes 已编译通过 |
| 28 | `src/StrataWorkbench.App/UI/Settings.xaml` | `Test`, `Save` | 已编译（需 Windows 真机验证） | 分模型配置、凭据隔离保存、探测与恢复默认已编译通过 |
| 29 | `src/StrataWorkbench.Core/Runtime/Metrics.cs` | `SampleAsync` | 已通过（离线/模拟） | 滞回显存/内存守卫与缺失显示“未知”测试通过；`nvidia-smi` 需 4080 真机复核 |
| 30 | `src/StrataWorkbench.Strata/Runtime/Bench.cs` | `RunMatrixAsync` | 已通过（离线/模拟） | 100 分权重、中位数、CSV/Markdown 汇总测试通过；3 模型真机跑分待测 |
| 31 | `src/StrataWorkbench.Core/Export/Reporter.cs` | `Preview`, `Export` | 已通过（离线/模拟） | MD/HTML/JSON/PDF 四种格式、HTML 转义、去绝对路径与密钥脱敏通过 |
| 32 | `tests/StrataWorkbench.Tests/Fixtures/SampleFixtureBuilder.cs` | `BuildOwnedSamples` | 已通过（离线/模拟） | 三平台自编样例自动生成并通过解析 |
| 33 | `tests/StrataWorkbench.Tests/Integration/IntegrationSuiteTests.cs` | `RunOffline` | 已通过（离线/模拟） | 16/16 离线与本地 HTTP 模拟测试通过 |
| 34 | `Packaging/Publish.ps1` | `Publish` | 需 Windows 真机验证 | win-x64 自包含打包与干净环境离线自检脚本已就绪 |