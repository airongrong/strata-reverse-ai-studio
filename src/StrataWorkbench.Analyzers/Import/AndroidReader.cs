using System.IO.Compression;
using System.Text;

namespace StrataWorkbench.Import;

public sealed record ArchiveEntrySummary(
    string FullName,
    long CompressedLength,
    long UncompressedLength,
    bool IsSuspiciousPath);

public sealed record ArchiveInspectionResult(
    bool Safe,
    string? RejectionReason,
    int TotalEntries,
    long TotalUncompressedBytes,
    IReadOnlyList<string> DexFiles,
    IReadOnlyList<string> NativeSoFiles,
    bool HasManifest,
    bool HasKotlinMetadata,
    IReadOnlyList<ArchiveEntrySummary> Entries);

public sealed record DexMethodSummary(
    int DexIndex,
    string StableKey,
    string ClassDescriptor,
    string MethodName,
    string FullDescriptor);

public sealed record JniAssociation(
    string DexMethodKey,
    string NativeSoPath,
    string NativeSymbolName,
    string Evidence,
    double Confidence);

public sealed record DexInspectionResult(
    int DexIndex,
    string DexVersion,
    int StringCount,
    int TypeCount,
    int MethodCount,
    int ClassCount,
    IReadOnlyList<DexMethodSummary> Methods,
    string KotlinNote);

/// <summary>
/// Module 14: Import/AndroidReader.cs - Safe APK archive guard (path traversal, symlinks, duplicates, 50k entries, 2 GiB cap),
/// bounds-checked multi-DEX header/method parser, JNI association with evidence & confidence, and JADX/Apktool integration.
/// </summary>
public sealed class AndroidReader
{
    public const int DefaultMaxEntries = 50_000;
    public const long DefaultMaxUncompressedBytes = 2L * 1024 * 1024 * 1024;
    private readonly ToolRunner _runner = new();

    public ArchiveInspectionResult ListArchive(
        string apkPath,
        int maxEntries = DefaultMaxEntries,
        long maxUncompressedBytes = DefaultMaxUncompressedBytes)
    {
        using var zip = ZipFile.OpenRead(apkPath);
        if (zip.Entries.Count > maxEntries)
        {
            return new ArchiveInspectionResult(false, $"归档条目数 {zip.Entries.Count} 超过上限 {maxEntries}，已停止解析。", zip.Entries.Count, 0, Array.Empty<string>(), Array.Empty<string>(), false, false, Array.Empty<ArchiveEntrySummary>());
        }

        long totalUncompressed = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dexFiles = new List<string>();
        var soFiles = new List<string>();
        var entries = new List<ArchiveEntrySummary>();
        bool hasManifest = false;
        bool hasKotlin = false;

        foreach (var e in zip.Entries)
        {
            if (IsPathTraversalOrUnsafe(e.FullName))
            {
                return new ArchiveInspectionResult(false, $"检测到恶意路径穿越或非法文件名：{e.FullName}", zip.Entries.Count, totalUncompressed, dexFiles, soFiles, hasManifest, hasKotlin, entries);
            }

            // Check Unix symlink bit in ExternalAttributes (0120000 << 16)
            uint unixMode = (uint)(e.ExternalAttributes >> 16);
            if ((unixMode & 0xF000) == 0xA000)
            {
                return new ArchiveInspectionResult(false, $"归档包含符号链接条目（已拒绝）：{e.FullName}", zip.Entries.Count, totalUncompressed, dexFiles, soFiles, hasManifest, hasKotlin, entries);
            }

            if (!seen.Add(e.FullName))
            {
                return new ArchiveInspectionResult(false, $"归档包含重名条目（已拒绝）：{e.FullName}", zip.Entries.Count, totalUncompressed, dexFiles, soFiles, hasManifest, hasKotlin, entries);
            }

            if (e.Length < 0 || totalUncompressed + e.Length > maxUncompressedBytes)
            {
                return new ArchiveInspectionResult(false, $"归档解压总量超过上限（{maxUncompressedBytes / (1024 * 1024)} MiB），已停止解析。", zip.Entries.Count, totalUncompressed + Math.Max(0, e.Length), dexFiles, soFiles, hasManifest, hasKotlin, entries);
            }

            totalUncompressed += e.Length;
            if (e.FullName.Equals("AndroidManifest.xml", StringComparison.OrdinalIgnoreCase)) hasManifest = true;
            if (e.FullName.EndsWith(".dex", StringComparison.OrdinalIgnoreCase)) dexFiles.Add(e.FullName);
            if (e.FullName.EndsWith(".so", StringComparison.OrdinalIgnoreCase)) soFiles.Add(e.FullName);
            if (e.FullName.Contains("kotlin", StringComparison.OrdinalIgnoreCase)) hasKotlin = true;

            if (entries.Count < 2000)
            {
                entries.Add(new ArchiveEntrySummary(e.FullName, e.CompressedLength, e.Length, false));
            }
        }

        return new ArchiveInspectionResult(true, null, zip.Entries.Count, totalUncompressed, dexFiles, soFiles, hasManifest, hasKotlin, entries);
    }

