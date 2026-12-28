using StrataWorkbench.Models;

namespace StrataWorkbench.Core;

public sealed record CallGraphNode(
    string StableKey,
    string DisplayName,
    bool IsUnknownTarget,
    int Depth);

public sealed record CallGraphSubgraph(
    IReadOnlyList<CallGraphNode> Nodes,
    IReadOnlyList<EdgeRecord> Edges,
    bool HasCycles,
    bool TruncatedAtViewportLimit);

/// <summary>
/// Module 15: Core/CallGraph.cs - Call graph queries with cycle detection, indirect/unknown edge preservation,
/// and 100-node initial viewport capping.
/// </summary>
public sealed class CallGraph
{
    public const int DefaultViewportNodeCap = 100;
    private readonly ProjectStore _store;

    public CallGraph(ProjectStore store) => _store = store;

    public CallGraphSubgraph GetNeighbors(
        string rootStableKey,
        int maxDepth = 2,
        bool includeCallers = true,
        bool includeCallees = true,
        int maxNodes = DefaultViewportNodeCap)
    {
        var allEdges = _store.ListAllEdges();
        var functions = _store.ListFunctions(limit: 1000).ToDictionary(f => f.StableKey, f => f.OriginalName, StringComparer.Ordinal);

        var visited = new Dictionary<string, CallGraphNode>(StringComparer.Ordinal);
        var collectedEdges = new List<EdgeRecord>();
        var edgeSet = new HashSet<long>();
        var queue = new Queue<(string Key, int Depth)>();
        bool hasCycles = false;
        bool truncated = false;

        string ResolveName(string key, bool unknown) =>
            unknown ? "[未知间接目标]" : (functions.TryGetValue(key, out var name) ? name : key);

        visited[rootStableKey] = new CallGraphNode(rootStableKey, ResolveName(rootStableKey, false), false, 0);
        queue.Enqueue((rootStableKey, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth) continue;

            foreach (var edge in allEdges)
            {
                if (includeCallees && string.Equals(edge.SrcStableKey, current, StringComparison.Ordinal))
                {
                    if (edgeSet.Add(edge.Id)) collectedEdges.Add(edge);

                    var dstKey = edge.IsIndirectUnknown || string.IsNullOrEmpty(edge.DstStableKey)
                        ? $"unknown::{edge.Id}"
                        : edge.DstStableKey;
                    var isUnk = edge.IsIndirectUnknown || string.IsNullOrEmpty(edge.DstStableKey);

                    if (visited.ContainsKey(dstKey))
                    {
                        hasCycles = true;
                        continue;
                    }

                    if (visited.Count >= maxNodes)
                    {
                        truncated = true;
                        continue;
                    }

                    visited[dstKey] = new CallGraphNode(dstKey, ResolveName(dstKey, isUnk), isUnk, depth + 1);
                    if (!isUnk) queue.Enqueue((dstKey, depth + 1));
                }

                if (includeCallers && !edge.IsIndirectUnknown && string.Equals(edge.DstStableKey, current, StringComparison.Ordinal))
                {
                    if (edgeSet.Add(edge.Id)) collectedEdges.Add(edge);

                    if (visited.ContainsKey(edge.SrcStableKey))
                    {
                        hasCycles = true;
                        continue;
                    }

                    if (visited.Count >= maxNodes)
                    {
                        truncated = true;
                        continue;
                    }

                    visited[edge.SrcStableKey] = new CallGraphNode(edge.SrcStableKey, ResolveName(edge.SrcStableKey, false), false, depth + 1);
                    queue.Enqueue((edge.SrcStableKey, depth + 1));
                }
            }
        }

        return new CallGraphSubgraph(visited.Values.ToList(), collectedEdges, hasCycles, truncated);
    }

    public FunctionRecord? ResolveReference(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return null;

        return _store.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, artifact_id, stable_key, original_name, signature, source_ref
                FROM functions
                WHERE stable_key=$r OR original_name=$r
                ORDER BY id LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$r", reference.Trim());
            using var r = cmd.ExecuteReader();
            return r.Read()
                ? new FunctionRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5))
                : null;
        });
    }
}