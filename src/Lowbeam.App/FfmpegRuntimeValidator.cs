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
            ["avcodec-63.dll"] = new(122_511_360, "B776DE1CD84221E1171E494F770B68504C7B58091361D57982307826D130D9EC"),
            ["avdevice-63.dll"] = new(4_950_528, "C749394074B69EB298CBBEF103FE75AC55E1724F122355890D7B29F5B2C968A0"),
            ["avfilter-12.dll"] = new(38_067_200, "5202C5CBB88F7F9BF765F6E2F2A11D0A90996F3581372AAAF4C6313AF48A280B"),
            ["avformat-63.dll"] = new(23_235_072, "F3992976EE1A1F0DBCFEFA55F466E38F98E7C61A68877E7F11B20F0849409283"),
            ["avutil-61.dll"] = new(3_055_616, "C96A5594CB814C4C26B396B9D291103142859739C1D36BFEE94482919F2B6711"),
            ["ffmpeg.exe"] = new(575_488, "27C7F3DAFB71A42C4606326BBE8068BB5005D898E01239BC0E2982BDCD6842B6"),
            ["ffprobe.exe"] = new(279_040, "300636E357BBEC3446FDAAC1FA5392D242CBCAA7BA06C2DDE854402395D85C76"),
            ["swresample-7.dll"] = new(754_688, "9E45E7C749BEC46F54AEF6BD76A324A84F50CDD6427926D1DA56B0207C5F2C7C"),
            ["swscale-10.dll"] = new(2_422_784, "D00D7CDE9F5D9F39BA4125F63B7F8F236FC9A15153DC202AB88ABEB34115B1CC")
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
