# 第三方依赖及版本清单

## 1. NuGet 锁定依赖（运行期离线）
| 包名 | 版本 | 用途 | 许可证 |
| --- | --- | --- | --- |
| `Microsoft.Data.Sqlite` | `8.0.11` | 项目隔离 SQLite + FTS5 + WAL | MIT |
| `System.Reflection.Metadata` | `8.0.1` | 只读 PE / CLR 元数据与 IL 读取 | MIT |
| `Microsoft.NET.Test.Sdk` | `17.11.1` | 单元测试宿主（仅 Tests） | MIT |
| `xunit` | `2.9.2` | 单元测试框架（仅 Tests） | Apache-2.0 |
| `xunit.runner.visualstudio` | `2.8.2` | xUnit 测试适配器（仅 Tests） | Apache-2.0 |

## 2. 可选外部只读静态分析工具（按许可证独立配置，不捆绑）
| 工具 | 用途 | 安装/配置说明 | 缺失时的替代方案 |
| --- | --- | --- | --- |
| `ilspycmd` | .NET/C# 只读反编译导出 | 本机已安装 `10.0.1.8346`；在设置中核对路径 | 使用内置 `System.Reflection.Metadata` IL 视图或导入 dnSpyEx 文本 |
| `Ghidra (analyzeHeadless)` | 原生 PE/ELF 静态反编译导出 JSONL | 需 JDK 17+，配合 `Tools/ExportFunctions.java` | 使用内置 PE/ELF 元数据解析或导入 IDA/Ghidra 文本 |
| `JADX` | Android APK/DEX Java 视图导出 | 需 JDK 17+，在设置中指定路径 | 使用内置多 DEX 元数据解析器或导入外部报告 |
| `Apktool` | Android 资源/清单/Smali 解包 | 需 JDK 17+，在设置中指定路径 | 使用内置 APK 归档安全清单浏览 |