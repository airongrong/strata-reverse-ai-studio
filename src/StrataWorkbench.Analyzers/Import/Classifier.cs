using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using StrataWorkbench.Models;

namespace StrataWorkbench.Import;

public sealed record ClassificationResult(
    ArtifactKind Kind,
    string Architecture,
    string Sha256,
    long FileSizeBytes,
    bool ExtensionMismatch,
    bool IsTruncated,
    string DiagnosticNote);

/// <summary>
/// Module 08: Import/Classifier.cs - Classifies PE, CLR, ELF, DEX, APK, Ghidra JSONL, and text reports
/// strictly by magic bytes & binary headers (extensions are treated as hints only). Computes SHA-256 read-only.
/// </summary>
public sealed class ArtifactClassifier
{
    public async Task<ClassificationResult> IdentifyAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("待识别文件不存在。", filePath);

        var info = new FileInfo(filePath);
        var ext = info.Extension.ToLowerInvariant();
        string sha256;
        byte[] header;

        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var hashBytes = await SHA256.HashDataAsync(fs, ct);
            sha256 = Convert.ToHexString(hashBytes).ToLowerInvariant();
            fs.Position = 0;
            header = new byte[Math.Min(4096, info.Length)];
            int read = 0;
            while (read < header.Length)
            {
                int n = await fs.ReadAsync(header.AsMemory(read, header.Length - read), ct);
                if (n == 0) break;
                read += n;
            }
        }

        if (header.Length < 4)
        {
            return new ClassificationResult(ArtifactKind.Unknown, "unknown", sha256, info.Length, false, true, "文件过短或已截断，无法识别魔数。");
        }

        // 1. ELF (\x7FELF)
        if (header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F')
        {
            if (header.Length < 20)
                return new ClassificationResult(ArtifactKind.ElfNative, "unknown", sha256, info.Length, ext != ".so" && ext != ".elf", true, "ELF 头被截断。");

            bool isLe = header[5] == 1;
            ushort machine = isLe ? BitConverter.ToUInt16(header, 18) : (ushort)((header[18] << 8) | header[19]);
            string arch = machine switch
            {
                183 => "ARM64",
                62 => "x64",
                3 => "x86",
                40 => "ARM",
                _ => $"ELF-0x{machine:X}"
            };
            bool mismatch = ext is not (".so" or ".elf" or "" or ".o");
            return new ClassificationResult(ArtifactKind.ElfNative, arch, sha256, info.Length, mismatch, false, "识别为 ELF 原生二进制。");
        }

        // 2. DEX (dex\n035\0 .. 041\0)
        if (header.Length >= 8 && header[0] == (byte)'d' && header[1] == (byte)'e' && header[2] == (byte)'x' && header[3] == 0x0A)
        {
            bool truncated = header.Length < 112;
            bool mismatch = ext != ".dex";
            return new ClassificationResult(ArtifactKind.AndroidDex, "Dalvik/DEX", sha256, info.Length, mismatch, truncated, truncated ? "DEX 头不完整（<112 字节）。" : "识别为 Android DEX 字节码。");
        }

        // 3. PE / CLR (MZ)
        if (header[0] == (byte)'M' && header[1] == (byte)'Z')
        {
            try
            {
                await using var peStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var peReader = new PEReader(peStream);
                var peHeaders = peReader.PEHeaders;
                var arch = peHeaders.CoffHeader.Machine switch
                {
                    Machine.Amd64 => "x64",
                    Machine.I386 => "x86",
                    Machine.Arm64 => "ARM64",
                    Machine.Arm => "ARM",
                    _ => peHeaders.CoffHeader.Machine.ToString()
                };
                bool isClr = peHeaders.CorHeader is not null;
                bool mismatch = ext is not (".exe" or ".dll" or ".sys" or ".ocx");
                return new ClassificationResult(
                    isClr ? ArtifactKind.ClrAssembly : ArtifactKind.PeNative,
                    arch, sha256, info.Length, mismatch, false,
                    isClr ? "识别为 .NET/CLR 程序集（只读元数据）。" : "识别为 Windows 原生 PE 文件。");
            }
            catch
            {
                bool mismatch = ext is not (".exe" or ".dll");
                return new ClassificationResult(ArtifactKind.PeNative, "unknown", sha256, info.Length, mismatch, true, "MZ 头存在但 PE 头损坏或截断。");
            }
        }

        // 4. ZIP / APK (PK\x03\x04)
        if (header[0] == 0x50 && header[1] == 0x4B && (header[2] == 0x03 || header[2] == 0x05))
        {
            try
            {
                using var zip = ZipFile.OpenRead(filePath);
                bool looksApk = zip.Entries.Any(e =>
                    e.FullName.Equals("AndroidManifest.xml", StringComparison.OrdinalIgnoreCase) ||
                    e.FullName.EndsWith(".dex", StringComparison.OrdinalIgnoreCase));
                if (looksApk)
                {
                    return new ClassificationResult(ArtifactKind.AndroidApk, "Android/APK", sha256, info.Length, ext != ".apk", false, "识别为 Android APK 归档。");
                }
            }
            catch
            {
                return new ClassificationResult(ArtifactKind.Unknown, "unknown", sha256, info.Length, false, true, "ZIP/APK 归档损坏或截断。");
            }
        }

        // 5. Ghidra JSONL or static text export
        var textPreview = Encoding.UTF8.GetString(header).TrimStart();
        if (textPreview.StartsWith("{", StringComparison.Ordinal) && textPreview.Contains("\"schema\"", StringComparison.Ordinal) && textPreview.Contains("\"rva\"", StringComparison.Ordinal))
        {
            return new ClassificationResult(ArtifactKind.GhidraJsonl, "exported", sha256, info.Length, ext != ".jsonl", false, "识别为 Ghidra JSONL 静态导出。");
        }

        if (!header.Any(b => b == 0))
        {
            return new ClassificationResult(ArtifactKind.ExternalTextReport, "text", sha256, info.Length, false, false, "识别为外部静态文本报告或伪代码。");
        }

        return new ClassificationResult(ArtifactKind.Unknown, "unknown", sha256, info.Length, false, false, "未能识别的文件格式。");
    }
}