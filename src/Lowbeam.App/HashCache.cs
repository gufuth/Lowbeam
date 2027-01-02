using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lowbeam.App;

/// <summary>Remembers the fingerprint of big program and model files across launches keyed by
/// (fullPath | byteLength | lastWriteTimeUtcTicks). Any file whose size or save time changes
/// is fingerprinted fresh, so a swapped file is always caught.</summary>
internal static class HashCache
{
    private static readonly ConcurrentDictionary<string, string> Known = LoadDiskCache();
    private static readonly object SaveGate = new();
    private static string DiskPath => Path.Combine(LowbeamPaths.AppDataRoot, "hash-cache.json");

    internal static string Sha256(string path)
    {
        FileInfo file = new(Path.GetFullPath(path));
        string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        if (Known.TryGetValue(key, out string? hash))
        {
            return hash;
        }

        using FileStream stream = file.OpenRead();
        hash = Convert.ToHexString(SHA256.HashData(stream));
        Known[key] = hash;
        SaveDiskCacheBestEffort();
        return hash;
    }

    private static ConcurrentDictionary<string, string> LoadDiskCache()
    {
        ConcurrentDictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(DiskPath))
            {
                Dictionary<string, string>? parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(DiskPath));
                if (parsed is not null)
                {
                    foreach (var kv in parsed)
                    {
                        map[kv.Key] = kv.Value;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return map;
    }

    private static void SaveDiskCacheBestEffort()
    {
        try
        {
            lock (SaveGate)
            {
                Directory.CreateDirectory(LowbeamPaths.AppDataRoot);
                Dictionary<string, string> snapshot = new(Known, StringComparer.OrdinalIgnoreCase);
                if (snapshot.Count > 512)
                {
                    snapshot = snapshot.Take(512).ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
                }
                DurableFile.WriteAllTextAtomic(DiskPath, JsonSerializer.Serialize(snapshot));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
