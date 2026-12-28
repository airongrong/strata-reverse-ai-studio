using StrataWorkbench.Models;

namespace StrataWorkbench.AI;

public enum ModelRole
{
    Primary,    // Qwen4 主力初析
    Reviewer,   // NemoChonk-95B 独立复核
    Assistant   // Muse-Glimmer 短任务候选
}

public sealed record ModelVerificationResult(
    bool Verified,
    string RequestedModel,
    string ActualModelDisplay,
    string Message);

/// <summary>
/// Module 21: AI/Router.cs - Schedules Qwen4 primary, 95B reviewer, Glimmer assistant;
/// supports manual override and strictly blocks unverified automatic model switching.
/// </summary>
public sealed class ModelRouter
{
    public string Select(ModelRole role, WorkbenchSettings settings, string? manualOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(manualOverride))
            return manualOverride.Trim();

        return role switch
        {
            ModelRole.Primary => settings.PrimaryModelId,
            ModelRole.Reviewer => settings.ReviewerModelId,
            ModelRole.Assistant => settings.AssistantModelId,
            _ => settings.PrimaryModelId
        };
    }

    public ModelVerificationResult Verify(string requestedModel, string? actualModel, CapabilityMatrix capabilities)
    {
        if (string.IsNullOrWhiteSpace(actualModel))
        {
            return new ModelVerificationResult(
                false,
                requestedModel,
                "未核实",
                "后端响应未返回 model 字段，显示为“未核实”；已禁止自动切换，请在 Strata 中手动确认当前加载模型。");
        }

        bool exact = string.Equals(requestedModel.Trim(), actualModel.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!exact)
        {
            return new ModelVerificationResult(
                false,
                requestedModel,
                actualModel,
                $"返回模型（{actualModel}）与请求模型（{requestedModel}）不一致，已暂停自动复核并提示在 Strata 中手动切换。");
        }

        if (capabilities.ModelSwitch == CapabilityState.Unsupported)
        {
            return new ModelVerificationResult(true, requestedModel, actualModel, "当前模型匹配，但后端不支持自动切换。");
        }

        return new ModelVerificationResult(true, requestedModel, actualModel, "模型已核实匹配。");
    }
}