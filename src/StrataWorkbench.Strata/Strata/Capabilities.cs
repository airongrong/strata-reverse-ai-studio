using StrataWorkbench.Models;

namespace StrataWorkbench.Strata;

/// <summary>
/// Module 05: Strata/Capabilities.cs - Probes actual local Strata API capabilities.
/// Keeps unknown capabilities disabled; never fabricates unload, VRAM control, or DFlash support.
/// </summary>
public sealed class CapabilityProber
{
    private readonly StrataClient _client;

    public CapabilityProber(StrataClient client) => _client = client;

    public async Task<CapabilityMatrix> ProbeAsync(
        string? primaryModelId = null,
        string? secondaryModelId = null,
        string? embeddingModelId = null,
        CancellationToken ct = default)
    {
        var matrix = new CapabilityMatrix { ProbedAt = DateTimeOffset.UtcNow };
        var notes = new List<string>();

        var modelsRes = await _client.ListModelsAsync(ct);
        if (modelsRes.Success && modelsRes.ModelIds.Count > 0)
        {
            matrix.Models = CapabilityState.Supported;
            notes.Add($"检测到 {modelsRes.ModelIds.Count} 个模型 ID");
        }
        else if (modelsRes.ErrorKind is StrataErrorKind.Unauthorized401 or StrataErrorKind.Forbidden403 or StrataErrorKind.ConnectionFailed)
        {
            matrix.Models = CapabilityState.Unknown;
            matrix.DiagnosticSummary = modelsRes.Message;
            return matrix;
        }
        else
        {
            matrix.Models = CapabilityState.Unsupported;
            notes.Add(modelsRes.Message);
        }

        var testModel = !string.IsNullOrWhiteSpace(primaryModelId)
            ? primaryModelId
            : modelsRes.ModelIds.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(testModel))
        {
            matrix.DiagnosticSummary = "未获取到模型 ID，请先在设置中手动填写模型 ID 后再探测推理能力。";
            return matrix;
        }

        // 1. Minimal non-streaming chat probe ("只回复 OK")
        var nonStream = await _client.ChatAsync(new ChatRequest(
            Model: testModel,
            Messages: new[] { new ChatMessage("user", "只回复 OK") },
            Stream: false,
            MaxTokens: 16,
            FirstTokenTimeoutSeconds: 30), ct: ct);

        matrix.Chat = nonStream.Success && !string.IsNullOrWhiteSpace(nonStream.Content)
            ? CapabilityState.Supported
            : CapabilityState.Unsupported;

        if (matrix.Chat != CapabilityState.Supported)
        {
            matrix.DiagnosticSummary = $"最小问答探测未通过：{nonStream.Message}";
            return matrix;
        }

        // 2. Streaming SSE probe
        var streamRes = await _client.ChatAsync(new ChatRequest(
            Model: testModel,
            Messages: new[] { new ChatMessage("user", "只回复 OK") },
            Stream: true,
            MaxTokens: 16,
            FirstTokenTimeoutSeconds: 30), ct: ct);

        matrix.Stream = streamRes.Success && !streamRes.UsedStreamFallback
            ? CapabilityState.Supported
            : CapabilityState.Unsupported;

        matrix.Usage = (nonStream.CompletionTokens.HasValue || streamRes.CompletionTokens.HasValue)
            ? CapabilityState.Supported
            : CapabilityState.Unsupported;

        // 3. Model switching verification via model parameter
        if (!string.IsNullOrWhiteSpace(secondaryModelId) && !string.Equals(secondaryModelId, testModel, StringComparison.Ordinal))
        {
            var switchRes = await _client.ChatAsync(new ChatRequest(
                Model: secondaryModelId,
                Messages: new[] { new ChatMessage("user", "只回复 OK") },
                Stream: false,
                MaxTokens: 8,
                FirstTokenTimeoutSeconds: 30), ct: ct);
            matrix.ModelSwitch = switchRes.Success && string.Equals(switchRes.ActualModel, secondaryModelId, StringComparison.OrdinalIgnoreCase)
                ? CapabilityState.Supported
                : CapabilityState.Unknown;
        }

        // 4. Optional embeddings probe
        if (!string.IsNullOrWhiteSpace(embeddingModelId))
        {
            var vec = await _client.TryEmbedAsync(embeddingModelId, "test", ct);
            matrix.Embeddings = vec is { Length: > 0 } ? CapabilityState.Supported : CapabilityState.Unsupported;
        }

        // Vision, Unload, Context, Draft remain Unknown (disabled) unless explicitly verified by a supported public API.
        matrix.DiagnosticSummary = string.Join("；", notes.Append("推理可用"));
        return matrix;
    }
}