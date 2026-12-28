using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace StrataWorkbench.Import;

public sealed record ClrMethodInfo(
    string StableKey,
    int MetadataToken,
    string DeclaringType,
    string MethodName,
    string Signature,
    bool IsAsyncStateMachine,
    bool IsGeneric,
    string IlPreview);

public sealed record ClrAssemblySummary(
    string AssemblyName,
    string Mvid,
    IReadOnlyList<string> AssemblyReferences,
    IReadOnlyList<string> Types,
    IReadOnlyList<ClrMethodInfo> Methods);

public sealed record ClrSourceExportResult(
    bool Success,
    string OutputDirectory,
    IReadOnlyList<string> ExportedCsFiles,
    string Message);

/// <summary>
/// Module 13: Import/ClrReader.cs - Read-only .NET/CLR metadata & IL reader via System.Reflection.Metadata.
/// Strictly NEVER loads target assemblies (no Assembly.Load) and NEVER auto-compiles exported C#.
/// Maps methods by MVID + metadata token preserving overloads, generics, and async state machines.
/// </summary>
public sealed class ClrReader
{
    private readonly ToolRunner _runner = new();

    public ClrAssemblySummary ReadMetadata(string assemblyPath)
    {
        using var fs = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pe = new PEReader(fs);
        if (!pe.HasMetadata)
            throw new InvalidDataException("目标文件不包含有效 CLR 元数据。");

        var mr = pe.GetMetadataReader();
        var asmName = mr.IsAssembly ? mr.GetString(mr.GetAssemblyDefinition().Name) : Path.GetFileNameWithoutExtension(assemblyPath);
        var mvid = mr.GetGuid(mr.GetModuleDefinition().Mvid).ToString("D");

        var refs = new List<string>();
        foreach (var rh in mr.AssemblyReferences)
        {
            var ar = mr.GetAssemblyReference(rh);
            refs.Add($"{mr.GetString(ar.Name)} ({ar.Version})");
        }

        var types = new List<string>();
        var methods = new List<ClrMethodInfo>();
        var sigProvider = new SimpleSignatureTypeProvider();

        foreach (var th in mr.TypeDefinitions)
        {
            var td = mr.GetTypeDefinition(th);
            var ns = mr.GetString(td.Namespace);
            var name = mr.GetString(td.Name);
            if (name == "<Module>") continue;
            var fullType = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            types.Add(fullType);

            bool isAsyncType = name.Contains("d__", StringComparison.Ordinal) ||
                               td.GetInterfaceImplementations().Any(ih =>
                               {
                                   var impl = mr.GetInterfaceImplementation(ih);
                                   return ResolveTypeHandleName(mr, impl.Interface).Contains("IAsyncStateMachine", StringComparison.Ordinal);
                               });

            foreach (var mh in td.GetMethods())
            {
                var md = mr.GetMethodDefinition(mh);
                var mName = mr.GetString(md.Name);
                int token = MetadataTokens.GetToken(mh);
                var stableKey = $"clr:{mvid}:0x{token:X8}";
                bool isGeneric = md.GetGenericParameters().Count > 0 || td.GetGenericParameters().Count > 0;

                string sigText;
                try
                {
                    var decoded = md.DecodeSignature(sigProvider, genericContext: null);
                    var genSuffix = md.GetGenericParameters().Count > 0
                        ? "<" + string.Join(", ", md.GetGenericParameters().Select(gh => mr.GetString(mr.GetGenericParameter(gh).Name))) + ">"
                        : "";
                    sigText = $"{decoded.ReturnType} {fullType}.{mName}{genSuffix}({string.Join(", ", decoded.ParameterTypes)})";
                }
                catch
                {
                    sigText = $"{fullType}.{mName}(...)";
                }

                string ilPreview = ReadMethodIlPreview(pe, md);
                methods.Add(new ClrMethodInfo(stableKey, token, fullType, mName, sigText, isAsyncType, isGeneric, ilPreview));
            }
        }

        return new ClrAssemblySummary(asmName, mvid, refs, types, methods);
    }

