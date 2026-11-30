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
            if (File.Exists(StoreFile)
                && JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(StoreFile)) is { } list)
            {
                return list.Where(e => File.Exists(e.Path)).OrderByDescending(e => e.Made).ToList();
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return [];
    }

    internal static void Add(string path, string kind)
    {
        try
        {
            List<Entry> all = Load().Where(e => !string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)).ToList();
            all.Insert(0, new Entry(path, kind, DateTime.Now));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StoreFile)!);
            string temp = StoreFile + ".tmp";
            DurableFile.WriteAllText(temp, JsonSerializer.Serialize(all.Take(Keep).ToList()));
            File.Move(temp, StoreFile, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