    public DexInspectionResult ReadDex(byte[] dexBytes, int dexIndex = 0)
    {
        if (dexBytes.Length < 112 || dexBytes[0] != (byte)'d' || dexBytes[1] != (byte)'e' || dexBytes[2] != (byte)'x' || dexBytes[3] != 0x0A)
            throw new InvalidDataException("无效或截断的 DEX 文件头。");

        string version = Encoding.ASCII.GetString(dexBytes, 4, 3);
        uint stringIdsSize = BitConverter.ToUInt32(dexBytes, 56);
        uint stringIdsOff = BitConverter.ToUInt32(dexBytes, 60);
        uint typeIdsSize = BitConverter.ToUInt32(dexBytes, 64);
        uint typeIdsOff = BitConverter.ToUInt32(dexBytes, 68);
        uint protoIdsSize = BitConverter.ToUInt32(dexBytes, 72);
        uint protoIdsOff = BitConverter.ToUInt32(dexBytes, 76);
        uint methodIdsSize = BitConverter.ToUInt32(dexBytes, 88);
        uint methodIdsOff = BitConverter.ToUInt32(dexBytes, 92);
        uint classDefsSize = BitConverter.ToUInt32(dexBytes, 96);

        var strings = new List<string>((int)Math.Min(stringIdsSize, 4096));
        for (uint i = 0; i < Math.Min(stringIdsSize, 4096); i++)
        {
            long offPos = stringIdsOff + i * 4L;
            if (offPos + 4 > dexBytes.Length) break;
            uint strDataOff = BitConverter.ToUInt32(dexBytes, (int)offPos);
            strings.Add(ReadMutf8String(dexBytes, (int)strDataOff));
        }

        var types = new List<string>((int)Math.Min(typeIdsSize, 4096));
        for (uint i = 0; i < Math.Min(typeIdsSize, 4096); i++)
        {
            long pos = typeIdsOff + i * 4L;
            if (pos + 4 > dexBytes.Length) break;
            uint descIdx = BitConverter.ToUInt32(dexBytes, (int)pos);
            types.Add(descIdx < strings.Count ? strings[(int)descIdx] : $"T{descIdx}");
        }

        var protos = new List<string>((int)Math.Min(protoIdsSize, 4096));
        for (uint i = 0; i < Math.Min(protoIdsSize, 4096); i++)
        {
            long pos = protoIdsOff + i * 12L;
            if (pos + 12 > dexBytes.Length) break;
            uint shortyIdx = BitConverter.ToUInt32(dexBytes, (int)pos);
            uint retIdx = BitConverter.ToUInt32(dexBytes, (int)pos + 4);
            string ret = retIdx < types.Count ? types[(int)retIdx] : "V";
            string shorty = shortyIdx < strings.Count ? strings[(int)shortyIdx] : "";
            protos.Add($"({shorty}){ret}");
        }

        var methods = new List<DexMethodSummary>();
        for (uint i = 0; i < Math.Min(methodIdsSize, 2048); i++)
        {
            long pos = methodIdsOff + i * 8L;
            if (pos + 8 > dexBytes.Length) break;
            ushort classIdx = BitConverter.ToUInt16(dexBytes, (int)pos);
            ushort protoIdx = BitConverter.ToUInt16(dexBytes, (int)pos + 2);
            uint nameIdx = BitConverter.ToUInt32(dexBytes, (int)pos + 4);

            string cls = classIdx < types.Count ? types[classIdx] : $"C{classIdx}";
            string name = nameIdx < strings.Count ? strings[(int)nameIdx] : $"m{i}";
            string proto = protoIdx < protos.Count ? protos[protoIdx] : "()V";
            string fullDesc = $"{cls}->{name}{proto}";
            string stableKey = $"dex:{dexIndex}:{fullDesc}";
            methods.Add(new DexMethodSummary(dexIndex, stableKey, cls, name, fullDesc));
        }

        bool hasKotlin = strings.Any(s => s.Contains("Lkotlin/", StringComparison.Ordinal));
        string kotlinNote = hasKotlin
            ? "检测到 Kotlin 元数据；反编译还原存在协程状态机、内联函数和默认参数合成方法的固有局限，已标注证据边界。"
            : "未检测到明显 Kotlin 运行时标记。";

        return new DexInspectionResult(dexIndex, version, (int)stringIdsSize, (int)typeIdsSize, (int)methodIdsSize, (int)classDefsSize, methods, kotlinNote);
    }

