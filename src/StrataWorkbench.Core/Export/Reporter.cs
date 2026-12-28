using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrataWorkbench.Core;
using StrataWorkbench.Host;
using StrataWorkbench.Models;

namespace StrataWorkbench.Export;

public enum ExportFormat
{
    Markdown,
    Html,
    Json,
    Pdf
}

public sealed record ExportOptions(
    ExportFormat Format,
    bool HideAbsolutePaths = true,
    IReadOnlyList<string>? SecretsToRedact = null);

public sealed record ExportPreviewResult(
    ExportFormat Format,
    string TextPreview,
    int FunctionCount,
    int NoteCount,
    int EdgeCount);

/// <summary>
/// Module 31: Export/Reporter.cs - Exports UTF-8 Markdown, offline self-contained HTML,
/// JSON, and printable PDF 1.4. Redacts secrets, hides absolute paths, and refuses to overwrite originals.
/// </summary>
public sealed class Reporter
{
    private static readonly Regex WindowsAbsPathRegex = new(@"[A-Za-z]:\\[^\s""'<>|]+", RegexOptions.Compiled);
    private static readonly Regex UnixAbsPathRegex = new(@"/(?:home|Users|workspace|mnt|var|tmp|opt|etc)/[^\s""'<>|]+", RegexOptions.Compiled);

    private readonly ProjectStore _store;

    public Reporter(ProjectStore store) => _store = store;

    public ExportPreviewResult Preview(ExportOptions options)
    {
        var model = BuildReportData(options);
        var text = options.Format switch
        {
            ExportFormat.Markdown => RenderMarkdown(model),
            ExportFormat.Html => RenderOfflineHtml(model),
            ExportFormat.Json => RenderJson(model),
            ExportFormat.Pdf => RenderMarkdown(model),
            _ => throw new ArgumentOutOfRangeException(nameof(options))
        };

        return new ExportPreviewResult(options.Format, text, model.Functions.Count, model.Notes.Count, model.Edges.Count);
    }

