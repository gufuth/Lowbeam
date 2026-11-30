using System.IO;
using System.Text;

namespace Lowbeam.App;

/// <summary>Writes a small text file and forces it to disk before returning, so a crash or power
/// cut right after a save cannot leave an empty playlist, bookmark or history file.</summary>
internal static class DurableFile
{
    internal static void WriteAllText(string path, string text)
    {
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }
}
