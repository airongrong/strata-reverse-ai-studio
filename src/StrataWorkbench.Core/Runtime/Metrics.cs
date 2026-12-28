using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using StrataWorkbench.Models;

namespace StrataWorkbench.Runtime;

public sealed record ResourceSample(
    DateTimeOffset SampledAt,
    double? SystemRamTotalMiB,
    double? SystemRamAvailableMiB,
    double? GpuTotalMiB,
    double? GpuUsedMiB,
    double? GpuFreeMiB,
    double? GpuUtilizationPercent,
    string GpuScopeNote)
{
    public string RamDisplay => SystemRamAvailableMiB.HasValue && SystemRamTotalMiB.HasValue
        ? $"可用 {SystemRamAvailableMiB.Value / 1024.0:F2} / {SystemRamTotalMiB.Value / 1024.0:F2} GiB"
        : "未知";

    public string VramDisplay => GpuFreeMiB.HasValue && GpuTotalMiB.HasValue
        ? $"剩余 {GpuFreeMiB.Value / 1024.0:F2} / {GpuTotalMiB.Value / 1024.0:F2} GiB（{GpuScopeNote}）"
        : "未知";
}

/// <summary>
/// Module 29: Runtime/Metrics.cs - Real host RAM and whole-card GPU/VRAM sampling (nvidia-smi)
/// plus hysteresis-based ResourceGuard.
/// </summary>
public sealed class MetricsSampler
{
    public async Task<ResourceSample> SampleAsync(CancellationToken ct = default)
    {
        var (ramTotal, ramAvail) = ReadSystemMemoryMiB();
        var (gpuTotal, gpuUsed, gpuFree, gpuUtil) = await ReadNvidiaSmiAsync(ct);

        return new ResourceSample(
            SampledAt: DateTimeOffset.UtcNow,
            SystemRamTotalMiB: ramTotal,
            SystemRamAvailableMiB: ramAvail,
            GpuTotalMiB: gpuTotal,
            GpuUsedMiB: gpuUsed,
            GpuFreeMiB: gpuFree,
            GpuUtilizationPercent: gpuUtil,
            GpuScopeNote: "整卡显存");
    }

    private static (double? TotalMiB, double? AvailMiB) ReadSystemMemoryMiB()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    return (status.ullTotalPhys / (1024.0 * 1024.0), status.ullAvailPhys / (1024.0 * 1024.0));
                }
                return (null, null);
            }

            if (File.Exists("/proc/meminfo"))
            {
                double? totalKb = null;
                double? availKb = null;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                        totalKb = ParseProcKb(line);
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        availKb = ParseProcKb(line);
                }
                return (totalKb / 1024.0, availKb / 1024.0);
            }
        }
        catch
        {
        }
        return (null, null);
    }

    private static double? ParseProcKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private static async Task<(double? Total, double? Used, double? Free, double? Util)> ReadNvidiaSmiAsync(CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            proc.StartInfo.ArgumentList.Add("--query-gpu=memory.total,memory.used,memory.free,utilization.gpu");
            proc.StartInfo.ArgumentList.Add("--format=csv,noheader,nounits");

            if (!proc.Start()) return (null, null, null, null);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            if (proc.ExitCode != 0) return (null, null, null, null);

            var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (firstLine is null) return (null, null, null, null);
            var cols = firstLine.Split(',', StringSplitOptions.TrimEntries);
            if (cols.Length < 4) return (null, null, null, null);

            double? Parse(string s) => double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : null;
            return (Parse(cols[0]), Parse(cols[1]), Parse(cols[2]), Parse(cols[3]));
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}

public sealed class ResourceGuard
{
    private readonly double _vramPauseMiB;
    private readonly double _vramResumeMiB;
    private readonly double _ramPauseMiB;
    private readonly double _ramResumeMiB;
    private readonly TimeSpan _pauseHold;
    private readonly TimeSpan _resumeHold;

    private DateTimeOffset? _belowSince;
    private DateTimeOffset? _recoveredSince;

    public bool IsBackgroundPaused { get; private set; }
    public string? PauseReason { get; private set; }

    public ResourceGuard(WorkbenchSettings settings)
    {
        _vramPauseMiB = settings.VramPauseThresholdGiB * 1024.0;
        _vramResumeMiB = settings.VramResumeThresholdGiB * 1024.0;
        _ramPauseMiB = settings.RamPauseThresholdGiB * 1024.0;
        _ramResumeMiB = settings.RamResumeThresholdGiB * 1024.0;
        _pauseHold = TimeSpan.FromSeconds(Math.Max(1, settings.GuardPauseDurationSeconds));
        _resumeHold = TimeSpan.FromSeconds(Math.Max(1, settings.GuardResumeDurationSeconds));
    }

    public bool Evaluate(ResourceSample sample)
    {
        var now = sample.SampledAt;
        bool vramLow = sample.GpuFreeMiB.HasValue && sample.GpuFreeMiB.Value < _vramPauseMiB;
        bool ramLow = sample.SystemRamAvailableMiB.HasValue && sample.SystemRamAvailableMiB.Value < _ramPauseMiB;

        if (!IsBackgroundPaused)
        {
            if (vramLow || ramLow)
            {
                _belowSince ??= now;
                if (now - _belowSince.Value >= _pauseHold)
                {
                    IsBackgroundPaused = true;
                    _recoveredSince = null;
                    PauseReason = vramLow
                        ? $"整卡剩余显存低于 {_vramPauseMiB / 1024.0:F1} GiB 持续 {_pauseHold.TotalSeconds:F0} 秒，已暂停新后台任务（建议缩短上下文档位）。"
                        : $"系统可用内存低于 {_ramPauseMiB / 1024.0:F1} GiB 持续 {_pauseHold.TotalSeconds:F0} 秒，已暂停新后台任务。";
                }
            }
            else
            {
                _belowSince = null;
            }
        }
        else
        {
            bool vramOk = !sample.GpuFreeMiB.HasValue || sample.GpuFreeMiB.Value >= _vramResumeMiB;
            bool ramOk = !sample.SystemRamAvailableMiB.HasValue || sample.SystemRamAvailableMiB.Value >= _ramResumeMiB;
            if (vramOk && ramOk)
            {
                _recoveredSince ??= now;
                if (now - _recoveredSince.Value >= _resumeHold)
                {
                    IsBackgroundPaused = false;
                    PauseReason = null;
                    _belowSince = null;
                    _recoveredSince = null;
                }
            }
            else
            {
                _recoveredSince = null;
            }
        }

        return !IsBackgroundPaused;
    }
}