    public string Export(string outputPath, ExportOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var fullOut = Path.GetFullPath(outputPath);

        var artifacts = _store.ListArtifacts();
        foreach (var art in artifacts)
        {
            var candidate = Path.GetFullPath(Path.Combine(_store.ProjectDirectory, art.RelativePath));
            if (string.Equals(candidate, fullOut, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"拒绝覆盖原始分析文件：{Path.GetFileName(art.RelativePath)}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        var model = BuildReportData(options);

        switch (options.Format)
        {
            case ExportFormat.Markdown:
                File.WriteAllText(fullOut, RenderMarkdown(model), new UTF8Encoding(false));
                break;
            case ExportFormat.Html:
                File.WriteAllText(fullOut, RenderOfflineHtml(model), new UTF8Encoding(false));
                break;
            case ExportFormat.Json:
                File.WriteAllText(fullOut, RenderJson(model), new UTF8Encoding(false));
                break;
            case ExportFormat.Pdf:
                File.WriteAllBytes(fullOut, RenderPdfBytes(RenderMarkdown(model)));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        return fullOut;
    }

    private ReportBundle BuildReportData(ExportOptions options)
    {
        var secrets = options.SecretsToRedact ?? Array.Empty<string>();
        string Clean(string s)
        {
            var r = SecretStore.Redact(s, secrets);
            if (options.HideAbsolutePaths)
            {
                r = WindowsAbsPathRegex.Replace(r, "<本地路径已隐藏>");
                r = UnixAbsPathRegex.Replace(r, "<本地路径已隐藏>");
            }
            return r;
        }

        var artifacts = _store.ListArtifacts().Select(a => a with { RelativePath = Clean(a.RelativePath) }).ToList();
        var functions = _store.ListFunctions(limit: 1000).Select(f => f with { SourceRef = Clean(f.SourceRef) }).ToList();
        var edges = _store.ListAllEdges().ToList();
        var notes = _store.GetNotes().Select(n => n with { Body = Clean(n.Body) }).ToList();
        var runs = _store.ListRuns().Select(r => r with { ResultJson = Clean(r.ResultJson) }).ToList();
        var metrics = _store.ListMetrics().ToList();

        return new ReportBundle(_store.ProjectId, DateTimeOffset.UtcNow, artifacts, functions, edges, notes, runs, metrics);
    }

    private static string RenderMarkdown(ReportBundle b)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Strata Reverse AI Studio 静态分析报告 — {b.ProjectId}");
        sb.AppendLine();
        sb.AppendLine($"- 导出时间 (UTC): {b.ExportedAt:O}");
        sb.AppendLine($"- 产物数量: {b.Artifacts.Count} | 函数数量: {b.Functions.Count} | 调用边: {b.Edges.Count} | 注释/裁决记录: {b.Notes.Count}");
        sb.AppendLine();

        sb.AppendLine("## 1. 产物与版本");
        sb.AppendLine("| ID | 类型 | 架构 | 相对路径 | 版本 | SHA-256 |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var a in b.Artifacts)
        {
            sb.AppendLine($"| {a.Id} | {a.Kind} | {a.Arch} | {a.RelativePath} | v{a.Version} | `{a.Sha256}` |");
        }
        sb.AppendLine();

        sb.AppendLine("## 2. 函数清单与结论/分歧/待办");
        foreach (var f in b.Functions)
        {
            sb.AppendLine($"### {f.OriginalName} (`{f.StableKey}`)");
            sb.AppendLine($"- 签名: `{f.Signature}`");
            var fNotes = b.Notes.Where(n => n.FunctionId == f.Id).ToList();
            if (fNotes.Count == 0)
            {
                sb.AppendLine("- 状态: 待分析/未知项");
            }
            else
            {
                foreach (var n in fNotes)
                {
                    sb.AppendLine($"- [{n.State} · rev {n.Revision}] {n.Body}");
                }
            }
            sb.AppendLine();
        }

        sb.AppendLine("## 3. 调用关系图摘要");
        foreach (var e in b.Edges.Take(200))
        {
            var dst = e.IsIndirectUnknown || string.IsNullOrEmpty(e.DstStableKey) ? "[未知间接目标]" : e.DstStableKey;
            sb.AppendLine($"- `{e.SrcStableKey}` -> `{dst}` ({e.Kind}, 证据: {e.EvidenceId}, 置信度: {e.Confidence:F2})");
        }
        sb.AppendLine();

        sb.AppendLine("## 4. 推理性能记录");
        if (b.Metrics.Count == 0)
        {
            sb.AppendLine("暂无实测推理性能记录。");
        }
        else
        {
            sb.AppendLine("| RunID | 冷启动 | TTFT(ms) | 总耗时(ms) | 输出Tokens | 端到端Tok/s | 字符/s | 峰值显存(MiB) | 峰值内存(MiB) |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (var m in b.Metrics)
            {
                var cold = m.Cold.HasValue ? (m.Cold.Value ? "是" : "否") : "未知";
                sb.AppendLine($"| {m.RunId} | {cold} | {(m.TtftMs?.ToString("F1") ?? "未知")} | {m.TotalMs:F1} | {(m.OutputTokens?.ToString() ?? "未知")} | {(m.TokensPerSec?.ToString("F2") ?? "未知")} | {(m.CharsPerSec?.ToString("F2") ?? "未知")} | {(m.GpuPeakMiB?.ToString("F1") ?? "未知")} | {(m.RamPeakMiB?.ToString("F1") ?? "未知")} |");
            }
        }

        return sb.ToString();
    }

    private static string RenderOfflineHtml(ReportBundle b)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline';\">");
        sb.AppendLine($"<title>Strata 分析报告 - {E(b.ProjectId)}</title>");
        sb.AppendLine("<style>body{font-family:'Segoe UI','Microsoft YaHei',sans-serif;max-width:1080px;margin:24px auto;padding:0 16px;color:#1f2937;background:#fff;line-height:1.6}table{border-collapse:collapse;width:100%;margin:12px 0}th,td{border:1px solid #d1d5db;padding:6px 8px;text-align:left;font-size:13px}th{background:#f3f4f6}code{background:#f3f4f6;padding:1px 4px;border-radius:3px}h1,h2,h3{color:#111827}</style>");
        sb.AppendLine("</head><body>");
        sb.AppendLine($"<h1>Strata Reverse AI Studio 离线分析报告 — {E(b.ProjectId)}</h1>");
        sb.AppendLine($"<p>导出时间 (UTC): {E(b.ExportedAt.ToString("O"))} | 产物: {b.Artifacts.Count} | 函数: {b.Functions.Count} | 调用边: {b.Edges.Count} | 注释记录: {b.Notes.Count}</p>");

        sb.AppendLine("<h2>产物列表</h2><table><thead><tr><th>ID</th><th>类型</th><th>架构</th><th>相对路径</th><th>版本</th><th>SHA-256</th></tr></thead><tbody>");
        foreach (var a in b.Artifacts)
        {
            sb.AppendLine($"<tr><td>{a.Id}</td><td>{E(a.Kind.ToString())}</td><td>{E(a.Arch)}</td><td>{E(a.RelativePath)}</td><td>v{a.Version}</td><td><code>{E(a.Sha256)}</code></td></tr>");
        }
        sb.AppendLine("</tbody></table>");

        sb.AppendLine("<h2>函数与结论</h2>");
        foreach (var f in b.Functions)
        {
            sb.AppendLine($"<h3>{E(f.OriginalName)} (<code>{E(f.StableKey)}</code>)</h3>");
            sb.AppendLine($"<p>签名: <code>{E(f.Signature)}</code></p><ul>");
            foreach (var n in b.Notes.Where(x => x.FunctionId == f.Id))
            {
                sb.AppendLine($"<li><strong>[{E(n.State.ToString())} · rev {n.Revision}]</strong> {E(n.Body)}</li>");
            }
            sb.AppendLine("</ul>");
        }

        sb.AppendLine("<h2>调用关系</h2><ul>");
        foreach (var e in b.Edges.Take(200))
        {
            var dst = e.IsIndirectUnknown || string.IsNullOrEmpty(e.DstStableKey) ? "[未知间接目标]" : e.DstStableKey;
            sb.AppendLine($"<li><code>{E(e.SrcStableKey)}</code> -&gt; <code>{E(dst)}</code> ({E(e.Kind)}, 证据: {E(e.EvidenceId)}, 置信度: {e.Confidence:F2})</li>");
        }
        sb.AppendLine("</ul></body></html>");
        return sb.ToString();
    }

    private static string RenderJson(ReportBundle b) =>
        JsonSerializer.Serialize(b, new JsonSerializerOptions { WriteIndented = true });

    public static byte[] RenderPdfBytes(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n')
            .SelectMany(l => WrapLine(ToPdfSafeAscii(l), 92))
            .ToList();

        const int linesPerPage = 48;
        var pages = new List<List<string>>();
        for (int i = 0; i < lines.Count; i += linesPerPage)
        {
            pages.Add(lines.Skip(i).Take(linesPerPage).ToList());
        }
        if (pages.Count == 0) pages.Add(new List<string> { "Strata Reverse AI Studio Report" });

        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            "",
            "3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n"
        };

        var kidRefs = new List<string>();
        int nextObjId = 4;
        foreach (var pageLines in pages)
        {
            int pageObjId = nextObjId++;
            int contentObjId = nextObjId++;
            kidRefs.Add($"{pageObjId} 0 R");

            var streamSb = new StringBuilder();
            streamSb.AppendLine("BT");
            streamSb.AppendLine("/F1 9 Tf");
            streamSb.AppendLine("42 780 Td");
            streamSb.AppendLine("14 TL");
            foreach (var ln in pageLines)
            {
                var esc = ln.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
                streamSb.AppendLine($"({esc}) Tj T*");
            }
            streamSb.AppendLine("ET");
            var streamData = streamSb.ToString();

            objects.Add($"{pageObjId} 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentObjId} 0 R >>\nendobj\n");
            objects.Add($"{contentObjId} 0 obj\n<< /Length {Encoding.ASCII.GetByteCount(streamData)} >>\nstream\n{streamData}endstream\nendobj\n");
        }

        objects[1] = $"2 0 obj\n<< /Type /Pages /Kids [ {string.Join(' ', kidRefs)} ] /Count {pages.Count} >>\nendobj\n";

        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));

        WriteAscii("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        foreach (var obj in objects)
        {
            offsets.Add(ms.Position);
            WriteAscii(obj);
        }

        var xrefStart = ms.Position;
        WriteAscii($"xref\n0 {offsets.Count}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i < offsets.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }

        WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");
        return ms.ToArray();
    }

    private static string ToPdfSafeAscii(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch >= 32 && ch <= 126) sb.Append(ch);
            else if (ch == '\t') sb.Append("  ");
            else sb.Append($"\\u{(int)ch:X4}");
        }
        return sb.ToString();
    }

    private static IEnumerable<string> WrapLine(string line, int width)
    {
        if (line.Length <= width)
        {
            yield return line;
            yield break;
        }
        for (int i = 0; i < line.Length; i += width)
        {
            yield return line.Substring(i, Math.Min(width, line.Length - i));
        }
    }

    private sealed record ReportBundle(
        string ProjectId,
        DateTimeOffset ExportedAt,
        IReadOnlyList<ArtifactRecord> Artifacts,
        IReadOnlyList<FunctionRecord> Functions,
        IReadOnlyList<EdgeRecord> Edges,
        IReadOnlyList<NoteRecord> Notes,
        IReadOnlyList<RunRecord> Runs,
        IReadOnlyList<MetricRecord> Metrics);
}