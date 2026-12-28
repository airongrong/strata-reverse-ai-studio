using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StrataWorkbench.Core;
using StrataWorkbench.Export;
using StrataWorkbench.Host;
using StrataWorkbench.Import;
using StrataWorkbench.Models;
using StrataWorkbench.Runtime;
using StrataWorkbench.Search;
using StrataWorkbench.Strata;
using StrataWorkbench.Tools;

namespace StrataWorkbench.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        try
        {
            return cmd switch
            {
                "self-check" => await RunSelfCheckAsync(),
                "probe" => await RunProbeAsync(args[1..]),
                "import" => await RunImportAsync(args[1..]),
                "mcp" => await RunMcpAsync(args[1..]),
                "export" => RunExport(args[1..]),
                "bench" => await RunBenchAsync(args[1..]),
                _ => UnknownCommand(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[错误] {ex.Message}");
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Strata Reverse AI Studio CLI (跨平台只读静态分析与跑分工具)");
        Console.WriteLine("用法:");
        Console.WriteLine("  self-check                                        环境依赖与本机资源自检");
        Console.WriteLine("  probe --url http://127.0.0.1:13196/v1/ [--model M] 探测本地 Strata 接口与能力表");
        Console.WriteLine("  import --project <dir> --file <path>              只读识别并导入本地二进制/导出文件");
        Console.WriteLine("  mcp --project <dir>                               启动本地只读 MCP stdio 服务");
        Console.WriteLine("  export --project <dir> --format md|html|json|pdf --out <file>");
        Console.WriteLine("  bench --url <url> --models <m1,m2,m3> --out <dir> 运行三模型专项能力跑分");
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"未知子命令：{cmd}");
        PrintUsage();
        return 2;
    }

    private static async Task<int> RunSelfCheckAsync()
    {
        var env = await new EnvironmentCheck().InspectAsync();
        var sample = await new MetricsSampler().SampleAsync();
        Console.WriteLine($"系统: {env.OsDescription} ({env.Architecture})");
        Console.WriteLine($"运行时: {env.DotNetRuntime} | SDK: {env.DotNetSdkVersion ?? "未知"} | CPU核心: {env.CpuLogicalCores}");
        Console.WriteLine($"GPU: {env.GpuSummary}");
        Console.WriteLine($"内存: {sample.RamDisplay} | 显存: {sample.VramDisplay}");
        Console.WriteLine("依赖项检测:");
        foreach (var d in env.Dependencies)
        {
            Console.WriteLine($"  - {d.Name}: {(d.Found ? "已找到" : "缺失")} ({d.Version ?? "-"}) {d.ResolvedPath ?? ""}");
        }
        return 0;
    }

    private static async Task<int> RunProbeAsync(string[] args)
    {
        var url = GetArg(args, "--url") ?? "http://127.0.0.1:13196/v1/";
        var model = GetArg(args, "--model");
        var secModel = GetArg(args, "--model2");
        using var client = new StrataClient(url, new SecretStore());
        var prober = new CapabilityProber(client);
        var cap = await prober.ProbeAsync(model, secModel);
        Console.WriteLine(JsonSerializer.Serialize(cap, new JsonSerializerOptions { WriteIndented = true }));
        return cap.InferenceReady ? 0 : 1;
    }

    private static async Task<int> RunImportAsync(string[] args)
    {
        var projectDir = GetArg(args, "--project") ?? throw new ArgumentException("缺少 --project");
        var filePath = GetArg(args, "--file") ?? throw new ArgumentException("缺少 --file");

        using var store = ProjectStore.Open(projectDir);
        var idx = new SearchIndex(store);
        var cls = await new ArtifactClassifier().IdentifyAsync(filePath);
        var art = await store.UpsertArtifactAsync(cls.Sha256, cls.Kind, cls.Architecture, Path.GetFileName(filePath));

        int fnCount = 0;
        if (cls.Kind == ArtifactKind.GhidraJsonl)
        {
            foreach (var gf in new ExportReader().ReadJsonl(filePath))
            {
                var fn = await store.UpsertFunctionAsync(art.Id, $"rva:{gf.Module}:{gf.Rva}", gf.Name, gf.Signature, filePath);
                var code = string.Join("\n", gf.Lines.Select(l => l.Text));
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();
                await store.AddFragmentAsync(fn.Id, "pseudocode", code, 1, Math.Max(1, gf.Lines.Count), hash);
                await idx.Upsert("function", fn.Id, art.Version, fn.OriginalName, fn.Signature + "\n" + code);
                foreach (var callee in gf.Calls)
                    await store.AddEdgeAsync(fn.StableKey, $"rva:{gf.Module}:{callee}", "call", $"jsonl:{gf.Rva}", 0.95);
                fnCount++;
            }
        }
        else if (cls.Kind == ArtifactKind.ClrAssembly)
        {
            var clr = new ClrReader().ReadMetadata(filePath);
            foreach (var m in clr.Methods)
            {
                var fn = await store.UpsertFunctionAsync(art.Id, m.StableKey, m.MethodName, m.Signature, clr.AssemblyName);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.IlPreview))).ToLowerInvariant();
                await store.AddFragmentAsync(fn.Id, "il", m.IlPreview, 1, m.IlPreview.Split('\n').Length, hash);
                await idx.Upsert("function", fn.Id, art.Version, fn.OriginalName, fn.Signature + "\n" + m.IlPreview);
                fnCount++;
            }
        }
        else if (cls.Kind is ArtifactKind.PeNative or ArtifactKind.ElfNative)
        {
            var nr = new NativeReader();
            var sum = cls.Kind == ArtifactKind.PeNative ? nr.ReadPe(filePath) : nr.ReadElf(filePath);
            foreach (var sym in sum.ExportedSymbols)
            {
                var fn = await store.UpsertFunctionAsync(art.Id, $"{sum.Format.ToLowerInvariant()}:{sym.AddressKey}:{sym.Name}", sym.Name, $"{sym.Kind} {sym.Name} @ {sym.AddressKey}");
                await idx.Upsert("function", fn.Id, art.Version, fn.OriginalName, fn.Signature);
                fnCount++;
            }
        }

        Console.WriteLine($"已导入 {art.RelativePath} ({cls.Kind}, {cls.Architecture}, v{art.Version}, SHA-256={art.Sha256[..12]}...)，解析函数 {fnCount} 个。");
        return 0;
    }

    private static async Task<int> RunMcpAsync(string[] args)
    {
        var projectDir = GetArg(args, "--project") ?? throw new ArgumentException("缺少 --project");
        using var store = ProjectStore.Open(projectDir);
        var server = new ReadOnlyMcpServer(store);
        await server.ServeStdio(Console.In, Console.Out);
        return 0;
    }

    private static int RunExport(string[] args)
    {
        var projectDir = GetArg(args, "--project") ?? throw new ArgumentException("缺少 --project");
        var fmtStr = (GetArg(args, "--format") ?? "md").ToLowerInvariant();
        var outFile = GetArg(args, "--out") ?? throw new ArgumentException("缺少 --out");
        var fmt = fmtStr switch
        {
            "md" or "markdown" => ExportFormat.Markdown,
            "html" => ExportFormat.Html,
            "json" => ExportFormat.Json,
            "pdf" => ExportFormat.Pdf,
            _ => throw new ArgumentException($"不支持的导出格式：{fmtStr}")
        };
        using var store = ProjectStore.Open(projectDir);
        var path = new Reporter(store).Export(outFile, new ExportOptions(fmt));
        Console.WriteLine($"已导出报告：{path}");
        return 0;
    }

    private static async Task<int> RunBenchAsync(string[] args)
    {
        var url = GetArg(args, "--url") ?? "http://127.0.0.1:13196/v1/";
        var modelsArg = GetArg(args, "--models") ?? "Qwen4-35B-A3B-GSQ-RCO-Q4_K_S-ABLITERATED,NemoChonk-Nano-95B-A7B-GSQ-RCO-IQ3_S,Muse-Glimmer-1.5-30B-GSQ-RCO-IQ3_XXS";
        var outDir = GetArg(args, "--out") ?? "./bench-results";
        Directory.CreateDirectory(outDir);

        var models = modelsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cases = new List<BenchmarkCase>
        {
            new("x64_signed_cmp", "x64", 15, "分析以下 x64 片段并输出 JSON：F1:L1 | cmp edi, esi\nF1:L2 | jge L_ok\nF1:L3 | mov eax, -1\nF1:L4 | ret", new[] { "F1:L1", "summary" }),
            new("arm64_loop", "ARM64", 10, "分析以下 ARM64 片段并输出 JSON：F2:L1 | subs w1, w1, #1\nF2:L2 | b.ne L_loop\nF2:L3 | ret", new[] { "F2:L1", "summary" }),
            new("cpp_struct", "C++", 15, "分析以下 C++ 结构体与循环片段并输出 JSON：F3:L1 | struct Item { int32_t id; int32_t weight; };\nF3:L2 | int sum_pos(Item* a, int n) { int s=0; for(int i=0;i<n;i++) if(a[i].weight>0) s+=a[i].weight; return s; }", new[] { "F3:L1", "weight" }),
            new("clr_il_generic", "IL", 10, "分析以下 CLR IL 片段并输出 JSON：F4:L1 | ldarg.0\nF4:L2 | ldarg.1\nF4:L3 | add\nF4:L4 | ret", new[] { "F4:L3", "summary" }),
            new("android_smali", "Java/Smali", 10, "分析以下 Smali 片段并输出 JSON：F5:L1 | if-lez p1, :cond_neg\nF5:L2 | return p1", new[] { "F5:L1", "summary" })
        };

        using var client = new StrataClient(url, new SecretStore());
        var runner = new BenchmarkRunner(client);
        var res = await runner.RunMatrixAsync(models, cases, warmRunsPerCase: 3);
        await File.WriteAllTextAsync(Path.Combine(outDir, "benchmark_runs.csv"), res.CsvOutput, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(outDir, "benchmark_summary.md"), res.SummaryMarkdown, Encoding.UTF8);
        Console.WriteLine(res.SummaryMarkdown);
        return 0;
    }

    private static string? GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}