    public IReadOnlyList<JniAssociation> AssociateJni(IReadOnlyList<DexMethodSummary> dexMethods, string soRelativePath, NativeBinarySummary elfSummary)
    {
        var results = new List<JniAssociation>();
        var jniExports = elfSummary.ExportedSymbols.Where(s => s.Name.StartsWith("Java_", StringComparison.Ordinal)).ToList();
        foreach (var m in dexMethods)
        {
            // Convert Lcom/example/Foo; + bar -> Java_com_example_Foo_bar
            var cleanClass = m.ClassDescriptor.TrimStart('L').TrimEnd(';').Replace('/', '_');
            var expectedPrefix = $"Java_{cleanClass}_{m.MethodName}";
            foreach (var exp in jniExports)
            {
                if (exp.Name.Equals(expectedPrefix, StringComparison.Ordinal) || exp.Name.StartsWith(expectedPrefix + "__", StringComparison.Ordinal))
                {
                    results.Add(new JniAssociation(
                        m.StableKey,
                        soRelativePath,
                        exp.Name,
                        $"静态 JNI 命名规则匹配：{m.FullDescriptor} <-> {exp.Name} ({exp.AddressKey})",
                        Confidence: exp.Name.Equals(expectedPrefix, StringComparison.Ordinal) ? 0.90 : 0.80));
                }
            }
        }
        return results;
    }

    public async Task<(bool Success, string Message)> ExportResources(
        string apkPath,
        string outputDir,
        string jadxPath,
        string apktoolPath,
        CancellationToken ct = default)
    {
        var check = ListArchive(apkPath);
        if (!check.Safe) return (false, check.RejectionReason ?? "APK 归档安全校验未通过。");

        Directory.CreateDirectory(outputDir);
        var msgs = new List<string>();

        var jadxExe = Host.EnvironmentCheck.ResolveExecutable(jadxPath);
        if (jadxExe is not null)
        {
            var r = await _runner.RunAsync(new ToolRunRequest(jadxExe, new[] { "-d", Path.Combine(outputDir, "jadx"), apkPath }, TimeoutSeconds: 180), ct);
            msgs.Add(r.Success ? "JADX 导出完成" : $"JADX 失败({r.ExitCode})");
        }
        else
        {
            msgs.Add("未配置 JADX，跳过 Java 视图导出（已保留内置 DEX 解析）");
        }

        var apktoolExe = Host.EnvironmentCheck.ResolveExecutable(apktoolPath);
        if (apktoolExe is not null)
        {
            var r = await _runner.RunAsync(new ToolRunRequest(apktoolExe, new[] { "d", "-f", "-o", Path.Combine(outputDir, "apktool"), apkPath }, TimeoutSeconds: 180), ct);
            msgs.Add(r.Success ? "Apktool 资源/Smali 导出完成" : $"Apktool 失败({r.ExitCode})");
        }
        else
        {
            msgs.Add("未配置 Apktool，跳过资源解包（已保留归档清单列表）");
        }

        return (true, string.Join("；", msgs));
    }

    public static bool IsPathTraversalOrUnsafe(string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName)) return true;
        if (entryName.Contains('\0')) return true;
        if (entryName.StartsWith("/", StringComparison.Ordinal) || entryName.StartsWith("\\", StringComparison.Ordinal)) return true;
        if (entryName.Length >= 2 && entryName[1] == ':') return true; // Windows drive prefix
        var parts = entryName.Replace('\\', '/').Split('/');
        return parts.Any(p => p == "..");
    }

    private static string ReadMutf8String(byte[] data, int offset)
    {
        if (offset < 0 || offset >= data.Length) return string.Empty;
        // Skip ULEB128 utf16_size
        int pos = offset;
        while (pos < data.Length && (data[pos] & 0x80) != 0) pos++;
        if (pos < data.Length) pos++;
        int end = pos;
        int limit = Math.Min(data.Length, pos + 512);
        while (end < limit && data[end] != 0) end++;
        return Encoding.UTF8.GetString(data, pos, Math.Max(0, end - pos));
    }
}