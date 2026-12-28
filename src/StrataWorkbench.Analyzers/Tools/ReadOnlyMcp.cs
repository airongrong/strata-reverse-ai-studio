using System.Text.Encodings.Web;
using System.Text.Json;
using StrataWorkbench.Core;
using StrataWorkbench.Search;

namespace StrataWorkbench.Tools;

/// <summary>
/// Module 23: Tools/ReadOnlyMcp.cs - Optional local read-only MCP JSON-RPC 2.0 stdio server & in-process query service.
/// Strictly exposes ONLY 6 read-only tools: list_functions, get_function, get_callers, get_callees, get_types, search_notes.
/// Enforces single-project binding, project-local IDs, pagination caps, and rejects cross-project access, paths, SQL, commands, and writes.
/// </summary>
public sealed class ReadOnlyMcpServer
{
    public static readonly IReadOnlySet<string> AllowedTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "list_functions",
        "get_function",
        "get_callers",
        "get_callees",
        "get_types",
        "search_notes"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly ProjectStore _store;
    private readonly CallGraph _callGraph;
    private readonly SearchIndex _search;

    public ReadOnlyMcpServer(ProjectStore store)
    {
        _store = store;
        _callGraph = new CallGraph(store);
        _search = new SearchIndex(store);
    }

    public async Task ServeStdio(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var responseJson = HandleJsonRpc(line);
            await output.WriteLineAsync(responseJson);
            await output.FlushAsync(ct);
        }
    }

    public string HandleJsonRpc(string requestJson)
    {
        JsonElement idEl = default;
        bool hasId = false;
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var foundId)) { idEl = foundId.Clone(); hasId = true; }

            var method = root.TryGetProperty("method", out var mProp) ? mProp.GetString() : null;
            if (method == "tools/list")
            {
                var tools = AllowedTools.Select(t => new { name = t, readOnly = true }).ToArray();
                return SerializeResult(hasId ? idEl : null, new { tools });
            }

            if (method != "tools/call")
            {
                return SerializeError(hasId ? idEl : null, -32601, $"不支持的 MCP 方法：{method}（仅支持只读 tools/list 与 tools/call）。");
            }

            var @params = root.GetProperty("params");
            var toolName = @params.GetProperty("name").GetString() ?? "";
            if (!AllowedTools.Contains(toolName))
            {
                return SerializeError(hasId ? idEl : null, -32602, $"拒绝未授权工具调用：{toolName}。仅开放 6 个只读查询工具。");
            }

            var args = @params.TryGetProperty("arguments", out var aProp) && aProp.ValueKind == JsonValueKind.Object
                ? aProp
                : default;

            // Reject cross-project access if caller supplies a mismatched project_id
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("project_id", out var pidProp) && pidProp.ValueKind == JsonValueKind.String)
            {
                var reqPid = pidProp.GetString();
                if (!string.Equals(reqPid, _store.ProjectId, StringComparison.Ordinal))
                {
                    return SerializeError(hasId ? idEl : null, -32003, $"拒绝跨项目访问：当前会话仅绑定项目 {_store.ProjectId}。");
                }
            }

            // Reject arbitrary path / sql / command parameters
            if (args.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in args.EnumerateObject())
                {
                    if (prop.Name is "path" or "file_path" or "sql" or "command" or "cmd")
                    {
                        return SerializeError(hasId ? idEl : null, -32602, $"安全策略拒绝参数：{prop.Name}。");
                    }
                }
            }

            object result = toolName switch
            {
                "list_functions" => ExecListFunctions(args),
                "get_function" => ExecGetFunction(args),
                "get_callers" => ExecGetNeighbors(args, callers: true),
                "get_callees" => ExecGetNeighbors(args, callers: false),
                "get_types" => ExecGetTypes(args),
                "search_notes" => ExecSearchNotes(args),
                _ => throw new InvalidOperationException("Unreachable")
            };

            return SerializeResult(hasId ? idEl : null, result);
        }
        catch (Exception ex)
        {
            return SerializeError(hasId ? idEl : null, -32603, ex.Message);
        }
    }

    private object ExecListFunctions(JsonElement args)
    {
        int offset = GetInt(args, "offset", 0, 0, 10000);
        int limit = GetInt(args, "limit", 50, 1, 100);
        return new { project_id = _store.ProjectId, items = _store.ListFunctions(offset: offset, limit: limit) };
    }

    private object ExecGetFunction(JsonElement args)
    {
        long id = GetLong(args, "function_id");
        var fn = _store.GetFunction(id) ?? throw new KeyNotFoundException($"项目内未找到函数 ID={id}。");
        return new { function = fn, fragments = _store.GetFragments(id), notes = _store.GetNotes(id) };
    }

    private object ExecGetNeighbors(JsonElement args, bool callers)
    {
        long id = GetLong(args, "function_id");
        var fn = _store.GetFunction(id) ?? throw new KeyNotFoundException($"项目内未找到函数 ID={id}。");
        int depth = GetInt(args, "depth", 1, 1, 3);
        var sub = _callGraph.GetNeighbors(fn.StableKey, maxDepth: depth, includeCallers: callers, includeCallees: !callers, maxNodes: 50);
        return new { root = fn.StableKey, nodes = sub.Nodes, edges = sub.Edges, has_cycles = sub.HasCycles };
    }

    private object ExecGetTypes(JsonElement args)
    {
        int limit = GetInt(args, "limit", 50, 1, 100);
        var fns = _store.ListFunctions(limit: 500);
        var types = fns.Select(f => f.Signature).Distinct().Take(limit).ToList();
        return new { project_id = _store.ProjectId, types };
    }

    private object ExecSearchNotes(JsonElement args)
    {
        string query = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
        int limit = GetInt(args, "limit", 20, 1, 50);
        var hits = _search.Search(query, entityTypeFilter: "note", limit: limit);
        return new { project_id = _store.ProjectId, hits };
    }

    private static int GetInt(JsonElement args, string name, int def, int min, int max) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var p) && p.TryGetInt32(out var v)
            ? Math.Clamp(v, min, max) : def;

    private static long GetLong(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var p) && p.TryGetInt64(out var v)
            ? v : throw new ArgumentException($"缺少必需的整数参数：{name}");

    private static string SerializeResult(object? id, object result) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOpts);

    private static string SerializeError(object? id, int code, string message) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOpts);
}