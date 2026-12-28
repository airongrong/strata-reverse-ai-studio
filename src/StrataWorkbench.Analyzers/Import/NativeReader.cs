using System.Reflection.PortableExecutable;
using System.Text;

namespace StrataWorkbench.Import;

public sealed record NativeSectionInfo(string Name, uint VirtualAddress, uint VirtualSize, uint RawSize);
public sealed record NativeSymbolInfo(string Name, string AddressKey, string Kind);

public sealed record NativeBinarySummary(
    string Format,
    string Architecture,
    string EntryPointKey,
    bool IsDllOrSharedLib,
    IReadOnlyList<NativeSectionInfo> Sections,
    IReadOnlyList<string> ImportedDependencies,
    IReadOnlyList<NativeSymbolInfo> ExportedSymbols,
    IReadOnlyList<string> InterestingStrings);

/// <summary>
/// Module 10: Import/NativeReader.cs - Bounds-checked read-only PE (via PEReader, never LoadLibrary) and ELF32/64 parser.
/// Extracts architecture, sections, dependencies, exported symbols (including JNI Java_* exports), and ASCII strings.
/// </summary>
public sealed class NativeReader
{
    public NativeBinarySummary ReadPe(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pe = new PEReader(fs);
        var headers = pe.PEHeaders;

        var arch = headers.CoffHeader.Machine switch
        {
            Machine.Amd64 => "x64",
            Machine.I386 => "x86",
            Machine.Arm64 => "ARM64",
            Machine.Arm => "ARM",
            _ => headers.CoffHeader.Machine.ToString()
        };

        var sections = headers.SectionHeaders
            .Select(s => new NativeSectionInfo(s.Name, (uint)s.VirtualAddress, (uint)s.VirtualSize, (uint)s.SizeOfRawData))
            .ToList();

        var ep = headers.PEHeader is not null ? $"0x{headers.PEHeader.AddressOfEntryPoint:X}" : "0x0";
        var imports = new List<string>();
        var exports = new List<NativeSymbolInfo>();

        // Bounds-checked export directory parsing
        if (headers.PEHeader is not null && headers.PEHeader.ExportTableDirectory.Size > 0)
        {
            var expDir = headers.PEHeader.ExportTableDirectory;
            if (headers.TryGetDirectoryOffset(expDir, out int expOffset) && expOffset >= 0 && expOffset + 40 <= fs.Length)
            {
                var data = pe.GetEntireImage().GetContent();
                uint numberOfNames = BitConverter.ToUInt32(data.AsSpan(expOffset + 24, 4));
                uint addrOfFuncsRva = BitConverter.ToUInt32(data.AsSpan(expOffset + 28, 4));
                uint addrOfNamesRva = BitConverter.ToUInt32(data.AsSpan(expOffset + 32, 4));
                uint addrOfOrdsRva = BitConverter.ToUInt32(data.AsSpan(expOffset + 36, 4));

                int namesOff = RvaToOffset(headers, addrOfNamesRva);
                int funcsOff = RvaToOffset(headers, addrOfFuncsRva);
                int ordsOff = RvaToOffset(headers, addrOfOrdsRva);
                int safeCount = (int)Math.Min(numberOfNames, 2048);
                if (namesOff >= 0 && funcsOff >= 0 && ordsOff >= 0)
                {
                    for (int i = 0; i < safeCount; i++)
                    {
                        if (namesOff + i * 4 + 4 > data.Length || ordsOff + i * 2 + 2 > data.Length) break;
                        uint nameRva = BitConverter.ToUInt32(data.AsSpan(namesOff + i * 4, 4));
                        ushort ord = BitConverter.ToUInt16(data.AsSpan(ordsOff + i * 2, 2));
                        int nameOff = RvaToOffset(headers, nameRva);
                        if (nameOff < 0 || nameOff >= data.Length) continue;
                        var symName = ReadCString(data.AsSpan(), nameOff, 256);
                        uint funcRva = (funcsOff + ord * 4 + 4 <= data.Length) ? BitConverter.ToUInt32(data.AsSpan(funcsOff + ord * 4, 4)) : 0;
                        if (!string.IsNullOrEmpty(symName))
                            exports.Add(new NativeSymbolInfo(symName, $"0x{funcRva:X}", "PEExport"));
                    }
                }
            }
        }

        // Bounds-checked import DLL name parsing
        if (headers.PEHeader is not null && headers.PEHeader.ImportTableDirectory.Size > 0)
        {
            var impDir = headers.PEHeader.ImportTableDirectory;
            if (headers.TryGetDirectoryOffset(impDir, out int impOffset) && impOffset >= 0)
            {
                var data = pe.GetEntireImage().GetContent();
                for (int off = impOffset; off + 20 <= data.Length && imports.Count < 512; off += 20)
                {
                    uint nameRva = BitConverter.ToUInt32(data.AsSpan(off + 12, 4));
                    uint firstThunk = BitConverter.ToUInt32(data.AsSpan(off + 16, 4));
                    if (nameRva == 0 && firstThunk == 0) break;
                    int nameOff = RvaToOffset(headers, nameRva);
                    if (nameOff >= 0 && nameOff < data.Length)
                    {
                        var dll = ReadCString(data.AsSpan(), nameOff, 256);
                        if (!string.IsNullOrWhiteSpace(dll)) imports.Add(dll);
                    }
                }
            }
        }

        fs.Position = 0;
        var strings = ExtractPrintableAscii(fs, maxStrings: 64);

        return new NativeBinarySummary("PE", arch, ep, headers.IsDll, sections, imports.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), exports, strings);
    }

    public NativeBinarySummary ReadElf(string filePath)
    {
        var data = File.ReadAllBytes(filePath);
        if (data.Length < 52 || data[0] != 0x7F || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F')
            throw new InvalidDataException("无效的 ELF 文件头。");

        bool is64 = data[4] == 2;
        bool isLe = data[5] == 1;
        ushort ReadU16(int off) => isLe ? BitConverter.ToUInt16(data, off) : (ushort)((data[off] << 8) | data[off + 1]);
        uint ReadU32(int off) => isLe ? BitConverter.ToUInt32(data, off) : (uint)((data[off] << 24) | (data[off + 1] << 16) | (data[off + 2] << 8) | data[off + 3]);
        ulong ReadU64(int off) => isLe ? BitConverter.ToUInt64(data, off) : ((ulong)ReadU32(off) << 32) | ReadU32(off + 4);

        ushort eType = ReadU16(16);
        ushort eMachine = ReadU16(18);
        string arch = eMachine switch
        {
            183 => "ARM64",
            62 => "x64",
            3 => "x86",
            40 => "ARM",
            _ => $"ELF-0x{eMachine:X}"
        };

        ulong entry = is64 ? (data.Length >= 32 ? ReadU64(24) : 0) : ReadU32(24);
        var sections = new List<NativeSectionInfo>();
        var exports = new List<NativeSymbolInfo>();
        var deps = new List<string>();

        if (is64 && data.Length >= 64)
        {
            ulong shoff = ReadU64(40);
            ushort shentsize = ReadU16(58);
            ushort shnum = ReadU16(60);
            ushort shstrndx = ReadU16(62);

            long shstrOffset = -1;
            if (shstrndx < shnum && shentsize >= 64 && shoff + (ulong)shstrndx * shentsize + 64 <= (ulong)data.Length)
            {
                shstrOffset = (long)ReadU64((int)(shoff + (ulong)shstrndx * shentsize + 24));
            }

            var rawSections = new List<(string Name, uint Type, ulong Addr, ulong Off, ulong Size, uint Link)>();
            for (int i = 0; i < Math.Min((int)shnum, 256); i++)
            {
                long baseOff = (long)(shoff + (ulong)i * shentsize);
                if (baseOff < 0 || baseOff + 64 > data.Length) break;
                uint nameIdx = ReadU32((int)baseOff);
                uint shType = ReadU32((int)baseOff + 4);
                ulong shAddr = ReadU64((int)baseOff + 16);
                ulong shFileOff = ReadU64((int)baseOff + 24);
                ulong shSize = ReadU64((int)baseOff + 32);
                uint shLink = ReadU32((int)baseOff + 40);
                string name = (shstrOffset >= 0 && shstrOffset + nameIdx < data.Length) ? ReadCString(data, (int)(shstrOffset + nameIdx), 128) : $"sec_{i}";
                rawSections.Add((name, shType, shAddr, shFileOff, shSize, shLink));
                sections.Add(new NativeSectionInfo(name, (uint)shAddr, (uint)shSize, (uint)shSize));
            }

            // Parse .dynsym / .symtab for exported symbols and JNI Java_* functions
            foreach (var sec in rawSections.Where(s => s.Type is 2 or 11))
            {
                if (sec.Link >= rawSections.Count) continue;
                var strSec = rawSections[(int)sec.Link];
                for (ulong off = sec.Off; off + 24 <= sec.Off + sec.Size && off + 24 <= (ulong)data.Length && exports.Count < 1024; off += 24)
                {
                    uint stName = ReadU32((int)off);
                    byte stInfo = data[off + 4];
                    ulong stVal = ReadU64((int)off + 8);
                    if (stName == 0 || strSec.Off + stName >= (ulong)data.Length) continue;
                    var sym = ReadCString(data, (int)(strSec.Off + stName), 256);
                    if (string.IsNullOrWhiteSpace(sym)) continue;
                    string kind = sym.StartsWith("Java_", StringComparison.Ordinal) ? "JNIExport" : ((stInfo & 0xF) == 2 ? "Function" : "Symbol");
                    exports.Add(new NativeSymbolInfo(sym, $"0x{stVal:X}", kind));
                }
            }
        }

        using var ms = new MemoryStream(data, writable: false);
        var strings = ExtractPrintableAscii(ms, maxStrings: 64);
        foreach (var s in strings)
        {
            if (s.EndsWith(".so", StringComparison.Ordinal) || s.Contains(".so.", StringComparison.Ordinal))
                deps.Add(s);
        }

        return new NativeBinarySummary("ELF", arch, $"0x{entry:X}", eType == 3, sections, deps.Distinct().ToList(), exports, strings);
    }

    private static int RvaToOffset(PEHeaders headers, uint rva)
    {
        foreach (var sec in headers.SectionHeaders)
        {
            uint start = (uint)sec.VirtualAddress;
            uint size = (uint)Math.Max(sec.VirtualSize, sec.SizeOfRawData);
            if (rva >= start && rva < start + size)
                return (int)(sec.PointerToRawData + (rva - start));
        }
        return -1;
    }

    private static string ReadCString(ReadOnlySpan<byte> data, int offset, int maxLen)
    {
        int end = offset;
        int limit = Math.Min(data.Length, offset + maxLen);
        while (end < limit && data[end] != 0) end++;
        return Encoding.UTF8.GetString(data.Slice(offset, end - offset));
    }

    private static List<string> ExtractPrintableAscii(Stream stream, int maxStrings)
    {
        var results = new List<string>();
        var buf = new byte[Math.Min(256 * 1024, (int)Math.Min(stream.Length, int.MaxValue))];
        int read = stream.Read(buf, 0, buf.Length);
        var sb = new StringBuilder();
        for (int i = 0; i < read && results.Count < maxStrings; i++)
        {
            byte b = buf[i];
            if (b >= 32 && b <= 126)
            {
                sb.Append((char)b);
            }
            else
            {
                if (sb.Length >= 6) results.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length >= 6 && results.Count < maxStrings) results.Add(sb.ToString());
        return results;
    }
}