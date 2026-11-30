using System.IO;
using System.Text.Json;

namespace Lowbeam.App;

/// <summary>The better copies Lowbeam has made, remembered between runs so none is ever lost.</summary>
internal static class RecentCopies
{
    internal sealed record Entry(string Path, string Kind, DateTime Made);

    private const int Keep = 30;
    private static string StoreFile => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lowbeam", "recent_copies.json");

    /// <summary>Newest first; files that no longer exist are dropped.</summary>
    internal static List<Entry> Load()
    {
        try
        {
            string? json = DurableFile.ReadAllTextLocked(StoreFile, out bool exists, out Exception? readError);
            if (exists && json is not null && readError is null
                && JsonSerializer.Deserialize<List<Entry>>(json) is { } list)
            {
                return list.Where(e => File.Exists(e.Path)).OrderByDescending(e => e.Made).ToList();
            }
        }
        catch (JsonException)
        {
            DurableFile.QuarantineCorruptFile(StoreFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return [];
    }

    internal static void Add(string path, string kind)
    {
        try
        {
            DurableFile.WithFileLock(StoreFile, () =>
            {
                List<Entry> all = Load().Where(e => !string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)).ToList();
                all.Insert(0, new Entry(path, kind, DateTime.Now));
                DurableFile.WriteAllTextAtomic(StoreFile, JsonSerializer.Serialize(all.Take(Keep).ToList()));
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
