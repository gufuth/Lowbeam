using System.IO;
using System.Security.Cryptography;

namespace Lowbeam.App;

internal sealed record FfmpegRuntimeValidation(
    string Root,
    bool Ready,
    string Summary,
    string FfmpegPath,
    string FfprobePath);

internal static class FfmpegRuntimeValidator
{
    private sealed record TrustedFile(long Bytes, string Sha256);

    private static readonly IReadOnlyDictionary<string, TrustedFile> TrustedFiles =
        new Dictionary<string, TrustedFile>(StringComparer.OrdinalIgnoreCase)
        {
            ["avcodec-62.dll"] = new(97_053_696, "8CA11FFA43F0CED3CAC71E8644C2D6880165CB5B191DA83C37054EC1580E49DF"),
            ["avdevice-62.dll"] = new(3_035_136, "901B247E78156A9CF7301A463FC8CE263EC6F1A2B600BFFE87A799409343E7F9"),
            ["avfilter-11.dll"] = new(29_058_560, "AC2A6045C6883B74A6D2C9B41F36CFE7B8805F8D424A30F1A913B68A44B59BD3"),
            ["avformat-62.dll"] = new(19_945_472, "7ABBAF06CB5F4F35FBF2A7755982B9F58283B83F6BBCCBFB3710A6E7BEE776D0"),
            ["avutil-60.dll"] = new(2_865_152, "CA3C2AF49C75E90476D405B0A6E7C66C679793E646E2714ACE62569961B11437"),
            ["ffmpeg.exe"] = new(432_640, "4324919C0BD8D4B8B3EFE610E40054EC7AA4AE50057F85B0F1D64821B3C6B5B0"),
            ["ffprobe.exe"] = new(212_992, "B279AAAE03370EC3C8202AD3264ED64B3CA6C1C53376666284CF1E2112498EAB"),
            ["postproc-59.dll"] = new(89_088, "1BBB02FD7FACF94D7616D667FD40DC9C4E36DF00E833635A2E00A18C7B678F7A"),
            ["swresample-6.dll"] = new(658_944, "B28EB2418D5C8F6B79D2E03A0285A4E7AA74C07256FAAF444AE11E12DB99E2CD"),
            ["swscale-9.dll"] = new(822_784, "391C270589C7967220F4BE30D0C70DCA004487DDDDDC1ED88ED90D37641DB133")
        };

    internal static FfmpegRuntimeValidation Validate(string? runtimeRoot = null)
    {
        string root = Path.GetFullPath(runtimeRoot ?? @"C:\ffmpeg\bin");
        string ffmpegPath = Path.Combine(root, "ffmpeg.exe");
        string ffprobePath = Path.Combine(root, "ffprobe.exe");

        try
        {
            foreach ((string name, TrustedFile trusted) in TrustedFiles)
            {
                string path = Path.Combine(root, name);
                FileInfo file = new(path);
                if (!file.Exists)
                {
                    return Failed(root, ffmpegPath, ffprobePath, $"Scene tools are incomplete: {name} is missing");
                }

                if (file.Length != trusted.Bytes)
                {
                    return Failed(root, ffmpegPath, ffprobePath, $"Scene tools changed: {name} has an unexpected size");
                }

                string hash = HashCache.Sha256(path);
                if (!hash.Equals(trusted.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return Failed(root, ffmpegPath, ffprobePath, $"Scene tools changed: {name} failed verification");
                }
            }

            return new(root, true, "Pinned local scene tools verified", ffmpegPath, ffprobePath);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return Failed(root, ffmpegPath, ffprobePath, $"Scene tools need attention: {exception.Message}");
        }
    }

    private static FfmpegRuntimeValidation Failed(
        string root,
        string ffmpegPath,
        string ffprobePath,
        string summary) => new(root, false, summary, ffmpegPath, ffprobePath);
}
