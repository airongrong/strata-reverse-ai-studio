using System.IO.Compression;
using System.Text;

namespace StrataWorkbench.Tests.Fixtures;

public sealed record OwnedSampleSet(
    string RootDir,
    string PeX64Path,
    string ElfArm64Path,
    string ClrAssemblyPath,
    string ValidApkPath,
    string MaliciousTraversalApkPath,
    string OversizedApkPath,
    string GhidraJsonlPath,
    string SpoofedPeAsTxtPath,
    string TruncatedDexPath);

/// <summary>
/// Module 32: Tests/Fixtures - Builds self-authored cross-platform binary fixtures (PE x64, ELF ARM64 with JNI export,
/// CLR assembly with generics/overloads/async, multi-DEX APK, Ghidra JSONL, and adversarial security fixtures).
/// </summary>
public static class SampleFixtureBuilder
{
    public static OwnedSampleSet BuildOwnedSamples(string rootDir)
    {
        Directory.CreateDirectory(rootDir);

        var pePath = Path.Combine(rootDir, "sample_x64.dll");
        File.WriteAllBytes(pePath, BuildMinimalValidPeX64());

        var spoofedPath = Path.Combine(rootDir, "spoofed_pe.txt");
        File.WriteAllBytes(spoofedPath, BuildMinimalValidPeX64());

        var elfPath = Path.Combine(rootDir, "libdemo_arm64.so");
        File.WriteAllBytes(elfPath, BuildMinimalValidElfArm64WithJni());

        // Use our own compiled test assembly (contains generics, overloads, async state machines) as a real CLR fixture
        var clrPath = typeof(OwnedClrSampleTarget).Assembly.Location;

        var apkPath = Path.Combine(rootDir, "sample_app.apk");
        BuildValidMultiDexApk(apkPath);

        var traversalApk = Path.Combine(rootDir, "malicious_traversal.apk");
        BuildMaliciousTraversalApk(traversalApk);

        var oversizedApk = Path.Combine(rootDir, "oversized_entries.apk");
        BuildManyEntriesApk(oversizedApk, entryCount: 15);

        var jsonlPath = Path.Combine(rootDir, "ghidra_export.jsonl");
        File.WriteAllText(jsonlPath, string.Join("\n", new[]
        {
            "{\"schema\":1,\"module\":\"fixture\",\"arch\":\"x64\",\"rva\":\"0x1200\",\"name\":\"sum_positive\",\"signature\":\"int sum_positive(int,int)\",\"lines\":[{\"line\":1,\"text\":\"if (a < 0) return -1;\"},{\"line\":2,\"text\":\"return a + b;\"}],\"calls\":[\"0x1300\"]}",
            "{\"schema\":1,\"module\":\"fixture\",\"arch\":\"x64\",\"rva\":\"0x1300\",\"name\":\"helper_log\",\"signature\":\"void helper_log(int)\",\"lines\":[{\"line\":1,\"text\":\"return;\"}],\"calls\":[\"0x1200\"]}"
        }), Encoding.UTF8);

        var truncDex = Path.Combine(rootDir, "truncated.dex");
        File.WriteAllBytes(truncDex, Encoding.ASCII.GetBytes("dex\n035\0short"));

        return new OwnedSampleSet(rootDir, pePath, elfPath, clrPath, apkPath, traversalApk, oversizedApk, jsonlPath, spoofedPath, truncDex);
    }

