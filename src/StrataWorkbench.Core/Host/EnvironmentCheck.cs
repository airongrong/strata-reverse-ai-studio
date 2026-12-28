using System.Diagnostics;
using System.Runtime.InteropServices;
using StrataWorkbench.Models;

namespace StrataWorkbench.Host;

public sealed record DependencyCheckItem(
    string Name,
    bool Found,
    string? ResolvedPath,
    string? Version,
    string Guidance);

public sealed record EnvironmentReport(
    string OsDescription,
    string Architecture,
    string DotNetRuntime,
    int CpuLogicalCores,
    string? DotNetSdkVersion,
    string? GpuSummary,
    IReadOnlyList<DependencyCheckItem> Dependencies,
    DateTimeOffset CheckedAt);

/// <summary>
/// Module 01: Host/EnvironmentCheck.cs - Inspects runtime, SDK, GPU, and third-party read-only static analysis tools.
/// </summary>
public sealed class EnvironmentCheck
{
    public async Task<EnvironmentReport> InspectAsync(
        WorkbenchSettings? settings = null,
        CancellationToken ct = default)
    {
        settings ??= WorkbenchSettings.CreateDefaults();

        var dotnetSdk = await RunVersionProbeAsync("dotnet", "--version", ct);
        var gpuInfo = await RunVersionProbeAsync("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader", ct);

        var deps = new List<DependencyCheckItem>
        {
            await CheckToolAsync("ilspycmd", settings.IlSpyCmdPath, "--version",
                "用于 .NET/C# 只读反编译导出；可通过 dotnet tool install -g ilspycmd 安装并在设置中指定路径。", ct),
            await CheckToolAsync("java", settings.JavaPath, "-version",
                "JADX、Apktool 和 Ghidra Headless 依赖 JDK 17+；未在 PATH 找到时可在设置中手动定位 java.exe。", ct),
            await CheckToolAsync("jadx", settings.JadxPath, "--version",
                "用于 Android APK/DEX 只读 Java 视图导出；缺失时仍可使用内置 DEX 元数据解析器或导入外部文本报告。", ct),
            await CheckToolAsync("apktool", settings.ApktoolPath, "--version",
                "用于 Android 资源、清单与 Smali 只读解包；缺失时仍可列出归档与 DEX 结构。", ct),
            await CheckToolAsync("analyzeHeadless (Ghidra)", settings.GhidraHeadlessPath, "-help",
                "用于原生 PE/ELF 静态导出 JSONL（配合 Tools/ExportFunctions.java）；缺失时仍可浏览 PE/ELF 元数据并导入外部 JSONL/文本。", ct),
            CheckDirectory("Strata 安装目录", settings.StrataInstallDir,
                "只读检测本地 Strata 目录，绝不修改其内部文件；如安装路径不同请在设置中更新。"),
            CheckDirectory("Strata 数据目录", settings.StrataDataDir,
                "只读检测本地 Strata 模型与数据目录，绝不复制或删除模型文件。")
        };

        return new EnvironmentReport(
            OsDescription: RuntimeInformation.OSDescription,
            Architecture: RuntimeInformation.OSArchitecture.ToString(),
            DotNetRuntime: RuntimeInformation.FrameworkDescription,
            CpuLogicalCores: Environment.ProcessorCount,
            DotNetSdkVersion: dotnetSdk.Success ? dotnetSdk.Output : null,
            GpuSummary: gpuInfo.Success ? gpuInfo.Output : "未知",
            Dependencies: deps,
            CheckedAt: DateTimeOffset.UtcNow);
    }

    private static DependencyCheckItem CheckDirectory(string name, string path, string guidance)
    {
        var exists = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
        return new DependencyCheckItem(name, exists, exists ? path : null, exists ? "存在" : null, guidance);
    }

    private static async Task<DependencyCheckItem> CheckToolAsync(
        string name,
        string configuredPath,
        string versionArg,
        string guidance,
        CancellationToken ct)
    {
        var candidate = string.IsNullOrWhiteSpace(configuredPath) ? name.Split(' ')[0] : configuredPath;
        var resolved = ResolveExecutable(candidate);
        if (resolved is null)
        {
            return new DependencyCheckItem(name, false, null, null, guidance);
        }

        var probe = await RunVersionProbeAsync(resolved, versionArg, ct);
        var verLine = probe.Output?.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return new DependencyCheckItem(name, true, resolved, string.IsNullOrWhiteSpace(verLine) ? "已定位" : verLine, guidance);
    }

    public static string? ResolveExecutable(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        if (File.Exists(candidate))
            return Path.GetFullPath(candidate);

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = OperatingSystem.IsWindows()
            ? new[] { "", ".exe", ".cmd", ".bat" }
            : new[] { "" };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                var full = Path.Combine(dir.Trim(), candidate + ext);
                if (File.Exists(full))
                    return full;
            }
        }
        return null;
    }

    private static async Task<(bool Success, string? Output)> RunVersionProbeAsync(
        string exe,
        string args,
        CancellationToken ct)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            foreach (var arg in args.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                process.StartInfo.ArgumentList.Add(arg);
            }

            if (!process.Start())
                return (false, null);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            var combined = (await stdoutTask + "\n" + await stderrTask).Trim();
            return (process.ExitCode == 0 || !string.IsNullOrWhiteSpace(combined), combined);
        }
        catch
        {
            return (false, null);
        }
    }
}
