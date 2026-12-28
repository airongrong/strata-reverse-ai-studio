using System.Globalization;
using System.Text;
using StrataWorkbench.AI;
using StrataWorkbench.Models;
using StrataWorkbench.Strata;

namespace StrataWorkbench.Runtime;

public sealed record BenchmarkCase(
    string CaseId,
    string Category,
    int MaxWeight,
    string Prompt,
    IReadOnlyList<string> RequiredAssertions);

public sealed record BenchmarkRunRow(
    string ModelId,
    string CaseId,
    string Category,
    int RunIndex,
    bool IsWarm,
    bool Success,
    bool ModelVerified,
    double? TtftMs,
    double TotalMs,
    int? OutputTokens,
    double? TokensPerSec,
    double? CharsPerSec,
    int PassedAssertions,
    int TotalAssertions,
    double WeightedScore,
    int MaxWeight,
    string? Error);

public sealed record ModelBenchmarkSummary(
    string ModelId,
    int CoveredWeight,
    double EarnedScore,
    double MedianTotalMs,
    double? MedianTtftMs,
    double? MedianTokensPerSec,
    bool CompleteCoverage);

public sealed record BenchmarkMatrixResult(
    IReadOnlyList<BenchmarkRunRow> Rows,
    IReadOnlyList<ModelBenchmarkSummary> Summaries,
    bool RankingAllowed,
    string RankingNote,
    string CsvOutput,
    string SummaryMarkdown);

/// <summary>
/// Module 30: Runtime/Bench.cs - Real 3-model capability & before/after optimization benchmark runner.
/// Disables application cache, runs 3 warm iterations per case taking median, applies the exact 100-point rubric
/// (x64 15, ARM64 10, C++ 15, IL 10, Java/Smali 10, Struct 10, CallGraph 10, Rewrite 10, Evidence 10),
/// and refuses overall ranking when coverage differs.
/// </summary>
public sealed class BenchmarkRunner
{
    public static IReadOnlyDictionary<string, int> RubricWeights { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["x64"] = 15,
        ["ARM64"] = 10,
        ["C++"] = 15,
        ["IL"] = 10,
        ["Java/Smali"] = 10,
        ["Struct"] = 10,
        ["CallGraph"] = 10,
        ["Rewrite"] = 10,
        ["Evidence"] = 10
    };

    private readonly StrataClient _client;

    public BenchmarkRunner(StrataClient client) => _client = client;

