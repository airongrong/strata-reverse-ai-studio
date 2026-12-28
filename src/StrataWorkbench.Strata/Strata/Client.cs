using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrataWorkbench.Host;
using StrataWorkbench.Search;

namespace StrataWorkbench.Strata;

public enum StrataErrorKind
{
    None,
    InvalidEndpoint,
    Unauthorized401,
    Forbidden403,
    NotFound404,
    RateLimited429,
    RedirectBlocked,
    ConnectionFailed,
    Timeout,
    StreamIncomplete,
    ServerError,
    InvalidResponse
}

public sealed record ModelsListResult(
    bool Success,
    int? StatusCode,
    StrataErrorKind ErrorKind,
    string Message,
    IReadOnlyList<string> ModelIds);

public sealed record ChatMessage(string Role, object Content);

public sealed record ChatRequest(
    string Model,
    IReadOnlyList<ChatMessage> Messages,
    bool Stream = true,
    double? Temperature = null,
    int? MaxTokens = null,
    int? FirstTokenTimeoutSeconds = null);

public sealed record ChatResponse(
    bool Success,
    bool Complete,
    int? StatusCode,
    StrataErrorKind ErrorKind,
    string Message,
    string Content,
    string RequestedModel,
    string? ActualModel,
    double? TtftMs,
    double TotalMs,
    int? PromptTokens,
    int? CompletionTokens,
    bool UsedStreamFallback);

