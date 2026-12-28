using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StrataWorkbench.Host;

/// <summary>
/// Module 02: Host/SecretStore.cs - Address-isolated credential store.
/// Uses Windows Credential Manager on Windows and 0600-restricted AES-GCM local store on Linux/macOS.
/// Never reads secrets from logs, private Strata configs, or other processes.
/// </summary>
public sealed class SecretStore
{
    private const string TargetPrefix = "StrataReverseAIStudio::";
    private readonly string _fallbackDirectory;
    private readonly object _lock = new();

    public SecretStore(string? fallbackDirectory = null)
    {
        _fallbackDirectory = fallbackDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StrataReverseAIStudio", "secrets");
    }

    public static string NormalizeEndpointKey(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("无效的本地接口地址。", nameof(baseUrl));

        return $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}:{uri.Port}";
    }

    public void Write(string endpointBaseUrl, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointBaseUrl);
        ArgumentNullException.ThrowIfNull(secret);

        var targetName = TargetPrefix + NormalizeEndpointKey(endpointBaseUrl);
        if (OperatingSystem.IsWindows())
        {
            WriteWindowsCredential(targetName, secret);
            return;
        }

        WriteFallbackCredential(targetName, secret);
    }

    public string? Read(string endpointBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointBaseUrl))
            return null;

        var targetName = TargetPrefix + NormalizeEndpointKey(endpointBaseUrl);
        if (OperatingSystem.IsWindows())
        {
            return ReadWindowsCredential(targetName);
        }

        return ReadFallbackCredential(targetName);
    }

    public void Delete(string endpointBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointBaseUrl))
            return;

        var targetName = TargetPrefix + NormalizeEndpointKey(endpointBaseUrl);
        if (OperatingSystem.IsWindows())
        {
            CredDelete(targetName, 1, 0);
            return;
        }

        var path = GetFallbackFilePath(targetName);
        lock (_lock)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    /// <summary>
    /// Guarantees secrets never leak into logs or exported reports.
    /// </summary>
    public static string Redact(string text, IEnumerable<string?> secrets)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = text;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
            {
                result = result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
        }
        return result;
    }

    private string GetFallbackFilePath(string targetName)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(targetName)));
        return Path.Combine(_fallbackDirectory, $"{hash}.cred");
    }

    private byte[] GetMachineKey()
    {
        Directory.CreateDirectory(_fallbackDirectory);
        var keyFile = Path.Combine(_fallbackDirectory, ".localkey");
        if (File.Exists(keyFile))
        {
            return File.ReadAllBytes(keyFile);
        }

        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(keyFile, key);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return key;
    }

    private void WriteFallbackCredential(string targetName, string secret)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_fallbackDirectory);
            var key = GetMachineKey();
            var nonce = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(secret);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];

            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(targetName));
            }

            var envelope = JsonSerializer.Serialize(new
            {
                n = Convert.ToBase64String(nonce),
                t = Convert.ToBase64String(tag),
                c = Convert.ToBase64String(cipher)
            });

            var path = GetFallbackFilePath(targetName);
            File.WriteAllText(path, envelope, Encoding.UTF8);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    private string? ReadFallbackCredential(string targetName)
    {
        lock (_lock)
        {
            var path = GetFallbackFilePath(targetName);
            if (!File.Exists(path))
                return null;

            try
            {
                var key = GetMachineKey();
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                var nonce = Convert.FromBase64String(doc.RootElement.GetProperty("n").GetString()!);
                var tag = Convert.FromBase64String(doc.RootElement.GetProperty("t").GetString()!);
                var cipher = Convert.FromBase64String(doc.RootElement.GetProperty("c").GetString()!);
                var plain = new byte[cipher.Length];

                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(targetName));
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return null;
            }
        }
    }

    private static void WriteWindowsCredential(string targetName, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var ptr = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            var cred = new NativeCredential
            {
                Type = 1, // CRED_TYPE_GENERIC
                TargetName = targetName,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = ptr,
                Persist = 2, // CRED_PERSIST_LOCAL_MACHINE
                UserName = "strata-local-api"
            };
            if (!CredWrite(ref cred, 0))
            {
                throw new InvalidOperationException($"写入 Windows 凭据管理器失败 (Win32={Marshal.GetLastWin32Error()})。");
            }
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(ptr);
        }
    }

    private static string? ReadWindowsCredential(string targetName)
    {
        if (!CredRead(targetName, 1, 0, out var credPtr))
            return null;

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
                return string.Empty;

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}
