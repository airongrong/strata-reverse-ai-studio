using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StrataWorkbench.Import;

public sealed class ExportedLine
{
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
}

public sealed class GhidraExportFunction
{
    [JsonPropertyName("schema")] public int Schema { get; set; }
    [JsonPropertyName("module")] public string Module { get; set; } = string.Empty;
    [JsonPropertyName("arch")] public string Arch { get; set; } = string.Empty;
    [JsonPropertyName("rva")] public string Rva { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
    [JsonPropertyName("lines")] public List<ExportedLine> Lines { get; set; } = new();
    [JsonPropertyName("calls")] public List<string> Calls { get; set; } = new();
}

public sealed record TextImportResult(
    string SourceTool,
    string Title,
    string Content,
    int LineCount,
    string ContentHash);

/// <summary>
/// Module 12: Import/ExportReader.cs - Imports Ghidra JSONL exports and read-only text reports/pseudocode
/// (IDA static exports, DIE, Dependencies, ImHex, dnSpyEx/Cecil, Android Studio/Androguard).
/// </summary>
public sealed class ExportReader
{
    public IReadOnlyList<GhidraExportFunction> ReadJsonl(string jsonlPath)
    {
        var results = new List<GhidraExportFunction>();
        foreach (var rawLine in File.ReadLines(jsonlPath, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            var item = JsonSerializer.Deserialize<GhidraExportFunction>(line);
            if (item is not null && item.Schema == 1 && !string.IsNullOrWhiteSpace(item.Rva))
            {
                results.Add(item);
            }
        }
        return results;
    }

    public TextImportResult ReadText(string textPath, string sourceTool = "ExternalStaticExport")
    {
        var content = File.ReadAllText(textPath, Encoding.UTF8);
        var lines = content.Replace("\r\n", "\n").Split('\n').Length;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        return new TextImportResult(sourceTool, Path.GetFileName(textPath), content, lines, hash);
    }
}