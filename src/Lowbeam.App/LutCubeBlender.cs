using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Lowbeam.App;

/// <summary>
/// Parses Adobe/DaVinci .cube 3D LUTs and pre-blends them with an identity LUT on CPU (&lt;5 ms for 33^3)
/// so both libmpv (image-lut=) and FFmpeg (lut3d=) apply identical 0..100% LUT strength.
/// </summary>
internal static class LutCubeBlender
{
    internal static string PrepareBlendedCube(string sourceCubePath, double strengthPercent)
    {
        if (string.IsNullOrWhiteSpace(sourceCubePath) || !File.Exists(sourceCubePath))
        {
            throw new FileNotFoundException("LUT file not found.", sourceCubePath);
        }

        double alpha = Math.Clamp(strengthPercent / 100.0, 0.0, 1.0);
        if (alpha >= 0.995)
        {
            return Path.GetFullPath(sourceCubePath);
        }

        FileInfo fi = new(sourceCubePath);
        string keyRaw = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{Math.Round(strengthPercent, 1).ToString("0.0", CultureInfo.InvariantCulture)}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyRaw)))[..16].ToLowerInvariant();
        string cacheDir = Path.Combine(Path.GetTempPath(), "lowbeam_luts");
        Directory.CreateDirectory(cacheDir);
        string outPath = Path.Combine(cacheDir, $"lut_{key}.cube");
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 128)
        {
            return outPath;
        }

        string[] lines = File.ReadAllLines(sourceCubePath);
        int size = 0;
        double[] domainMin = [0.0, 0.0, 0.0];
        double[] domainMax = [1.0, 1.0, 1.0];
        List<(double R, double G, double B)> entries = [];

        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    size = parsed;
                }
                continue;
            }
            if (line.StartsWith("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double r0) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double g0) &&
                    double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double b0))
                {
                    domainMin = [r0, g0, b0];
                }
                continue;
            }
            if (line.StartsWith("DOMAIN_MAX", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double r1) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double g1) &&
                    double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double b1))
                {
                    domainMax = [r1, g1, b1];
                }
                continue;
            }
            if (line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("LUT_1D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] nums = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (nums.Length >= 3 &&
                double.TryParse(nums[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double r) &&
                double.TryParse(nums[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double g) &&
                double.TryParse(nums[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
            {
                entries.Add((r, g, b));
            }
        }

        if (size < 2 || entries.Count != size * size * size)
        {
            // Non-standard or 1D LUT: return original file unmodified rather than corrupting it.
            return Path.GetFullPath(sourceCubePath);
        }

        StringBuilder sb = new(entries.Count * 28 + 128);
        sb.AppendLine($"TITLE \"Lowbeam Blended ({Math.Round(strengthPercent):0}%)\"");
        sb.AppendLine($"LUT_3D_SIZE {size}");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "DOMAIN_MIN {0:0.######} {1:0.######} {2:0.######}", domainMin[0], domainMin[1], domainMin[2]));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "DOMAIN_MAX {0:0.######} {1:0.######} {2:0.######}", domainMax[0], domainMax[1], domainMax[2]));

        double inv = 1.0 / (size - 1);
        int idx = 0;
        // .cube 3D order: R fastest, then G, then B
        for (int bi = 0; bi < size; bi++)
        {
            double idB = domainMin[2] + (bi * inv) * (domainMax[2] - domainMin[2]);
            for (int gi = 0; gi < size; gi++)
            {
                double idG = domainMin[1] + (gi * inv) * (domainMax[1] - domainMin[1]);
                for (int ri = 0; ri < size; ri++)
                {
                    double idR = domainMin[0] + (ri * inv) * (domainMax[0] - domainMin[0]);
                    (double r, double g, double b) = entries[idx++];
                    double outR = idR + (r - idR) * alpha;
                    double outG = idG + (g - idG) * alpha;
                    double outB = idB + (b - idB) * alpha;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.######} {1:0.######} {2:0.######}\n", outR, outG, outB);
                }
            }
        }

        string part = outPath + ".part";
        try
        {
            File.WriteAllText(part, sb.ToString(), new UTF8Encoding(false));
            File.Move(part, outPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
        }
        return outPath;
    }

    internal static string EscapeForFfmpegFilter(string path)
        => path.Replace("\\", "/").Replace(":", "\\:").Replace("'", "\\'");
}
