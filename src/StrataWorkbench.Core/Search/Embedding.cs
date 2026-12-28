using System.Security.Cryptography;
using System.Text;
using StrataWorkbench.Core;

namespace StrataWorkbench.Search;

public sealed record FusedDocumentHit(
    long ChunkId,
    string Locator,
    string Title,
    string Text,
    double Score,
    string Source);

public interface IEmbeddingProvider
{
    Task<float[]?> TryEmbedAsync(string model, string text, CancellationToken ct = default);
}

/// <summary>
/// Module 17: Search/Embedding.cs - Local RAG document chunking, optional embedding cache by (chunk_id, model, dimension),
/// Reciprocal Rank Fusion 1/(60+rank) (top 20 lexical + top 20 semantic -> deduped top 6), and automatic FTS5 fallback.
/// </summary>
public sealed class EmbeddingService
{
    private readonly ProjectStore _store;
    private readonly SearchIndex _index;
    private readonly IEmbeddingProvider? _provider;

    public EmbeddingService(ProjectStore store, SearchIndex index, IEmbeddingProvider? provider = null)
    {
        _store = store;
        _index = index;
        _provider = provider;
    }

    public async Task<long> ImportDocumentAsync(string scope, string title, string body, int chunkSize = 800, CancellationToken ct = default)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        var docId = await _store.WriteAsync((conn, tx) =>
        {
            using (var chk = conn.CreateCommand())
            {
                chk.Transaction = tx;
                chk.CommandText = "SELECT id FROM docs WHERE scope=$sc AND hash=$h;";
                chk.Parameters.AddWithValue("$sc", scope);
                chk.Parameters.AddWithValue("$h", hash);
                var existing = chk.ExecuteScalar();
                if (existing is long id) return id;
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO docs(scope, hash, title, body) VALUES($sc, $h, $t, $b); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$sc", scope);
            ins.Parameters.AddWithValue("$h", hash);
            ins.Parameters.AddWithValue("$t", title);
            ins.Parameters.AddWithValue("$b", body);
            return Convert.ToInt64(ins.ExecuteScalar());
        }, ct);

        var lines = body.Split('\n');
        var buf = new StringBuilder();
        int startLine = 1;
        int currentLine = 1;
        var createdChunks = new List<(long ChunkId, string Locator, string Text)>();

        foreach (var line in lines)
        {
            if (buf.Length + line.Length > chunkSize && buf.Length > 0)
            {
                var locator = $"{title}:L{startLine}-L{currentLine - 1}";
                var cid = await InsertChunkAsync(docId, locator, buf.ToString(), ct);
                createdChunks.Add((cid, locator, buf.ToString()));
                buf.Clear();
                startLine = currentLine;
            }
            buf.AppendLine(line);
            currentLine++;
        }

        if (buf.Length > 0)
        {
            var locator = $"{title}:L{startLine}-L{currentLine - 1}";
            var cid = await InsertChunkAsync(docId, locator, buf.ToString(), ct);
            createdChunks.Add((cid, locator, buf.ToString()));
        }

        foreach (var c in createdChunks)
        {
            await _index.Upsert("doc_chunk", c.ChunkId, 1, title, c.Text, ct);
        }

        return docId;
    }

