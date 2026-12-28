using System.Text;
using System.Text.RegularExpressions;
using StrataWorkbench.Core;

namespace StrataWorkbench.Search;

public sealed record SearchHit(
    string EntityType,
    long EntityId,
    int ArtifactVersion,
    string Title,
    string Snippet,
    double Rank);

/// <summary>
/// Module 16: Search/Index.cs - SQLite FTS5 lexical search with identifier splitting (camelCase/snake_case)
/// and CJK bigram/trigram tokenization, with strict project and artifact-version isolation.
/// </summary>
public sealed class SearchIndex
{
    private static readonly Regex IdentifierSplitRegex = new(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|[_\-\.\:/\\\(\)\[\],;]+", RegexOptions.Compiled);
    private readonly ProjectStore _store;

    public SearchIndex(ProjectStore store) => _store = store;

    public static string TokenizeForFts(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var tokens = new List<string>();
        foreach (var raw in input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = raw.Trim();
            if (clean.Length > 0) tokens.Add(clean.ToLowerInvariant());

            foreach (var part in IdentifierSplitRegex.Split(clean))
            {
                var p = part.Trim().ToLowerInvariant();
                if (p.Length >= 2) tokens.Add(p);
            }

            var cjkRun = new StringBuilder();
            foreach (var ch in clean)
            {
                if (IsCjk(ch))
                {
                    cjkRun.Append(ch);
                }
                else if (cjkRun.Length > 0)
                {
                    EmitCjkNgrams(cjkRun.ToString(), tokens);
                    cjkRun.Clear();
                }
            }
            if (cjkRun.Length > 0)
            {
                EmitCjkNgrams(cjkRun.ToString(), tokens);
            }
        }

        return string.Join(' ', tokens.Distinct(StringComparer.Ordinal));
    }

    private static void EmitCjkNgrams(string run, List<string> tokens)
    {
        if (run.Length == 1)
        {
            tokens.Add(run);
            return;
        }
        for (int i = 0; i < run.Length - 1; i++)
        {
            tokens.Add(run.Substring(i, 2));
            if (i < run.Length - 2)
                tokens.Add(run.Substring(i, 3));
        }
    }

    private static bool IsCjk(char ch) =>
        (ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF');

    public async Task Upsert(
        string entityType,
        long entityId,
        int artifactVersion,
        string title,
        string body,
        CancellationToken ct = default)
    {
        var tokenized = TokenizeForFts(title + " " + body);
        await _store.WriteAsync((conn, tx) =>
        {
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM search_fts WHERE entity_type=$et AND entity_id=$eid AND artifact_version=$ver;";
                del.Parameters.AddWithValue("$et", entityType);
                del.Parameters.AddWithValue("$eid", entityId);
                del.Parameters.AddWithValue("$ver", artifactVersion);
                del.ExecuteNonQuery();
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO search_fts(entity_type, entity_id, artifact_version, title, tokens, raw_text)
                VALUES($et, $eid, $ver, $title, $tok, $raw);
                """;
            ins.Parameters.AddWithValue("$et", entityType);
            ins.Parameters.AddWithValue("$eid", entityId);
            ins.Parameters.AddWithValue("$ver", artifactVersion);
            ins.Parameters.AddWithValue("$title", title);
            ins.Parameters.AddWithValue("$tok", tokenized);
            ins.Parameters.AddWithValue("$raw", body);
            ins.ExecuteNonQuery();
            return 0;
        }, ct);
    }

    public IReadOnlyList<SearchHit> Search(
        string query,
        string? entityTypeFilter = null,
        int? artifactVersionFilter = null,
        int limit = 20)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<SearchHit>();

        var queryTokens = TokenizeForFts(query)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => "\"" + t.Replace("\"", "") + "\"")
            .Take(12)
            .ToArray();

        if (queryTokens.Length == 0)
            return Array.Empty<SearchHit>();

        var ftsExpr = string.Join(" OR ", queryTokens);

        return _store.Read(conn =>
        {
            var results = new List<SearchHit>();
            using var cmd = conn.CreateCommand();
            var sql = new StringBuilder("""
                SELECT entity_type, entity_id, artifact_version, title,
                       snippet(search_fts, 5, '[', ']', '...', 16), bm25(search_fts)
                FROM search_fts
                WHERE search_fts MATCH $q
                """);
            if (!string.IsNullOrWhiteSpace(entityTypeFilter))
                sql.Append(" AND entity_type = $et");
            if (artifactVersionFilter.HasValue)
                sql.Append(" AND artifact_version = $ver");
            sql.Append(" ORDER BY bm25(search_fts) LIMIT $lim;");

            cmd.CommandText = sql.ToString();
            cmd.Parameters.AddWithValue("$q", ftsExpr);
            if (!string.IsNullOrWhiteSpace(entityTypeFilter))
                cmd.Parameters.AddWithValue("$et", entityTypeFilter);
            if (artifactVersionFilter.HasValue)
                cmd.Parameters.AddWithValue("$ver", artifactVersionFilter.Value);
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 100));

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                results.Add(new SearchHit(
                    r.GetString(0),
                    r.GetInt64(1),
                    r.GetInt32(2),
                    r.GetString(3),
                    r.GetString(4),
                    r.GetDouble(5)));
            }
            return results;
        });
    }
}