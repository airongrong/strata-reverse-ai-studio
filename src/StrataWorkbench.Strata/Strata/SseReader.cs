using System.Text;
using System.Text.Json;

namespace StrataWorkbench.Strata;

public sealed record SseDeltaEvent(
    string? ContentDelta,
    string? Model,
    int? PromptTokens,
    int? CompletionTokens,
    bool IsDone);

public sealed record SseReadSummary(
    string FullContent,
    string? ActualModel,
    int? PromptTokens,
    int? CompletionTokens,
    double? TtftMs,
    bool Complete,
    string? ErrorReason);

/// <summary>
/// Module 04: Strata/SseReader.cs - Parses OpenAI-compatible Server-Sent Events (SSE) streams.
/// Handles multi-byte UTF-8 split across HTTP chunks, multi-line data: fields, [DONE], empty deltas, usage, and cancellation.
/// </summary>
public static class SseReader
{
    public static async Task<SseReadSummary> ReadAsync(
        Stream stream,
        System.Diagnostics.Stopwatch stopwatch,
        Action<string>? onDelta = null,
        CancellationToken ct = default)
    {
        var full = new StringBuilder();
        string? actualModel = null;
        int? promptTokens = null;
        int? completionTokens = null;
        double? ttftMs = null;
        bool sawDone = false;

        // StreamReader with UTF8 decoder properly handles multi-byte Chinese characters split across arbitrary chunk boundaries.
        using var reader = new StreamReader(stream, new UTF8Encoding(false, throwOnInvalidBytes: false), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var dataLines = new List<string>();

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await reader.ReadLineAsync(ct);
                if (line is null)
                {
                    // EOF: flush any buffered multi-line data block
                    if (dataLines.Count > 0)
                    {
                        ProcessEvent(string.Join("\n", dataLines), ref actualModel, ref promptTokens, ref completionTokens, ref ttftMs, ref sawDone, full, stopwatch, onDelta);
                        dataLines.Clear();
                    }
                    break;
                }

                if (line.Length == 0)
                {
                    if (dataLines.Count > 0)
                    {
                        ProcessEvent(string.Join("\n", dataLines), ref actualModel, ref promptTokens, ref completionTokens, ref ttftMs, ref sawDone, full, stopwatch, onDelta);
                        dataLines.Clear();
                        if (sawDone) break;
                    }
                    continue;
                }

                if (line.StartsWith(":", StringComparison.Ordinal))
                {
                    continue; // SSE comment / keep-alive
                }

                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var payload = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                    dataLines.Add(payload);
                }
            }

            return new SseReadSummary(
                full.ToString(),
                actualModel,
                promptTokens,
                completionTokens,
                ttftMs,
                Complete: sawDone,
                ErrorReason: sawDone ? null : "流在收到 [DONE] 前提前结束，结果标记为不完整。");
        }
        catch (OperationCanceledException)
        {
            return new SseReadSummary(full.ToString(), actualModel, promptTokens, completionTokens, ttftMs, Complete: false, ErrorReason: "请求已取消或超时，结果不完整。");
        }
        catch (Exception ex)
        {
            return new SseReadSummary(full.ToString(), actualModel, promptTokens, completionTokens, ttftMs, Complete: false, ErrorReason: $"流式读取中断: {ex.Message}");
        }
    }

    private static void ProcessEvent(
        string payload,
        ref string? actualModel,
        ref int? promptTokens,
        ref int? completionTokens,
        ref double? ttftMs,
        ref bool sawDone,
        StringBuilder full,
        System.Diagnostics.Stopwatch sw,
        Action<string>? onDelta)
    {
        var trimmed = payload.Trim();
        if (trimmed == "[DONE]")
        {
            sawDone = true;
            return;
        }

        if (string.IsNullOrEmpty(trimmed))
            return;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String)
            {
                actualModel = mProp.GetString();
            }

            if (root.TryGetProperty("usage", out var uProp) && uProp.ValueKind == JsonValueKind.Object)
            {
                if (uProp.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out var ptVal))
                    promptTokens = ptVal;
                if (uProp.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out var ctVal))
                    completionTokens = ctVal;
            }

            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object
                    && delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        ttftMs ??= sw.Elapsed.TotalMilliseconds;
                        full.Append(text);
                        onDelta?.Invoke(text);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed SSE comment/heartbeat frames without crashing stream
        }
    }
}