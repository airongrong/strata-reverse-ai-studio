using System.Globalization;
using Microsoft.Data.Sqlite;
using StrataWorkbench.Models;

namespace StrataWorkbench.Core;

/// <summary>
/// Module 06: Core/ProjectStore.cs - Isolated per-project SQLite database with single-write queue,
/// WAL mode, foreign keys, parameterized queries, and pre-migration snapshot backups.
/// </summary>
public sealed class ProjectStore : IAsyncDisposable, IDisposable
{
    public const int CurrentSchemaVersion = 1;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private SqliteConnection? _connection;

    public string ProjectDirectory { get; private set; } = string.Empty;
    public string DatabasePath { get; private set; } = string.Empty;
    public string ProjectId { get; private set; } = string.Empty;

    public static ProjectStore Open(string projectDirectory, string? projectId = null)
    {
        var store = new ProjectStore();
        store.OpenInternal(projectDirectory, projectId);
        return store;
    }

    private void OpenInternal(string projectDirectory, string? projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ProjectDirectory = Path.GetFullPath(projectDirectory);
        Directory.CreateDirectory(ProjectDirectory);
        DatabasePath = Path.Combine(ProjectDirectory, "project.db");
        ProjectId = string.IsNullOrWhiteSpace(projectId)
            ? new DirectoryInfo(ProjectDirectory).Name
            : projectId;

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true
        }.ToString();

        _connection = new SqliteConnection(connStr);
        _connection.Open();

        using (var pragma = _connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA synchronous=NORMAL;";
            pragma.ExecuteNonQuery();
        }