    public static byte[] BuildMinimalValidPeX64()
    {
        var buf = new byte[0x400];
        // DOS header MZ + e_lfanew = 0x80
        buf[0] = (byte)'M'; buf[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(buf, 0x3C);

        // PE\0\0 signature at 0x80
        buf[0x80] = (byte)'P'; buf[0x81] = (byte)'E';
        // COFF header (20 bytes at 0x84): Machine=0x8664 (AMD64), NumberOfSections=1, SizeOfOptionalHeader=0xF0, Characteristics=0x2022 (DLL|EXECUTABLE)
        BitConverter.GetBytes((ushort)0x8664).CopyTo(buf, 0x84);
        BitConverter.GetBytes((ushort)1).CopyTo(buf, 0x86);
        BitConverter.GetBytes((ushort)0xF0).CopyTo(buf, 0x94);
        BitConverter.GetBytes((ushort)0x2022).CopyTo(buf, 0x96);

        // Optional Header PE32+ (at 0x98, 240 bytes): Magic=0x20B
        BitConverter.GetBytes((ushort)0x020B).CopyTo(buf, 0x98);
        BitConverter.GetBytes((uint)0x1000).CopyTo(buf, 0x98 + 16); // AddressOfEntryPoint
        BitConverter.GetBytes((ulong)0x180000000UL).CopyTo(buf, 0x98 + 24); // ImageBase
        BitConverter.GetBytes((uint)0x1000).CopyTo(buf, 0x98 + 32); // SectionAlignment
        BitConverter.GetBytes((uint)0x200).CopyTo(buf, 0x98 + 36);  // FileAlignment
        BitConverter.GetBytes((uint)0x2000).CopyTo(buf, 0x98 + 56); // SizeOfImage
        BitConverter.GetBytes((uint)0x200).CopyTo(buf, 0x98 + 60);  // SizeOfHeaders
        BitConverter.GetBytes((ushort)3).CopyTo(buf, 0x98 + 68);    // Subsystem=CUI
        BitConverter.GetBytes((uint)16).CopyTo(buf, 0x98 + 108);    // NumberOfRvaAndSizes

        // Section Header ".text" at 0x98 + 0xF0 = 0x188
        Encoding.ASCII.GetBytes(".text").CopyTo(buf, 0x188);
        BitConverter.GetBytes((uint)0x200).CopyTo(buf, 0x188 + 8);  // VirtualSize
        BitConverter.GetBytes((uint)0x1000).CopyTo(buf, 0x188 + 12); // VirtualAddress
        BitConverter.GetBytes((uint)0x200).CopyTo(buf, 0x188 + 16); // SizeOfRawData
        BitConverter.GetBytes((uint)0x200).CopyTo(buf, 0x188 + 20); // PointerToRawData
        BitConverter.GetBytes((uint)0x60000020).CopyTo(buf, 0x188 + 36); // CODE|EXEC|READ

        // Put a printable string in .text at 0x200
        Encoding.ASCII.GetBytes("StrataSamplePeX64Marker").CopyTo(buf, 0x200);
        return buf;
    }

    public static byte[] BuildMinimalValidElfArm64WithJni()
    {
        var buf = new byte[0x400];
        // ELF64 LE ARM64 Shared Object
        buf[0] = 0x7F; buf[1] = (byte)'E'; buf[2] = (byte)'L'; buf[3] = (byte)'F';
        buf[4] = 2; // 64-bit
        buf[5] = 1; // little-endian
        buf[6] = 1; // version
        BitConverter.GetBytes((ushort)3).CopyTo(buf, 16);   // ET_DYN
        BitConverter.GetBytes((ushort)183).CopyTo(buf, 18); // EM_AARCH64 (ARM64)
        BitConverter.GetBytes((uint)1).CopyTo(buf, 20);
        BitConverter.GetBytes((ulong)0x1000UL).CopyTo(buf, 24); // e_entry
        BitConverter.GetBytes((ulong)0x200UL).CopyTo(buf, 40);  // e_shoff
        BitConverter.GetBytes((ushort)64).CopyTo(buf, 52);      // e_ehsize
        BitConverter.GetBytes((ushort)64).CopyTo(buf, 58);      // e_shentsize
        BitConverter.GetBytes((ushort)4).CopyTo(buf, 60);       // e_shnum (null, .shstrtab, .dynstr, .dynsym)
        BitConverter.GetBytes((ushort)1).CopyTo(buf, 62);       // e_shstrndx = 1

        // .shstrtab at 0x100
        var shstr = "\0.shstrtab\0.dynstr\0.dynsym\0";
        Encoding.ASCII.GetBytes(shstr).CopyTo(buf, 0x100);

        // .dynstr at 0x140 (contains JNI export name + libc.so)
        var dynstr = "\0Java_com_example_Demo_compute\0libc.so\0";
        Encoding.ASCII.GetBytes(dynstr).CopyTo(buf, 0x140);

        // .dynsym at 0x1A0 (2 entries * 24 bytes: null + JNI func)
        BitConverter.GetBytes((uint)1).CopyTo(buf, 0x1A0 + 24);         // st_name = 1 ("Java_com_example_Demo_compute")
        buf[0x1A0 + 24 + 4] = 0x12;                                      // STB_GLOBAL | STT_FUNC
        BitConverter.GetBytes((ulong)0x1234UL).CopyTo(buf, 0x1A0 + 24 + 8); // st_value

        // Section headers at 0x200 (4 * 64 bytes)
        // Sec 1: .shstrtab (type=3, off=0x100, size=0x40)
        WriteElf64Shdr(buf, 0x200 + 64, nameOff: 1, type: 3, addr: 0, fileOff: 0x100, size: 0x40, link: 0);
        // Sec 2: .dynstr (type=3, off=0x140, size=0x60)
        WriteElf64Shdr(buf, 0x200 + 128, nameOff: 11, type: 3, addr: 0, fileOff: 0x140, size: 0x60, link: 0);
        // Sec 3: .dynsym (type=11, off=0x1A0, size=48, link=2)
        WriteElf64Shdr(buf, 0x200 + 192, nameOff: 19, type: 11, addr: 0x1A0, fileOff: 0x1A0, size: 48, link: 2);

        return buf;
    }

    private static void WriteElf64Shdr(byte[] buf, int off, uint nameOff, uint type, ulong addr, ulong fileOff, ulong size, uint link)
    {
        BitConverter.GetBytes(nameOff).CopyTo(buf, off);
        BitConverter.GetBytes(type).CopyTo(buf, off + 4);
        BitConverter.GetBytes(addr).CopyTo(buf, off + 16);
        BitConverter.GetBytes(fileOff).CopyTo(buf, off + 24);
        BitConverter.GetBytes(size).CopyTo(buf, off + 32);
        BitConverter.GetBytes(link).CopyTo(buf, off + 40);
    }

    public static byte[] BuildMinimalValidDex(string classDesc, string methodName)
    {
        // Minimal valid DEX 035 with 3 strings (classDesc, methodName, "I"), 2 types, 1 proto, 1 method
        var buf = new byte[0x200];
        Encoding.ASCII.GetBytes("dex\n035\0").CopyTo(buf, 0);
        BitConverter.GetBytes((uint)buf.Length).CopyTo(buf, 32); // file_size
        BitConverter.GetBytes((uint)112).CopyTo(buf, 36);        // header_size
        BitConverter.GetBytes((uint)0x12345678).CopyTo(buf, 40); // endian_tag

        // string_ids (3 * 4) at 0x70
        BitConverter.GetBytes((uint)3).CopyTo(buf, 56);
        BitConverter.GetBytes((uint)0x70).CopyTo(buf, 60);
        // type_ids (2 * 4) at 0x80
        BitConverter.GetBytes((uint)2).CopyTo(buf, 64);
        BitConverter.GetBytes((uint)0x80).CopyTo(buf, 68);
        // proto_ids (1 * 12) at 0x90
        BitConverter.GetBytes((uint)1).CopyTo(buf, 72);
        BitConverter.GetBytes((uint)0x90).CopyTo(buf, 76);
        // method_ids (1 * 8) at 0xA0
        BitConverter.GetBytes((uint)1).CopyTo(buf, 88);
        BitConverter.GetBytes((uint)0xA0).CopyTo(buf, 92);

        // String data at 0x100, 0x140, 0x180
        WriteDexString(buf, 0x100, classDesc);
        WriteDexString(buf, 0x140, methodName);
        WriteDexString(buf, 0x180, "I");

        BitConverter.GetBytes((uint)0x100).CopyTo(buf, 0x70);
        BitConverter.GetBytes((uint)0x140).CopyTo(buf, 0x74);
        BitConverter.GetBytes((uint)0x180).CopyTo(buf, 0x78);

        // type_ids: T0 -> S0 (classDesc), T1 -> S2 ("I")
        BitConverter.GetBytes((uint)0).CopyTo(buf, 0x80);
        BitConverter.GetBytes((uint)2).CopyTo(buf, 0x84);

        // proto_ids: shorty=S2 ("I"), return=T1 ("I")
        BitConverter.GetBytes((uint)2).CopyTo(buf, 0x90);
        BitConverter.GetBytes((uint)1).CopyTo(buf, 0x94);

        // method_ids: class=T0, proto=P0, name=S1
        BitConverter.GetBytes((ushort)0).CopyTo(buf, 0xA0);
        BitConverter.GetBytes((ushort)0).CopyTo(buf, 0xA2);
        BitConverter.GetBytes((uint)1).CopyTo(buf, 0xA4);

        return buf;
    }

    private static void WriteDexString(byte[] buf, int off, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        buf[off] = (byte)s.Length;
        bytes.CopyTo(buf, off + 1);
        buf[off + 1 + bytes.Length] = 0;
    }

    private static void BuildValidMultiDexApk(string apkPath)
    {
        if (File.Exists(apkPath)) File.Delete(apkPath);
        using var zip = ZipFile.Open(apkPath, ZipArchiveMode.Create);
        AddBytes(zip, "AndroidManifest.xml", Encoding.UTF8.GetBytes("<manifest package=\"com.example.demo\"/>"));
        AddBytes(zip, "classes.dex", BuildMinimalValidDex("Lcom/example/Demo;", "compute"));
        AddBytes(zip, "classes2.dex", BuildMinimalValidDex("Lcom/example/Helper;", "format"));
        AddBytes(zip, "lib/arm64-v8a/libdemo.so", BuildMinimalValidElfArm64WithJni());
    }

    private static void BuildMaliciousTraversalApk(string apkPath)
    {
        if (File.Exists(apkPath)) File.Delete(apkPath);
        using var zip = ZipFile.Open(apkPath, ZipArchiveMode.Create);
        AddBytes(zip, "AndroidManifest.xml", Encoding.UTF8.GetBytes("<manifest/>"));
        AddBytes(zip, "../../evil.txt", Encoding.UTF8.GetBytes("bad"));
    }

    private static void BuildManyEntriesApk(string apkPath, int entryCount)
    {
        if (File.Exists(apkPath)) File.Delete(apkPath);
        using var zip = ZipFile.Open(apkPath, ZipArchiveMode.Create);
        AddBytes(zip, "AndroidManifest.xml", Encoding.UTF8.GetBytes("<manifest/>"));
        for (int i = 0; i < entryCount; i++)
            AddBytes(zip, $"res/item_{i}.txt", Encoding.UTF8.GetBytes("payload"));
    }

    private static void AddBytes(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }
}

/// <summary>
/// Self-authored CLR sample class with generics, overloads, and async state machine for Module 13/32 testing.
/// </summary>
public static class OwnedClrSampleTarget
{
    public static int Compute(int a, int b) => a + b;
    public static double Compute(double a, double b) => a + b;
    public static T Identity<T>(T value) => value;
    public static async Task<int> ComputeAsync(int x)
    {
        await Task.Yield();
        return x * 2;
    }
}