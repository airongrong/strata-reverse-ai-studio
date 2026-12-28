using System.Collections.Concurrent;
using StrataWorkbench.Models;

namespace StrataWorkbench.Core;

/// <summary>
/// Module 07: Core/JobQueue.cs - Persistent SQLite job queue with checkpointing,
/// idempotent retry, single-concurrency gating, interactive priority, and linked cancellation.
/// </summary>
public sealed class JobQueue
{
    private readonly ProjectStore _store;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _activeTokens = new();

    public JobQueue(ProjectStore store, int maxConcurrency = 1)
    {
        _store = store;
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
    }

    /// <summary>
    /// Idempotent enqueue: if a non-cancelled job with the same step + inputHash already exists and is Completed,
    /// returns it without duplicating work; if Failed/Cancelled/Paused, resets to Pending for retry.
    /// </summary>
    public async Task<JobRecord> Enqueue(
        string step,
        string inputHash,
        int priority = 0,
        string? modelGroup = null,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await _store.WriteAsync((conn, tx) =>
        {
            using (var existing = conn.CreateCommand())
            {
                existing.Transaction = tx;
                existing.CommandText = """
                    SELECT id, step, input_hash, status, checkpoint, attempt, error_code, updated_at, priority, model_group
                    FROM jobs WHERE step=$step AND input_hash=$hash ORDER BY id DESC LIMIT 1;
                    """;
                existing.Parameters.AddWithValue("$step", step);
                existing.Parameters.AddWithValue("$hash", inputHash);
                using var r = existing.ExecuteReader();
                if (r.Read())
                {
                    var rec = ReadJob(r);
                    if (rec.Status is JobStatus.Completed or JobStatus.Pending or JobStatus.Running)
                    {
                        return rec;
                    }

                    r.Close();
                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE jobs SET status=$st, error_code=NULL, updated_at=$at, priority=$pri WHERE id=$id;";
                    upd.Parameters.AddWithValue("$st", JobStatus.Pending.ToString());
                    upd.Parameters.AddWithValue("$at", now.ToString("O"));
                    upd.Parameters.AddWithValue("$pri", Math.Max(rec.Priority, priority));
                    upd.Parameters.AddWithValue("$id", rec.Id);
                    upd.ExecuteNonQuery();
                    return rec with { Status = JobStatus.Pending, ErrorCode = null, UpdatedAt = now, Priority = Math.Max(rec.Priority, priority) };
                }
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO jobs(step, input_hash, status, checkpoint, attempt, error_code, updated_at, priority, model_group)
                VALUES($step, $hash, $st, '', 0, NULL, $at, $pri, $mg);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$step", step);
            ins.Parameters.AddWithValue("$hash", inputHash);
            ins.Parameters.AddWithValue("$st", JobStatus.Pending.ToString());
            ins.Parameters.AddWithValue("$at", now.ToString("O"));
            ins.Parameters.AddWithValue("$pri", priority);
            ins.Parameters.AddWithValue("$mg", (object?)modelGroup ?? DBNull.Value);
            var id = Convert.ToInt64(ins.ExecuteScalar());
            return new JobRecord(id, step, inputHash, JobStatus.Pending, "", 0, null, now, priority, modelGroup);
        }, ct);
    }

    public async Task<JobRecord> RunJobAsync(
        long jobId,
        Func<JobRecord, Func<string, Task>, CancellationToken, Task> executor,
        Func<bool>? canStartBackground = null,
        CancellationToken externalCt = default)
    {
        var job = GetJob(jobId) ?? throw new KeyNotFoundException($"任务 {jobId} 不存在。");
        if (job.Status == JobStatus.Completed)
            return job;

        if (job.Priority <= 0 && canStartBackground is not null && !canStartBackground())
        {
            return await UpdateJobStatusAsync(jobId, JobStatus.Paused, job.Checkpoint, job.Attempt, "RESOURCE_GUARD_PAUSED", externalCt);
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _activeTokens[jobId] = linkedCts;

        await _concurrencyGate.WaitAsync(linkedCts.Token);
        try
        {
            var attempt = job.Attempt + 1;
            job = await UpdateJobStatusAsync(jobId, JobStatus.Running, job.Checkpoint, attempt, null, linkedCts.Token);

            async Task SaveCheckpoint(string checkpoint)
            {
                job = await UpdateJobStatusAsync(jobId, JobStatus.Running, checkpoint, attempt, null, linkedCts.Token);
            }

            await executor(job, SaveCheckpoint, linkedCts.Token);
            return await UpdateJobStatusAsync(jobId, JobStatus.Completed, job.Checkpoint, attempt, null, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            return await UpdateJobStatusAsync(jobId, JobStatus.Cancelled, job.Checkpoint, job.Attempt + 1, "CANCELLED", CancellationToken.None);
        }
        catch (Exception ex)
        {
            return await UpdateJobStatusAsync(jobId, JobStatus.Failed, job.Checkpoint, job.Attempt + 1, ex.GetType().Name + ": " + ex.Message, CancellationToken.None);
        }
        finally
        {
            _activeTokens.TryRemove(jobId, out _);
            linkedCts.Dispose();
            _concurrencyGate.Release();
        }
    }

    /// <summary>
    /// Resumes interrupted (Running/Paused/Failed) jobs after restart without re-running Completed ones.
    /// </summary>
    public async Task<IReadOnlyList<JobRecord>> Resume(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await _store.WriteAsync((conn, tx) =>
        {
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE jobs SET status=$pending, updated_at=$at WHERE status IN ('Running', 'Paused');";
                upd.Parameters.AddWithValue("$pending", JobStatus.Pending.ToString());
                upd.Parameters.AddWithValue("$at", now.ToString("O"));
                upd.ExecuteNonQuery();
            }

            var list = new List<JobRecord>();
            using var sel = conn.CreateCommand();
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT id, step, input_hash, status, checkpoint, attempt, error_code, updated_at, priority, model_group
                FROM jobs WHERE status='Pending'
                ORDER BY priority DESC, COALESCE(model_group, ''), id ASC;
                """;
            using var r = sel.ExecuteReader();
            while (r.Read()) list.Add(ReadJob(r));
            return (IReadOnlyList<JobRecord>)list;
        }, ct);
    }

    public async Task<bool> Cancel(long jobId, CancellationToken ct = default)
    {
        if (_activeTokens.TryGetValue(jobId, out var cts))
        {
            cts.Cancel();
        }

        var job = GetJob(jobId);
        if (job is null || job.Status == JobStatus.Completed)
            return false;

        await UpdateJobStatusAsync(jobId, JobStatus.Cancelled, job.Checkpoint, job.Attempt, "CANCELLED_BY_USER", ct);
        return true;
    }

    public JobRecord? GetJob(long jobId) => _store.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, step, input_hash, status, checkpoint, attempt, error_code, updated_at, priority, model_group FROM jobs WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", jobId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadJob(r) : null;
    });

    public IReadOnlyList<JobRecord> ListJobs() => _store.Read(conn =>
    {
        var list = new List<JobRecord>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, step, input_hash, status, checkpoint, attempt, error_code, updated_at, priority, model_group FROM jobs ORDER BY priority DESC, id ASC;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadJob(r));
        return list;
    });

    private async Task<JobRecord> UpdateJobStatusAsync(
        long jobId,
        JobStatus status,
        string checkpoint,
        int attempt,
        string? errorCode,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return await _store.WriteAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE jobs SET status=$st, checkpoint=$cp, attempt=$att, error_code=$err, updated_at=$at WHERE id=$id;
                SELECT id, step, input_hash, status, checkpoint, attempt, error_code, updated_at, priority, model_group FROM jobs WHERE id=$id;
                """;
            cmd.Parameters.AddWithValue("$st", status.ToString());
            cmd.Parameters.AddWithValue("$cp", checkpoint);
            cmd.Parameters.AddWithValue("$att", attempt);
            cmd.Parameters.AddWithValue("$err", (object?)errorCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at", now.ToString("O"));
            cmd.Parameters.AddWithValue("$id", jobId);
            using var r = cmd.ExecuteReader();
            r.Read();
            return ReadJob(r);
        }, ct);
    }

    private static JobRecord ReadJob(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetString(1),
        r.GetString(2),
        Enum.Parse<JobStatus>(r.GetString(3)),
        r.GetString(4),
        r.GetInt32(5),
        r.IsDBNull(6) ? null : r.GetString(6),
        DateTimeOffset.Parse(r.GetString(7)),
        r.GetInt32(8),
        r.IsDBNull(9) ? null : r.GetString(9));
}