    private async Task<long> InsertChunkAsync(long docId, string locator, string text, CancellationToken ct)
    {
        return await _store.WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO chunks(doc_id, locator, text) VALUES($did, $loc, $txt); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$did", docId);
            cmd.Parameters.AddWithValue("$loc", locator);
            cmd.Parameters.AddWithValue("$txt", text);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }, ct);
    }

    public async Task<float[]?> EmbedAsync(long chunkId, string model, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model) || _provider is null)
            return null;

        var cached = _store.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT embedding FROM vectors WHERE chunk_id=$cid AND model=$m LIMIT 1;";
            cmd.Parameters.AddWithValue("$cid", chunkId);
            cmd.Parameters.AddWithValue("$m", model);
            var blob = cmd.ExecuteScalar() as byte[];
            return blob is null ? null : BytesToFloats(blob);
        });

        if (cached is not null)
            return cached;

        var vec = await _provider.TryEmbedAsync(model, text, ct);
        if (vec is null || vec.Length == 0)
            return null;

        await _store.WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO vectors(chunk_id, model, dimension, embedding) VALUES($cid, $m, $dim, $blob);";
            cmd.Parameters.AddWithValue("$cid", chunkId);
            cmd.Parameters.AddWithValue("$m", model);
            cmd.Parameters.AddWithValue("$dim", vec.Length);
            cmd.Parameters.AddWithValue("$blob", FloatsToBytes(vec));
            cmd.ExecuteNonQuery();
            return 0;
        }, ct);

        return vec;
    }

    public async Task<IReadOnlyList<FusedDocumentHit>> Fuse(
        string query,
        string? embeddingModel = null,
        int topK = 6,
        CancellationToken ct = default)
    {
        var lexical = _index.Search(query, entityTypeFilter: "doc_chunk", limit: 20);
        var scores = new Dictionary<long, (double Score, string Source)>();

        for (int i = 0; i < lexical.Count; i++)
        {
            var rrf = 1.0 / (60.0 + (i + 1));
            scores[lexical[i].EntityId] = (rrf, "lexical");
        }

        if (!string.IsNullOrWhiteSpace(embeddingModel) && _provider is not null)
        {
            var qVec = await _provider.TryEmbedAsync(embeddingModel, query, ct);
            if (qVec is not null && qVec.Length > 0)
            {
                var semanticCandidates = _store.Read(conn =>
                {
                    var list = new List<(long ChunkId, float[] Vec)>();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT chunk_id, embedding FROM vectors WHERE model=$m AND dimension=$d;";
                    cmd.Parameters.AddWithValue("$m", embeddingModel);
                    cmd.Parameters.AddWithValue("$d", qVec.Length);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        list.Add((r.GetInt64(0), BytesToFloats((byte[])r[1])));
                    }
                    return list;
                });

                var rankedSemantic = semanticCandidates
                    .Select(c => (c.ChunkId, Sim: CosineSimilarity(qVec, c.Vec)))
                    .OrderByDescending(x => x.Sim)
                    .Take(20)
                    .ToList();

                for (int i = 0; i < rankedSemantic.Count; i++)
                {
                    var rrf = 1.0 / (60.0 + (i + 1));
                    var cid = rankedSemantic[i].ChunkId;
                    if (scores.TryGetValue(cid, out var cur))
                        scores[cid] = (cur.Score + rrf, "hybrid");
                    else
                        scores[cid] = (rrf, "semantic");
                }
            }
        }

        var topIds = scores
            .OrderByDescending(kv => kv.Value.Score)
            .Take(Math.Clamp(topK, 1, 6))
            .ToList();

        var results = new List<FusedDocumentHit>();
        foreach (var (chunkId, meta) in topIds)
        {
            var row = _store.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT c.locator, d.title, c.text
                    FROM chunks c INNER JOIN docs d ON c.doc_id = d.id
                    WHERE c.id = $cid;
                    """;
                cmd.Parameters.AddWithValue("$cid", chunkId);
                using var r = cmd.ExecuteReader();
                return r.Read() ? (r.GetString(0), r.GetString(1), r.GetString(2)) : ((string, string, string)?)null;
            });

            if (row.HasValue)
            {
                results.Add(new FusedDocumentHit(chunkId, row.Value.Item1, row.Value.Item2, row.Value.Item3, meta.Score, meta.Source));
            }
        }

        return results;
    }

    public static double CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        var denom = Math.Sqrt(na) * Math.Sqrt(nb);
        return denom == 0 ? 0 : dot / denom;
    }

    private static byte[] FloatsToBytes(float[] arr)
    {
        var bytes = new byte[arr.Length * sizeof(float)];
        Buffer.BlockCopy(arr, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] BytesToFloats(byte[] bytes)
    {
        var arr = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, arr, 0, bytes.Length);
        return arr;
    }
}