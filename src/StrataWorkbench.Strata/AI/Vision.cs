using StrataWorkbench.Models;
using StrataWorkbench.Strata;

namespace StrataWorkbench.AI;

public sealed record VisionResult(bool Success, string Content, string? ErrorMessage);

/// <summary>
/// Module 22: AI/Vision.cs - Local screenshot/diagram understanding strictly gated by verified Vision capability.
/// </summary>
public sealed class VisionService
{
    private readonly StrataClient _client;

    public VisionService(StrataClient client) => _client = client;

    public async Task<VisionResult> DescribeAsync(
        string imagePath,
        string modelId,
        CapabilityMatrix capabilities,
        string prompt = "请用中文描述这张本地软件界面或结构截图中的关键信息与控件标签，仅陈述可见事实。",
        CancellationToken ct = default)
    {
        if (capabilities.Vision != CapabilityState.Supported)
        {
            return new VisionResult(false, "", $"当前模型/接口视觉能力状态为 {capabilities.Vision}，未通过视觉能力探测前保持禁用。");
        }

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return new VisionResult(false, "", "所选图片文件不存在。");
        }

        var ext = Path.GetExtension(imagePath).ToLowerInvariant();
        var mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => null
        };
        if (mime is null)
        {
            return new VisionResult(false, "", "仅支持 PNG/JPG/WEBP/BMP 本地图片格式。");
        }

        var bytes = await File.ReadAllBytesAsync(imagePath, ct);
        if (bytes.Length > 10 * 1024 * 1024)
        {
            return new VisionResult(false, "", "图片超过 10 MiB 上限，请先压缩后重试。");
        }

        var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        var contentParts = new object[]
        {
            new Dictionary<string, object> { ["type"] = "text", ["text"] = prompt },
            new Dictionary<string, object> { ["type"] = "image_url", ["image_url"] = new Dictionary<string, object> { ["url"] = dataUrl } }
        };

        var resp = await _client.ChatAsync(new ChatRequest(
            Model: modelId,
            Messages: new[] { new ChatMessage("user", contentParts) },
            Stream: false,
            Temperature: 0.2,
            MaxTokens: 1024), ct: ct);

        return resp.Success
            ? new VisionResult(true, resp.Content, null)
            : new VisionResult(false, "", resp.Message);
    }
}