    public async Task<ClrSourceExportResult> ExportSource(
        string assemblyPath,
        string outputDirectory,
        string ilSpyCmdPath = "ilspycmd",
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var resolved = Host.EnvironmentCheck.ResolveExecutable(ilSpyCmdPath);
        if (resolved is null)
        {
            return new ClrSourceExportResult(false, outputDirectory, Array.Empty<string>(),
                $"未找到 ilspycmd（配置路径：{ilSpyCmdPath}）。请在设置中指定路径，或改用元数据/IL 视图及导入 dnSpyEx 文本。");
        }

        var res = await _runner.RunAsync(new ToolRunRequest(
            ExecutablePath: resolved,
            Arguments: new[] { "-p", "-o", outputDirectory, assemblyPath },
            TimeoutSeconds: 120), ct);

        var files = Directory.Exists(outputDirectory)
            ? Directory.GetFiles(outputDirectory, "*.cs", SearchOption.AllDirectories)
            : Array.Empty<string>();

        return new ClrSourceExportResult(
            res.Success && files.Length > 0,
            outputDirectory,
            files,
            res.Success ? $"已只读导出 {files.Length} 个 C# 源文件。" : $"ilspycmd 退出码 {res.ExitCode}：{res.Stderr}");
    }

    private static string ReadMethodIlPreview(PEReader pe, MethodDefinition md)
    {
        if (md.RelativeVirtualAddress == 0) return "// abstract / extern / P/Invoke (无 IL 方法体)";
        try
        {
            var body = pe.GetMethodBody(md.RelativeVirtualAddress);
            var il = body.GetILBytes();
            if (il is null || il.Length == 0) return "// 空 IL";
            var sb = new StringBuilder();
            sb.AppendLine($"// IL_Size={il.Length}, MaxStack={body.MaxStack}");
            int offset = 0;
            int lines = 0;
            while (offset < il.Length && lines < 64)
            {
                byte op = il[offset];
                sb.AppendLine($"IL_{offset:X4}: 0x{op:X2} ({DecodeOpName(il, ref offset)})");
                lines++;
            }
            return sb.ToString();
        }
        catch
        {
            return "// 无法读取 IL 方法体";
        }
    }

    private static string DecodeOpName(byte[] il, ref int offset)
    {
        byte b = il[offset++];
        if (b == 0xFE && offset < il.Length)
        {
            byte b2 = il[offset++];
            return $"fe_{b2:X2}";
        }
        return b switch
        {
            0x00 => "nop",
            0x02 => "ldarg.0",
            0x03 => "ldarg.1",
            0x04 => "ldarg.2",
            0x05 => "ldarg.3",
            0x06 => "ldloc.0",
            0x07 => "ldloc.1",
            0x0A => "stloc.0",
            0x0B => "stloc.1",
            0x14 => "ldnull",
            0x16 => "ldc.i4.0",
            0x17 => "ldc.i4.1",
            0x28 => Skip(il, ref offset, 4, "call"),
            0x2A => "ret",
            0x58 => "add",
            0x59 => "sub",
            0x5A => "mul",
            0x6F => Skip(il, ref offset, 4, "callvirt"),
            0x72 => Skip(il, ref offset, 4, "ldstr"),
            0x73 => Skip(il, ref offset, 4, "newobj"),
            _ => $"op_{b:X2}"
        };
    }

    private static string Skip(byte[] il, ref int offset, int count, string name)
    {
        offset = Math.Min(il.Length, offset + count);
        return name;
    }

    private static string ResolveTypeHandleName(MetadataReader mr, EntityHandle handle)
    {
        if (handle.Kind == HandleKind.TypeReference)
        {
            var tr = mr.GetTypeReference((TypeReferenceHandle)handle);
            return mr.GetString(tr.Name);
        }
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var td = mr.GetTypeDefinition((TypeDefinitionHandle)handle);
            return mr.GetString(td.Name);
        }
        return string.Empty;
    }

    private sealed class SimpleSignatureTypeProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeReference(handle).Name);
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => "TypeSpec";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', Math.Max(0, shape.Rank - 1))}]";
        public string GetByReferenceType(string elementType) => "ref " + elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType;
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(", ", typeArguments)}>";
        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    }
}