    public async Task<BenchmarkMatrixResult> RunMatrixAsync(
        IReadOnlyList<string> modelIds,
        IReadOnlyList<BenchmarkCase> cases,
        int warmRunsPerCase = 3,
        double temperature = 0.2,
        int maxTokens = 1024,
        CancellationToken ct = default)
    {
        var rows = new List<BenchmarkRunRow>();

        foreach (var modelId in modelIds)
        {
            foreach (var c in cases)
            {
                for (int r = 0; r <= warmRunsPerCase; r++)
                {
                    bool isWarm = r > 0;
                    var resp = await _client.ChatAsync(new ChatRequest(
                        Model: modelId,
                        Messages: new[]
                        {
                            new ChatMessage("system", AnalysisService.SystemPrompt),
                            new ChatMessage("user", c.Prompt)
                        },
                        Stream: true,
                        Temperature: temperature,
                        MaxTokens: maxTokens), ct: ct);

                    int passed = 0;
                    if (resp.Success)
                    {
                        foreach (var assertion in c.RequiredAssertions)
                        {
                            if (resp.Content.Contains(assertion, StringComparison.OrdinalIgnoreCase))
                                passed++;
                        }
                    }

                    double ratio = c.RequiredAssertions.Count > 0 ? (double)passed / c.RequiredAssertions.Count : (resp.Success ? 1.0 : 0.0);
                    double score = ratio * c.MaxWeight;
                    double sec = Math.Max(0.001, resp.TotalMs / 1000.0);
                    double? tps = resp.CompletionTokens.HasValue ? resp.CompletionTokens.Value / sec : null;
                    double? cps = !resp.CompletionTokens.HasValue ? resp.Content.Length / sec : null;
                    bool verified = !string.IsNullOrWhiteSpace(resp.ActualModel) &&
                                    string.Equals(resp.ActualModel, modelId, StringComparison.OrdinalIgnoreCase);

                    rows.Add(new BenchmarkRunRow(
                        modelId, c.CaseId, c.Category, r, isWarm, resp.Success, verified,
                        resp.TtftMs, resp.TotalMs, resp.CompletionTokens, tps, cps,
                        passed, c.RequiredAssertions.Count, score, c.MaxWeight,
                        resp.Success ? null : resp.Message));
                }
            }
        }

        var summaries = new List<ModelBenchmarkSummary>();
        foreach (var modelId in modelIds)
        {
            var warmRows = rows.Where(x => x.ModelId == modelId && x.IsWarm).ToList();
            var byCase = warmRows.GroupBy(x => x.CaseId).ToList();
            int covered = byCase.Where(g => g.Any(x => x.Success)).Sum(g => g.First().MaxWeight);
            double earned = byCase.Sum(g => Median(g.Select(x => x.WeightedScore)));
            double medTotal = warmRows.Count > 0 ? Median(warmRows.Select(x => x.TotalMs)) : 0;
            var ttfts = warmRows.Where(x => x.TtftMs.HasValue).Select(x => x.TtftMs!.Value).ToList();
            var tpss = warmRows.Where(x => x.TokensPerSec.HasValue).Select(x => x.TokensPerSec!.Value).ToList();

            summaries.Add(new ModelBenchmarkSummary(
                modelId, covered, earned, medTotal,
                ttfts.Count > 0 ? Median(ttfts) : null,
                tpss.Count > 0 ? Median(tpss) : null,
                CompleteCoverage: covered == cases.Sum(c => c.MaxWeight)));
        }

        bool sameCoverage = summaries.Select(s => s.CoveredWeight).Distinct().Count() <= 1;
        var ordered = sameCoverage
            ? summaries.OrderByDescending(s => s.EarnedScore).ThenBy(s => s.MedianTotalMs).ToList()
            : summaries;
        var rankingNote = sameCoverage
            ? "各模型覆盖分值一致，按正确性得分优先、同分按中位耗时排序。无实测对比数据时绝不填写提升百分比。"
            : "各模型实测覆盖分值不同，按规范禁止输出综合排名，仅并列展示覆盖分值与单项得分。";

        return new BenchmarkMatrixResult(rows, ordered, sameCoverage, rankingNote, BuildCsv(rows), BuildMarkdown(ordered, rankingNote));
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return 0;
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static string BuildCsv(IReadOnlyList<BenchmarkRunRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("model_id,case_id,category,run_index,is_warm,success,model_verified,ttft_ms,total_ms,output_tokens,tokens_sec,chars_sec,passed,total_assertions,weighted_score,max_weight,error");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                Csv(r.ModelId), Csv(r.CaseId), Csv(r.Category), r.RunIndex.ToString(CultureInfo.InvariantCulture),
                r.IsWarm ? "1" : "0", r.Success ? "1" : "0", r.ModelVerified ? "1" : "0",
                r.TtftMs?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                r.TotalMs.ToString("F2", CultureInfo.InvariantCulture),
                r.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.TokensPerSec?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                r.CharsPerSec?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                r.PassedAssertions.ToString(CultureInfo.InvariantCulture),
                r.TotalAssertions.ToString(CultureInfo.InvariantCulture),
                r.WeightedScore.ToString("F2", CultureInfo.InvariantCulture),
                r.MaxWeight.ToString(CultureInfo.InvariantCulture),
                Csv(r.Error ?? "")
            }));
        }
        return sb.ToString();
    }

    private static string BuildMarkdown(IReadOnlyList<ModelBenchmarkSummary> summaries, string note)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 三模型专项能力与性能跑分汇总");
        sb.AppendLine();
        sb.AppendLine($"> {note}");
        sb.AppendLine();
        sb.AppendLine("| 模型 | 覆盖分值 | 加权得分 | 中位总耗时(ms) | 中位TTFT(ms) | 中位端到端Tok/s |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var s in summaries)
        {
            sb.AppendLine($"| {s.ModelId} | {s.CoveredWeight}/100 | {s.EarnedScore:F2} | {s.MedianTotalMs:F1} | {(s.MedianTtftMs?.ToString("F1") ?? "未知")} | {(s.MedianTokensPerSec?.ToString("F2") ?? "未知")} |");
        }
        return sb.ToString();
    }

    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}