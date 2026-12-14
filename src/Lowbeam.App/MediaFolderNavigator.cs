using System.IO;
using System.Runtime.InteropServices;

namespace Lowbeam.App;

/// <summary>
/// Resolves sibling media files inside the current file's folder using Windows Explorer natural sort order.
/// </summary>
internal static class MediaFolderNavigator
{
    internal sealed record AdjacentMediaResult(string TargetPath, int TargetIndexZeroBased, int TotalCount);

    internal static readonly IComparer<string> NaturalPathComparer = new LogicalPathComparer();

    internal static IReadOnlyList<string> GetSiblingFiles(string? currentPath, Func<string, bool> predicate)
    {
        if (string.IsNullOrWhiteSpace(currentPath))
        {
            return [];
        }

        string? directory = Path.GetDirectoryName(currentPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(predicate)
                .Select(Path.GetFullPath)
                .OrderBy(path => path, NaturalPathComparer)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static AdjacentMediaResult? FindAdjacent(string? currentPath, int delta, Func<string, bool> predicate)
    {
        if (string.IsNullOrWhiteSpace(currentPath) || delta == 0)
        {
            return null;
        }

        IReadOnlyList<string> files = GetSiblingFiles(currentPath, predicate);
        if (files.Count <= 1)
        {
            return null;
        }

        string normalized = Path.GetFullPath(currentPath);
        int currentIndex = -1;
        for (int i = 0; i < files.Count; i++)
        {
            if (string.Equals(files[i], normalized, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = i;
                break;
            }
        }

        if (currentIndex < 0)
        {
            return null;
        }

        int nextIndex = ((currentIndex + delta) % files.Count + files.Count) % files.Count;
        return new AdjacentMediaResult(files[nextIndex], nextIndex, files.Count);
    }

    internal static Func<string, bool> GetMatchingCategoryPredicate(string mediaPath)
    {
        if (MediaRegistry.IsVideo(mediaPath))
        {
            return MediaRegistry.IsVideo;
        }
        if (MediaRegistry.IsAudio(mediaPath))
        {
            return MediaRegistry.IsAudio;
        }
        if (MediaRegistry.IsImage(mediaPath))
        {
            return MediaRegistry.IsImage;
        }
        return MediaRegistry.IsSupported;
    }

    private sealed class LogicalPathComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x is null)
            {
                return -1;
            }
            if (y is null)
            {
                return 1;
            }

            string nameX = Path.GetFileName(x);
            string nameY = Path.GetFileName(y);
            int byName = StrCmpLogicalW(nameX, nameY);
            return byName != 0 ? byName : StrCmpLogicalW(x, y);
        }
    }

    [DllImport("shlwapi", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string psz1, string psz2);
}
