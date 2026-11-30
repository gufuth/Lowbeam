using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace Lowbeam.App;

/// <summary>Remembers the fingerprint of big program and model files, so the integrity checks do not
/// read hundreds of megabytes again every time a tab opens. A file whose size or save time changes
/// is fingerprinted fresh, so a swapped file is still caught.</summary>
internal static class HashCache
{
    private static readonly ConcurrentDictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase);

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
        return hash;
    }
}