/// <summary>
/// Module 03: Strata/Client.cs - Local-only Strata OpenAI-compatible HTTP client.
/// Strictly permits only 127.0.0.1 or [::1], disables proxy and redirects, normalizes /v1/ base URL,
/// classifies 401/403/404/429/timeout/disconnect, and supports streaming with single safe fallback.
/// </summary>
public sealed class StrataClient : IEmbeddingProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly SecretStore? _secretStore;
    private readonly string _normalizedBaseUrl;

    public string BaseUrl => _normalizedBaseUrl;

    public StrataClient(string baseUrl, SecretStore? secretStore = null, HttpMessageHandler? customHandler = null)
    {
        _normalizedBaseUrl = ValidateAndNormalizeLoopbackBaseUrl(baseUrl);
        _secretStore = secretStore;

        var handler = customHandler ?? new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static string ValidateAndNormalizeLoopbackBaseUrl(string rawBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawBaseUrl))
            throw new ArgumentException("Strata 接口地址不能为空。", nameof(rawBaseUrl));

        if (!Uri.TryCreate(rawBaseUrl.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException("无效的 Strata 接口 URL。", nameof(rawBaseUrl));

        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("仅允许本机 HTTP/HTTPS 协议。", nameof(rawBaseUrl));

        var host = uri.Host;
        bool isStrictLoopback = string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
                                string.Equals(host, "::1", StringComparison.Ordinal) ||
                                string.Equals(host, "[::1]", StringComparison.Ordinal);
        if (!isStrictLoopback)
            throw new InvalidOperationException($"安全策略拒绝非本机地址：{host}（仅允许 127.0.0.1 或 [::1]）。");

        // Normalize path: ensure /v1/ with deduplicated slashes
        var path = uri.AbsolutePath;
        while (path.Contains("//", StringComparison.Ordinal)) path = path.Replace("//", "/", StringComparison.Ordinal);
        path = path.TrimEnd('/');
        if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path += "/v1";
        path += "/";

        var builder = new UriBuilder(uri) { Path = path, Query = "", Fragment = "" };
        return builder.Uri.ToString();
    }

    private void AttachAuth(HttpRequestMessage req)
    {
        var secret = _secretStore?.Read(_normalizedBaseUrl);
        if (!string.IsNullOrWhiteSpace(secret))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
    }

    public async Task<ModelsListResult> ListModelsAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _normalizedBaseUrl + "models");
        AttachAuth(req);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            var code = (int)resp.StatusCode;
            if (code is >= 300 and <= 399)
                return new ModelsListResult(false, code, StrataErrorKind.RedirectBlocked, "已阻止重定向响应，请确认本机 Strata 接口地址。", Array.Empty<string>());

            if (!resp.IsSuccessStatusCode)
                return ClassifyModelsError(resp.StatusCode);

            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        var id = idProp.GetString();
                        if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
                    }
                }
            }

            var msg = ids.Count > 0 ? $"连接成功，检测到 {ids.Count} 个模型 ID。" : "HTTP 200 但未返回 data[].id，可手动填写模型 ID。";
            return new ModelsListResult(true, 200, StrataErrorKind.None, msg, ids);
        }
        catch (OperationCanceledException)
        {
            return new ModelsListResult(false, null, StrataErrorKind.Timeout, "查询模型列表超时。", Array.Empty<string>());
        }
        catch (HttpRequestException ex)
        {
            return new ModelsListResult(false, null, StrataErrorKind.ConnectionFailed, $"连接本机 Strata 失败，请确认服务已启动：{ex.Message}", Array.Empty<string>());
        }
        catch (JsonException)
        {
            return new ModelsListResult(false, 200, StrataErrorKind.InvalidResponse, "响应不是有效的 JSON 格式。", Array.Empty<string>());
        }
    }

    public async Task<ChatResponse> ChatAsync(
        ChatRequest request,
        Action<string>? onDelta = null,
        CancellationToken ct = default)
    {
        var result = await SendChatOnceAsync(request, onDelta, usedFallback: false, ct);

        // Single fallback rule: only if stream=true, zero content received, and backend explicitly rejects streaming (400/422/501)
        if (request.Stream && !result.Success && string.IsNullOrEmpty(result.Content)
            && result.StatusCode is 400 or 422 or 501)
        {
            var nonStreamReq = request with { Stream = false };
            return await SendChatOnceAsync(nonStreamReq, onDelta, usedFallback: true, ct);
        }

        return result;
    }

    private async Task<ChatResponse> SendChatOnceAsync(
        ChatRequest request,
        Action<string>? onDelta,
        bool usedFallback,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var firstTokenTimeout = TimeSpan.FromSeconds(Math.Clamp(request.FirstTokenTimeoutSeconds ?? 180, 5, 600));

        var payloadDict = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["messages"] = request.Messages.Select(m => new Dictionary<string, object?> { ["role"] = m.Role, ["content"] = m.Content }).ToList(),
            ["stream"] = request.Stream
        };
        if (request.Temperature.HasValue) payloadDict["temperature"] = request.Temperature.Value;
        if (request.MaxTokens.HasValue) payloadDict["max_tokens"] = request.MaxTokens.Value;

        var json = JsonSerializer.Serialize(payloadDict, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });

        using var req = new HttpRequestMessage(HttpMethod.Post, _normalizedBaseUrl + "chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        AttachAuth(req);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(firstTokenTimeout);

        try
        {
            var completionOpt = request.Stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
            using var resp = await _http.SendAsync(req, completionOpt, timeoutCts.Token);
            var code = (int)resp.StatusCode;
            if (code is >= 300 and <= 399)
            {
                sw.Stop();
                return new ChatResponse(false, false, code, StrataErrorKind.RedirectBlocked, "已阻止重定向响应。", "", request.Model, null, null, sw.Elapsed.TotalMilliseconds, null, null, usedFallback);
            }

            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
                sw.Stop();
                var (kind, msg) = ClassifyStatus(resp.StatusCode, errBody);
                return new ChatResponse(false, false, code, kind, msg, "", request.Model, null, null, sw.Elapsed.TotalMilliseconds, null, null, usedFallback);
            }

            if (request.Stream)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token);
                var sse = await SseReader.ReadAsync(stream, sw, onDelta, timeoutCts.Token);
                sw.Stop();
                return new ChatResponse(
                    Success: sse.Complete,
                    Complete: sse.Complete,
                    StatusCode: code,
                    ErrorKind: sse.Complete ? StrataErrorKind.None : StrataErrorKind.StreamIncomplete,
                    Message: sse.ErrorReason ?? "流式推理完成。",
                    Content: sse.FullContent,
                    RequestedModel: request.Model,
                    ActualModel: sse.ActualModel,
                    TtftMs: sse.TtftMs,
                    TotalMs: sw.Elapsed.TotalMilliseconds,
                    PromptTokens: sse.PromptTokens,
                    CompletionTokens: sse.CompletionTokens,
                    UsedStreamFallback: usedFallback);
            }
            else
            {
                var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
                sw.Stop();
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                string? actualModel = root.TryGetProperty("model", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() : null;
                int? pt = null, ctTok = null;
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    if (u.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv)) pt = pv;
                    if (u.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv)) ctTok = cv;
                }
                string content = "";
                if (root.TryGetProperty("choices", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0
                    && ch[0].TryGetProperty("message", out var msgObj) && msgObj.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String)
                {
                    content = cProp.GetString() ?? "";
                }
                else
                {
                    return new ChatResponse(false, false, code, StrataErrorKind.InvalidResponse, "响应缺少 choices[0].message.content。", "", request.Model, actualModel, null, sw.Elapsed.TotalMilliseconds, pt, ctTok, usedFallback);
                }

                // Non-streaming records total latency only (TTFT is null)
                return new ChatResponse(true, true, code, StrataErrorKind.None, "非流式推理完成。", content, request.Model, actualModel, null, sw.Elapsed.TotalMilliseconds, pt, ctTok, usedFallback);
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new ChatResponse(false, false, null, StrataErrorKind.Timeout, "推理请求超时或已取消，结果不完整。", "", request.Model, null, null, sw.Elapsed.TotalMilliseconds, null, null, usedFallback);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            return new ChatResponse(false, false, null, StrataErrorKind.ConnectionFailed, $"连接本机 Strata 失败：{ex.Message}", "", request.Model, null, null, sw.Elapsed.TotalMilliseconds, null, null, usedFallback);
        }
        catch (JsonException)
        {
            sw.Stop();
            return new ChatResponse(false, false, 200, StrataErrorKind.InvalidResponse, "无法解析推理 JSON 响应。", "", request.Model, null, null, sw.Elapsed.TotalMilliseconds, null, null, usedFallback);
        }
    }

    public async Task<float[]?> TryEmbedAsync(string model, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var json = JsonSerializer.Serialize(new { model, input = text });
        using var req = new HttpRequestMessage(HttpMethod.Post, _normalizedBaseUrl + "embeddings")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        AttachAuth(req);
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var arr = doc.RootElement.GetProperty("data")[0].GetProperty("embedding");
            var vec = new float[arr.GetArrayLength()];
            int idx = 0;
            foreach (var el in arr.EnumerateArray()) vec[idx++] = el.GetSingle();
            return vec;
        }
        catch
        {
            return null;
        }
    }

    private static ModelsListResult ClassifyModelsError(HttpStatusCode status)
    {
        var (kind, msg) = ClassifyStatus(status, "");
        return new ModelsListResult(false, (int)status, kind, msg, Array.Empty<string>());
    }

    private static (StrataErrorKind Kind, string Message) ClassifyStatus(HttpStatusCode status, string body)
    {
        return (int)status switch
        {
            401 => (StrataErrorKind.Unauthorized401, "HTTP 401：需要本地 API 认证凭据，请在设置中填入 Strata 密钥。"),
            403 => (StrataErrorKind.Forbidden403, "HTTP 403：权限不足，请检查 Strata 本地 API 权限配置。"),
            404 => (StrataErrorKind.NotFound404, "HTTP 404：接口路径不存在，请核对 baseUrl 是否包含 /v1/。"),
            429 => (StrataErrorKind.RateLimited429, "HTTP 429：请求过于频繁或服务繁忙，请稍后重试。"),
            >= 500 => (StrataErrorKind.ServerError, $"HTTP {(int)status}：本机模型服务内部错误。"),
            _ => (StrataErrorKind.ServerError, $"HTTP {(int)status}：{(string.IsNullOrWhiteSpace(body) ? "请求失败" : body[..Math.Min(160, body.Length)])}")
        };
    }

    public void Dispose() => _http.Dispose();
}