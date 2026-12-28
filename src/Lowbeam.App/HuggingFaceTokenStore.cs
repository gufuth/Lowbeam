using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Lowbeam.App;

/// <summary>DPAPI-encrypted local Hugging Face token store for gated local AI models (Meta SAM-Audio).</summary>
internal static class HuggingFaceTokenStore
{
    private const int CryptProtectUiForbidden = 0x1;

    internal static string DefaultTokenPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "hf-token.dpapi");

    internal static string CliTokenPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".cache",
        "huggingface",
        "token");

    private static bool TryLoadFromFile(string path, out string token)
    {
        token = string.Empty;
        if (!File.Exists(path))
        {
            return false;
        }
        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            if (encrypted.Length > 0 && TryUnprotect(encrypted, out byte[] plain))
            {
                string decoded = Encoding.UTF8.GetString(plain).Trim();
                CryptographicOperations.ZeroMemory(plain);
                if (!string.IsNullOrWhiteSpace(decoded))
                {
                    token = decoded;
                    return true;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    internal static string Load(string? customPath = null)
    {
        string path = customPath ?? DefaultTokenPath;
        if (TryLoadFromFile(path, out string saved))
        {
            return saved;
        }

        string envToken = (Environment.GetEnvironmentVariable("HF_TOKEN") ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            return envToken;
        }

        if (customPath is null && File.Exists(CliTokenPath))
        {
            try
            {
                string cliToken = File.ReadAllText(CliTokenPath).Trim();
                if (!string.IsNullOrWhiteSpace(cliToken))
                {
                    return cliToken;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return string.Empty;
    }

    internal static bool HasToken(string? customPath = null) => !string.IsNullOrWhiteSpace(Load(customPath));

    internal static string GetMaskedStatus(string? customPath = null)
    {
        string path = customPath ?? DefaultTokenPath;
        if (TryLoadFromFile(path, out string saved))
        {
            string mask = saved.Length >= 8 ? $"{saved[..4]}…{saved[^4..]}" : "configured";
            return $"Ready — token saved & encrypted locally ({mask}).";
        }

        string envToken = (Environment.GetEnvironmentVariable("HF_TOKEN") ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            string mask = envToken.Length >= 8 ? $"{envToken[..4]}…{envToken[^4..]}" : "configured";
            return $"Ready — using HF_TOKEN environment variable ({mask}).";
        }

        if (customPath is null && File.Exists(CliTokenPath))
        {
            try
            {
                string cli = File.ReadAllText(CliTokenPath).Trim();
                if (!string.IsNullOrWhiteSpace(cli))
                {
                    return "Ready — using your local Hugging Face CLI login.";
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return "Not set yet — accept Meta's free license, then paste a Hugging Face Read token below.";
    }

    internal static void Save(string token, string? customPath = null)
    {
        string path = customPath ?? DefaultTokenPath;
        string trimmed = (token ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            Clear(path);
            return;
        }

        byte[] plain = Encoding.UTF8.GetBytes(trimmed);
        try
        {
            byte[] encrypted = Protect(plain);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static void Clear(string? customPath = null)
    {
        string path = customPath ?? DefaultTokenPath;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);

    private static byte[] Protect(byte[] plain)
    {
        nint inPtr = Marshal.AllocHGlobal(plain.Length);
        DataBlob outBlob = default;
        try
        {
            Marshal.Copy(plain, 0, inPtr, plain.Length);
            DataBlob inBlob = new() { cbData = plain.Length, pbData = inPtr };
            if (!CryptProtectData(ref inBlob, "LowbeamHfToken", nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
            {
                throw new InvalidOperationException($"Windows DPAPI encryption failed ({Marshal.GetLastWin32Error()}).");
            }
            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            if (outBlob.pbData != nint.Zero)
            {
                LocalFree(outBlob.pbData);
            }
        }
    }

    private static bool TryUnprotect(byte[] encrypted, out byte[] plain)
    {
        nint inPtr = Marshal.AllocHGlobal(encrypted.Length);
        DataBlob outBlob = default;
        try
        {
            Marshal.Copy(encrypted, 0, inPtr, encrypted.Length);
            DataBlob inBlob = new() { cbData = encrypted.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
            {
                plain = [];
                return false;
            }
            plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            if (outBlob.pbData != nint.Zero)
            {
                LocalFree(outBlob.pbData);
            }
        }
    }
}
