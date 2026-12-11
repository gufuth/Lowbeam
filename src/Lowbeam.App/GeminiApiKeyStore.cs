using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Lowbeam.App;

internal static class GeminiApiKeyStore
{
    private const int CryptProtectUiForbidden = 0x1;

    internal static string DefaultKeyPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Lowbeam",
        "gemini-api-key.dpapi");

    internal static string Load(string? customPath = null)
    {
        string path = customPath ?? DefaultKeyPath;
        if (File.Exists(path))
        {
            try
            {
                byte[] encrypted = File.ReadAllBytes(path);
                if (encrypted.Length > 0 && TryUnprotect(encrypted, out byte[] plain))
                {
                    string key = Encoding.UTF8.GetString(plain).Trim();
                    CryptographicOperations.ZeroMemory(plain);
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        return key;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return (Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? string.Empty).Trim();
    }

    internal static bool HasSavedKey(string? customPath = null)
    {
        string path = customPath ?? DefaultKeyPath;
        return File.Exists(path) && new FileInfo(path).Length > 0;
    }

    internal static bool HasKey(string? customPath = null) => !string.IsNullOrWhiteSpace(Load(customPath));

    internal static string GetMaskedStatus(string? customPath = null)
    {
        string path = customPath ?? DefaultKeyPath;
        string key = Load(path);
        if (string.IsNullOrWhiteSpace(key))
        {
            return "Not set — paste your Google AI Studio key below to use your Ultra $40/mo credits.";
        }
        string mask = key.Length >= 8 ? $"{key[..4]}…{key[^4..]}" : "configured";
        return File.Exists(path)
            ? $"Saved locally & encrypted ({mask})"
            : $"Using GEMINI_API_KEY environment variable ({mask})";
    }

    internal static void Save(string apiKey, string? customPath = null)
    {
        string path = customPath ?? DefaultKeyPath;
        string trimmed = (apiKey ?? string.Empty).Trim();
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
        string path = customPath ?? DefaultKeyPath;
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
            if (!CryptProtectData(ref inBlob, "LowbeamGeminiKey", nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out outBlob))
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