        Migrate();
    }

    public string Snapshot(string? reason = null)
    {
        EnsureOpen();
        var backupDir = Path.Combine(ProjectDirectory, "snapshots");
        Directory.CreateDirectory(backupDir);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var suffix = string.IsNullOrWhiteSpace(reason) ? "snapshot" : reason;
        var backupPath = Path.Combine(backupDir, $"project-{stamp}-{suffix}.db");

        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString());
        dest.Open();
        _connection!.BackupDatabase(dest);
        return backupPath;
    }

    public void Migrate()
    {
        EnsureOpen();
        int existingVersion = 0;
        using (var cmd = _connection!.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version;";
            var val = cmd.ExecuteScalar();
            if (val is long l) existingVersion = (int)l;
        }

        if (existingVersion >= CurrentSchemaVersion)
            return;

        if (existingVersion > 0 && File.Exists(DatabasePath))
        {
            Snapshot($"pre-migrate-v{existingVersion}-to-v{CurrentSchemaVersion}");
        }

        using var tx = _connection.BeginTransaction();
        using var ddl = _connection.CreateCommand();
        ddl.Transaction = tx;
        ddl.CommandText = """
            CREATE TABLE IF NOT EXISTS project_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS artifacts (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                sha256 TEXT NOT NULL,
                kind TEXT NOT NULL,
                arch TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                version INTEGER NOT NULL DEFAULT 1,
                tool_version TEXT NOT NULL DEFAULT '',
                imported_at TEXT NOT NULL,
                UNIQUE(sha256, relative_path, version)
            );

            CREATE TABLE IF NOT EXISTS functions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                artifact_id INTEGER NOT NULL,
                stable_key TEXT NOT NULL,
                original_name TEXT NOT NULL,
                signature TEXT NOT NULL,
                source_ref TEXT NOT NULL DEFAULT '',
                FOREIGN KEY(artifact_id) REFERENCES artifacts(id) ON DELETE CASCADE,
                UNIQUE(artifact_id, stable_key)
            );

            CREATE TABLE IF NOT EXISTS fragments (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                function_id INTEGER NOT NULL,
                kind TEXT NOT NULL,
                text TEXT NOT NULL,
                start_line INTEGER NOT NULL,
                end_line INTEGER NOT NULL,
                content_hash TEXT NOT NULL,
                FOREIGN KEY(function_id) REFERENCES functions(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS edges (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                src TEXT NOT NULL,
                dst TEXT,
                kind TEXT NOT NULL,
                evidence_id TEXT NOT NULL,
                confidence REAL NOT NULL,
                is_indirect_unknown INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS jobs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                step TEXT NOT NULL,
                input_hash TEXT NOT NULL,
                status TEXT NOT NULL,
                checkpoint TEXT NOT NULL DEFAULT '',
                attempt INTEGER NOT NULL DEFAULT 0,
                error_code TEXT,
                updated_at TEXT NOT NULL,
                priority INTEGER NOT NULL DEFAULT 0,
                model_group TEXT
            );

            CREATE TABLE IF NOT EXISTS runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                function_id INTEGER NOT NULL,
                requested_model TEXT NOT NULL,
                actual_model TEXT NOT NULL,
                prompt_version TEXT NOT NULL,
                params_json TEXT NOT NULL,
                context_hash TEXT NOT NULL,
                result_json TEXT NOT NULL,
                complete INTEGER NOT NULL DEFAULT 0,
                model_verified INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                FOREIGN KEY(function_id) REFERENCES functions(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS notes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                function_id INTEGER NOT NULL,
                run_id INTEGER,
                state TEXT NOT NULL,
                body TEXT NOT NULL,
                revision INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                FOREIGN KEY(function_id) REFERENCES functions(id) ON DELETE CASCADE,
                FOREIGN KEY(run_id) REFERENCES runs(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS docs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                scope TEXT NOT NULL,
                hash TEXT NOT NULL,
                title TEXT NOT NULL,
                body TEXT NOT NULL,
                UNIQUE(scope, hash)
            );

            CREATE TABLE IF NOT EXISTS chunks (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                doc_id INTEGER NOT NULL,
                locator TEXT NOT NULL,
                text TEXT NOT NULL,
                FOREIGN KEY(doc_id) REFERENCES docs(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS vectors (
                chunk_id INTEGER NOT NULL,
                model TEXT NOT NULL,
                dimension INTEGER NOT NULL,
                embedding BLOB NOT NULL,
                PRIMARY KEY(chunk_id, model, dimension),
                FOREIGN KEY(chunk_id) REFERENCES chunks(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS metrics (
                run_id INTEGER PRIMARY KEY,
                cold INTEGER,
                ttft_ms REAL,
                total_ms REAL NOT NULL,
                output_tokens INTEGER,
                tokens_sec REAL,
                chars_sec REAL,
                gpu_peak_mib REAL,
                ram_peak_mib REAL,
                FOREIGN KEY(run_id) REFERENCES runs(id) ON DELETE CASCADE
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS search_fts USING fts5(
                entity_type UNINDEXED,
                entity_id UNINDEXED,
                artifact_version UNINDEXED,
                title,
                tokens,
                raw_text
            );

            CREATE INDEX IF NOT EXISTS idx_functions_artifact ON functions(artifact_id);
            CREATE INDEX IF NOT EXISTS idx_fragments_function ON fragments(function_id);
            CREATE INDEX IF NOT EXISTS idx_edges_src ON edges(src);
            CREATE INDEX IF NOT EXISTS idx_edges_dst ON edges(dst);
            CREATE INDEX IF NOT EXISTS idx_runs_cache ON runs(function_id, context_hash, prompt_version, actual_model, complete, model_verified);
            CREATE INDEX IF NOT EXISTS idx_notes_function ON notes(function_id);
            CREATE INDEX IF NOT EXISTS idx_jobs_status ON jobs(status, priority DESC, id ASC);
            """;
        ddl.ExecuteNonQuery();

        using var setVer = _connection.CreateCommand();
        setVer.Transaction = tx;
        setVer.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
        setVer.ExecuteNonQuery();

        tx.Commit();
    }

    public async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> action, CancellationToken ct = default)
    {
        EnsureOpen();
        await _writeLock.WaitAsync(ct);
        try
        {
            using var tx = _connection!.BeginTransaction();
            var result = action(_connection, tx);
            tx.Commit();
            return result;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public T Read<T>(Func<SqliteConnection, T> action)
    {
        EnsureOpen();
        return action(_connection!);
    }

    public async Task<ArtifactRecord> UpsertArtifactAsync(
        string sha256,
        ArtifactKind kind,
        string arch,
        string relativePath,
        string toolVersion = "builtin-1.0",
        CancellationToken ct = default)
    {
        return await WriteAsync((conn, tx) =>
        {
            // Check exact SHA-256 + relative_path deduplication
            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT id, sha256, kind, arch, relative_path, version, tool_version, imported_at FROM artifacts WHERE sha256=$sha AND relative_path=$rel ORDER BY version DESC LIMIT 1;";
                check.Parameters.AddWithValue("$sha", sha256);
                check.Parameters.AddWithValue("$rel", relativePath);
                using var r = check.ExecuteReader();
                if (r.Read())
                {
                    return ReadArtifact(r);
                }
            }

            // If relative_path changed SHA-256, allocate a new version so old notes are not auto-applied
            int nextVersion = 1;
            using (var verCmd = conn.CreateCommand())
            {
                verCmd.Transaction = tx;
                verCmd.CommandText = "SELECT COALESCE(MAX(version), 0) + 1 FROM artifacts WHERE relative_path=$rel;";
                verCmd.Parameters.AddWithValue("$rel", relativePath);
                nextVersion = Convert.ToInt32(verCmd.ExecuteScalar());
            }

            var now = DateTimeOffset.UtcNow;
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO artifacts(sha256, kind, arch, relative_path, version, tool_version, imported_at)
                VALUES($sha, $kind, $arch, $rel, $ver, $tool, $at);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$sha", sha256);
            ins.Parameters.AddWithValue("$kind", kind.ToString());
            ins.Parameters.AddWithValue("$arch", arch);
            ins.Parameters.AddWithValue("$rel", relativePath);
            ins.Parameters.AddWithValue("$ver", nextVersion);
            ins.Parameters.AddWithValue("$tool", toolVersion);
            ins.Parameters.AddWithValue("$at", now.ToString("O"));
            var id = Convert.ToInt64(ins.ExecuteScalar());

            return new ArtifactRecord(id, sha256, kind, arch, relativePath, nextVersion, toolVersion, now);
        }, ct);
    }

    public async Task<FunctionRecord> UpsertFunctionAsync(
        long artifactId,
        string stableKey,
        string originalName,
        string signature,
        string sourceRef = "",
        CancellationToken ct = default)
    {
        return await WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO functions(artifact_id, stable_key, original_name, signature, source_ref)
                VALUES($aid, $key, $name, $sig, $ref)
                ON CONFLICT(artifact_id, stable_key) DO UPDATE SET
                    original_name = excluded.original_name,
                    signature = excluded.signature,
                    source_ref = excluded.source_ref;
                SELECT id FROM functions WHERE artifact_id=$aid AND stable_key=$key;
                """;
            cmd.Parameters.AddWithValue("$aid", artifactId);
            cmd.Parameters.AddWithValue("$key", stableKey);
            cmd.Parameters.AddWithValue("$name", originalName);
            cmd.Parameters.AddWithValue("$sig", signature);
            cmd.Parameters.AddWithValue("$ref", sourceRef);
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new FunctionRecord(id, artifactId, stableKey, originalName, signature, sourceRef);
        }, ct);
    }

    public async Task<FragmentRecord> AddFragmentAsync(
        long functionId,
        string kind,
        string text,
        int startLine,
        int endLine,
        string contentHash,
        CancellationToken ct = default)
    {
        return await WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO fragments(function_id, kind, text, start_line, end_line, content_hash)
                VALUES($fid, $kind, $text, $sl, $el, $hash);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$fid", functionId);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$text", text);
            cmd.Parameters.AddWithValue("$sl", startLine);
            cmd.Parameters.AddWithValue("$el", endLine);
            cmd.Parameters.AddWithValue("$hash", contentHash);
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new FragmentRecord(id, functionId, kind, text, startLine, endLine, contentHash);
        }, ct);
    }

    public async Task<EdgeRecord> AddEdgeAsync(
        string srcStableKey,
        string? dstStableKey,
        string kind,
        string evidenceId,
        double confidence,
        bool isIndirectUnknown = false,
        CancellationToken ct = default)
    {
        return await WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO edges(src, dst, kind, evidence_id, confidence, is_indirect_unknown)
                VALUES($src, $dst, $kind, $ev, $conf, $unk);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$src", srcStableKey);
            cmd.Parameters.AddWithValue("$dst", (object?)dstStableKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$ev", evidenceId);
            cmd.Parameters.AddWithValue("$conf", confidence);
            cmd.Parameters.AddWithValue("$unk", isIndirectUnknown ? 1 : 0);
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new EdgeRecord(id, srcStableKey, dstStableKey, kind, evidenceId, confidence, isIndirectUnknown);
        }, ct);
    }

    public async Task<RunRecord> InsertRunAsync(
        long functionId,
        string requestedModel,
        string actualModel,
        string promptVersion,
        string paramsJson,
        string contextHash,
        string resultJson,
        bool complete,
        bool modelVerified,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO runs(function_id, requested_model, actual_model, prompt_version, params_json, context_hash, result_json, complete, model_verified, created_at)
                VALUES($fid, $req, $act, $pv, $pj, $ch, $res, $comp, $ver, $at);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$fid", functionId);
            cmd.Parameters.AddWithValue("$req", requestedModel);
            cmd.Parameters.AddWithValue("$act", actualModel);
            cmd.Parameters.AddWithValue("$pv", promptVersion);
            cmd.Parameters.AddWithValue("$pj", paramsJson);
            cmd.Parameters.AddWithValue("$ch", contextHash);
            cmd.Parameters.AddWithValue("$res", resultJson);
            cmd.Parameters.AddWithValue("$comp", complete ? 1 : 0);
            cmd.Parameters.AddWithValue("$ver", modelVerified ? 1 : 0);
            cmd.Parameters.AddWithValue("$at", now.ToString("O"));
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new RunRecord(id, functionId, requestedModel, actualModel, promptVersion, paramsJson, contextHash, resultJson, complete, modelVerified, now);
        }, ct);
    }

    public RunRecord? FindCachedRun(long functionId, string contextHash, string promptVersion, string actualModel, string paramsJson)
    {
        return Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, function_id, requested_model, actual_model, prompt_version, params_json, context_hash, result_json, complete, model_verified, created_at
                FROM runs
                WHERE function_id=$fid AND context_hash=$ch AND prompt_version=$pv AND actual_model=$act AND params_json=$pj
                  AND complete=1 AND model_verified=1
                ORDER BY id DESC LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$fid", functionId);
            cmd.Parameters.AddWithValue("$ch", contextHash);
            cmd.Parameters.AddWithValue("$pv", promptVersion);
            cmd.Parameters.AddWithValue("$act", actualModel);
            cmd.Parameters.AddWithValue("$pj", paramsJson);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new RunRecord(
                r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
                r.GetInt32(8) == 1, r.GetInt32(9) == 1, DateTimeOffset.Parse(r.GetString(10)));
        });
    }

    public async Task<NoteRecord> SaveNoteAsync(
        long functionId,
        long? runId,
        NoteState state,
        string body,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await WriteAsync((conn, tx) =>
        {
            int nextRev = 1;
            using (var revCmd = conn.CreateCommand())
            {
                revCmd.Transaction = tx;
                revCmd.CommandText = "SELECT COALESCE(MAX(revision), 0) + 1 FROM notes WHERE function_id=$fid;";
                revCmd.Parameters.AddWithValue("$fid", functionId);
                nextRev = Convert.ToInt32(revCmd.ExecuteScalar());
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO notes(function_id, run_id, state, body, revision, created_at)
                VALUES($fid, $rid, $state, $body, $rev, $at);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$fid", functionId);
            cmd.Parameters.AddWithValue("$rid", (object?)runId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$body", body);
            cmd.Parameters.AddWithValue("$rev", nextRev);
            cmd.Parameters.AddWithValue("$at", now.ToString("O"));
            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new NoteRecord(id, functionId, runId, state, body, nextRev, now);
        }, ct);
    }

    public async Task RecordMetricAsync(MetricRecord metric, CancellationToken ct = default)
    {
        await WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO metrics(run_id, cold, ttft_ms, total_ms, output_tokens, tokens_sec, chars_sec, gpu_peak_mib, ram_peak_mib)
                VALUES($rid, $cold, $ttft, $tot, $tok, $tps, $cps, $gpu, $ram);
                """;
            cmd.Parameters.AddWithValue("$rid", metric.RunId);
            cmd.Parameters.AddWithValue("$cold", metric.Cold.HasValue ? (metric.Cold.Value ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$ttft", (object?)metric.TtftMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tot", metric.TotalMs);
            cmd.Parameters.AddWithValue("$tok", (object?)metric.OutputTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tps", (object?)metric.TokensPerSec ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cps", (object?)metric.CharsPerSec ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$gpu", (object?)metric.GpuPeakMiB ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ram", (object?)metric.RamPeakMiB ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            return 0;
        }, ct);
    }

    public IReadOnlyList<ArtifactRecord> ListArtifacts() => Read(conn =>
    {
        var list = new List<ArtifactRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, sha256, kind, arch, relative_path, version, tool_version, imported_at FROM artifacts ORDER BY id;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadArtifact(r));
        return list;
    });

    public IReadOnlyList<FunctionRecord> ListFunctions(long? artifactId = null, int offset = 0, int limit = 200) => Read(conn =>
    {
        var list = new List<FunctionRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = artifactId.HasValue
            ? "SELECT id, artifact_id, stable_key, original_name, signature, source_ref FROM functions WHERE artifact_id=$aid ORDER BY id LIMIT $lim OFFSET $off;"
            : "SELECT id, artifact_id, stable_key, original_name, signature, source_ref FROM functions ORDER BY id LIMIT $lim OFFSET $off;";
        if (artifactId.HasValue) cmd.Parameters.AddWithValue("$aid", artifactId.Value);
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 1000));
        cmd.Parameters.AddWithValue("$off", Math.Max(0, offset));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new FunctionRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)));
        }
        return list;
    });

    public FunctionRecord? GetFunction(long functionId) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, artifact_id, stable_key, original_name, signature, source_ref FROM functions WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", functionId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new FunctionRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5)) : null;
    });

    public IReadOnlyList<FragmentRecord> GetFragments(long functionId) => Read(conn =>
    {
        var list = new List<FragmentRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, function_id, kind, text, start_line, end_line, content_hash FROM fragments WHERE function_id=$fid ORDER BY start_line, id;";
        cmd.Parameters.AddWithValue("$fid", functionId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new FragmentRecord(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6)));
        }
        return list;
    });

    public IReadOnlyList<NoteRecord> GetNotes(long? functionId = null) => Read(conn =>
    {
        var list = new List<NoteRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = functionId.HasValue
            ? "SELECT id, function_id, run_id, state, body, revision, created_at FROM notes WHERE function_id=$fid ORDER BY revision DESC;"
            : "SELECT id, function_id, run_id, state, body, revision, created_at FROM notes ORDER BY id DESC;";
        if (functionId.HasValue) cmd.Parameters.AddWithValue("$fid", functionId.Value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new NoteRecord(
                r.GetInt64(0),
                r.GetInt64(1),
                r.IsDBNull(2) ? null : r.GetInt64(2),
                Enum.Parse<NoteState>(r.GetString(3)),
                r.GetString(4),
                r.GetInt32(5),
                DateTimeOffset.Parse(r.GetString(6))));
        }
        return list;
    });

    public IReadOnlyList<EdgeRecord> ListAllEdges() => Read(conn =>
    {
        var list = new List<EdgeRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, src, dst, kind, evidence_id, confidence, is_indirect_unknown FROM edges ORDER BY id;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new EdgeRecord(
                r.GetInt64(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetDouble(5),
                r.GetInt32(6) == 1));
        }
        return list;
    });

    public IReadOnlyList<RunRecord> ListRuns(long? functionId = null) => Read(conn =>
    {
        var list = new List<RunRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = functionId.HasValue
            ? "SELECT id, function_id, requested_model, actual_model, prompt_version, params_json, context_hash, result_json, complete, model_verified, created_at FROM runs WHERE function_id=$fid ORDER BY id DESC;"
            : "SELECT id, function_id, requested_model, actual_model, prompt_version, params_json, context_hash, result_json, complete, model_verified, created_at FROM runs ORDER BY id DESC;";
        if (functionId.HasValue) cmd.Parameters.AddWithValue("$fid", functionId.Value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new RunRecord(
                r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
                r.GetInt32(8) == 1, r.GetInt32(9) == 1, DateTimeOffset.Parse(r.GetString(10))));
        }
        return list;
    });

    public IReadOnlyList<MetricRecord> ListMetrics() => Read(conn =>
    {
        var list = new List<MetricRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT run_id, cold, ttft_ms, total_ms, output_tokens, tokens_sec, chars_sec, gpu_peak_mib, ram_peak_mib FROM metrics ORDER BY run_id;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new MetricRecord(
                r.GetInt64(0),
                r.IsDBNull(1) ? null : r.GetInt32(1) == 1,
                r.IsDBNull(2) ? null : r.GetDouble(2),
                r.GetDouble(3),
                r.IsDBNull(4) ? null : r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetDouble(5),
                r.IsDBNull(6) ? null : r.GetDouble(6),
                r.IsDBNull(7) ? null : r.GetDouble(7),
                r.IsDBNull(8) ? null : r.GetDouble(8)));
        }
        return list;
    });

    private static ArtifactRecord ReadArtifact(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetString(1),
        Enum.Parse<ArtifactKind>(r.GetString(2)),
        r.GetString(3),
        r.GetString(4),
        r.GetInt32(5),
        r.GetString(6),
        DateTimeOffset.Parse(r.GetString(7)));

    private void EnsureOpen()
    {
        if (_connection is null)
            throw new InvalidOperationException("ProjectStore 尚未打开。");
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
        _writeLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
