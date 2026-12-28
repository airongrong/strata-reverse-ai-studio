using System.Diagnostics;
using System.Text;

namespace StrataWorkbench.Import;

public sealed record ToolRunRequest(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    int TimeoutSeconds = 120,
    int MaxOutputBytes = 4 * 1024 * 1024);

public sealed record ToolRunResult(
    bool Success,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    bool OutputTruncated);

/// <summary>
/// Module 09: Import/ToolRunner.cs - Runs third-party read-only parsers using fixed executable path + ArgumentList.
/// Strictly forbids shell execution, enforces timeouts and output byte caps, and cleans up process trees on exit/cancel.
/// </summary>
public sealed class ToolRunner
{
    public async Task<ToolRunResult> RunAsync(ToolRunRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.ExecutablePath))
            throw new ArgumentException("外部工具路径不能为空。", nameof(request));

        var psi = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
            psi.WorkingDirectory = request.WorkingDirectory;

        foreach (var arg in request.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return new ToolRunResult(false, -1, "", "无法启动外部只读解析进程。", false, false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 1, 1800)));

        bool truncated = false;
        var stdoutTask = ReadBoundedAsync(proc.StandardOutput, request.MaxOutputBytes, () => truncated = true, timeoutCts.Token);
        var stderrTask = ReadBoundedAsync(proc.StandardError, request.MaxOutputBytes / 2, () => truncated = true, timeoutCts.Token);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            TryKillTree(proc);
        }

        string stdout = "", stderr = "";
        try { stdout = await stdoutTask; } catch { }
        try { stderr = await stderrTask; } catch { }

        int exitCode = proc.HasExited ? proc.ExitCode : -1;
        return new ToolRunResult(!timedOut && exitCode == 0, exitCode, stdout, stderr, timedOut, truncated);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxBytes, Action onTruncate, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        int total = 0;
        while (true)
        {
            int n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (n == 0) break;
            if (total + n > maxBytes)
            {
                int remain = Math.Max(0, maxBytes - total);
                if (remain > 0) sb.Append(buffer, 0, remain);
                onTruncate();
                break;
            }
            sb.Append(buffer, 0, n);
            total += n;
        }
        return sb.ToString();
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}