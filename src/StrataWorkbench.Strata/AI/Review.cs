using StrataWorkbench.Models;

namespace StrataWorkbench.AI;

public sealed record ReviewDivergence(
    string Field,
    string PrimaryValue,
    string ReviewerValue,
    string Severity);

public sealed record IndependentReviewReport(
    bool Success,
    bool AutoReviewBlocked,
    string? BlockReason,
    AnalysisOutcome? Primary,
    AnalysisOutcome? Reviewer,
    IReadOnlyList<ReviewDivergence> Divergences);

/// <summary>
/// Module 20: AI/Review.cs - Dual-model independent review.
/// Sends identical evidence to the reviewer WITHOUT showing the primary model answer,
/// compares facts/types/returns/evidence, and preserves both versions on conflict for human adjudication.
/// </summary>
public sealed class ReviewService
{
    private readonly AnalysisService _analysis;
    private readonly ModelRouter _router;

    public ReviewService(AnalysisService analysis, ModelRouter router)
    {
        _analysis = analysis;
        _router = router;
    }

    public async Task<IndependentReviewReport> CompareAsync(
        long functionId,
        WorkbenchSettings settings,
        CapabilityMatrix capabilities,
        string? manualPrimaryModel = null,
        string? manualReviewerModel = null,
        CancellationToken ct = default)
    {
        var primaryModel = _router.Select(ModelRole.Primary, settings, manualPrimaryModel);
        var reviewerModel = _router.Select(ModelRole.Reviewer, settings, manualReviewerModel);

        var primary = await _analysis.Explain(functionId, primaryModel, settings, ct: ct);
        if (!primary.Success || primary.Parsed is null)
        {
            return new IndependentReviewReport(false, false, primary.ErrorMessage ?? "初析失败，无法进入复核。", primary, null, Array.Empty<ReviewDivergence>());
        }

        if (capabilities.ModelSwitch != CapabilityState.Supported && !string.Equals(primaryModel, reviewerModel, StringComparison.OrdinalIgnoreCase))
        {
            return new IndependentReviewReport(
                Success: false,
                AutoReviewBlocked: true,
                BlockReason: $"后端尚未核实通过 model 参数自动切换模型（当前状态：{capabilities.ModelSwitch}）。已暂停自动复核，请先在 Strata 中手动切换到 {reviewerModel} 后再重试。",
                Primary: primary,
                Reviewer: null,
                Divergences: Array.Empty<ReviewDivergence>());
        }

        // Independent review: reviewer receives ONLY identical code/evidence, NEVER the primary answer
        var reviewer = await _analysis.Explain(functionId, reviewerModel, settings, bypassCache: true, ct: ct);
        if (!reviewer.ModelVerified)
        {
            return new IndependentReviewReport(
                Success: false,
                AutoReviewBlocked: true,
                BlockReason: $"复核模型未核实（请求 {reviewerModel}，返回 {reviewer.ActualModel}），已暂停自动对比并保留人工核对。",
                Primary: primary,
                Reviewer: reviewer,
                Divergences: Array.Empty<ReviewDivergence>());
        }

        var divergences = ComputeDivergences(primary.Parsed, reviewer.Parsed);
        return new IndependentReviewReport(reviewer.Success, false, reviewer.ErrorMessage, primary, reviewer, divergences);
    }

    public static IReadOnlyList<ReviewDivergence> ComputeDivergences(AnalysisResultPayload primary, AnalysisResultPayload? reviewer)
    {
        var list = new List<ReviewDivergence>();
        if (reviewer is null)
        {
            list.Add(new ReviewDivergence("structured_json", "有效 JSON", "复核模型输出未能解析为有效 JSON", "high"));
            return list;
        }

        if (!string.Equals(primary.Returns.Trim(), reviewer.Returns.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ReviewDivergence("returns", primary.Returns, reviewer.Returns, "high"));
        }

        var pParams = string.Join(", ", primary.Parameters);
        var rParams = string.Join(", ", reviewer.Parameters);
        if (!string.Equals(pParams, rParams, StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ReviewDivergence("parameters", pParams, rParams, "medium"));
        }

        var pTypes = string.Join("; ", primary.Types);
        var rTypes = string.Join("; ", reviewer.Types);
        if (!string.Equals(pTypes, rTypes, StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ReviewDivergence("types", pTypes, rTypes, "medium"));
        }

        var pEv = string.Join(", ", primary.Claims.SelectMany(c => c.Evidence).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x));
        var rEv = string.Join(", ", reviewer.Claims.SelectMany(c => c.Evidence).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x));
        if (!string.Equals(pEv, rEv, StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ReviewDivergence("evidence", pEv, rEv, "medium"));
        }

        if (!string.Equals(primary.Summary.Trim(), reviewer.Summary.Trim(), StringComparison.Ordinal))
        {
            list.Add(new ReviewDivergence("summary", primary.Summary, reviewer.Summary, "info"));
        }

        return list;
    }
}