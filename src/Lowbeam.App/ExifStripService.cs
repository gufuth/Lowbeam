using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Lowbeam.App;

/// <summary>
/// Lossless privacy metadata stripper for JPEG, PNG, and WebP.
/// Strips EXIF, GPS, XMP, and text/comment chunks directly at the container level
/// without decoding or re-encoding image pixels. Always writes a new copy.
/// </summary>
internal static class ExifStripService
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly HashSet<string> PngDropChunks = new(StringComparer.Ordinal)
    {
        "eXIf", "tEXt", "zTXt", "iTXt", "tIME"
    };

    internal static string StripToCopy(string sourcePath)
    {
        string full = Path.GetFullPath(sourcePath);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException("Image file not found.", full);
        }

        string ext = Path.GetExtension(full).ToLowerInvariant();
        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(full);
        string target = Path.Combine(dir, $"{stem} (no privacy info){ext}");
        for (int n = 2; File.Exists(target); n++)
        {
            target = Path.Combine(dir, $"{stem} (no privacy info {n}){ext}");
        }

        byte[] input = File.ReadAllBytes(full);
        byte[] stripped = ext switch
        {
            ".jpg" or ".jpeg" => StripJpeg(input),
            ".png" => StripPng(input),
            ".webp" => StripWebp(input),
            _ => throw new NotSupportedException($"Lossless EXIF stripping supports JPEG, PNG, and WebP (got {ext}).")
        };

        string temp = $"{target}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(temp, stripped);
            File.Move(temp, target, overwrite: false);
            return target;
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
    }

    internal static byte[] StripJpeg(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            throw new InvalidDataException("Not a valid JPEG file.");
        }

        using MemoryStream ms = new(data.Length);
        ms.Write(data, 0, 2); // SOI

        int pos = 2;
        while (pos < data.Length)
        {
            if (data[pos] != 0xFF)
            {
                ms.Write(data, pos, data.Length - pos);
                break;
            }

            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= data.Length)
            {
                break;
            }

            byte marker = data[pos++];
            if (marker == 0xD9) // EOI
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(0xD9);
                break;
            }
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(marker);
                continue;
            }
            if (pos + 2 > data.Length)
            {
                break;
            }

            int segLen = (data[pos] << 8) | data[pos + 1];
            if (segLen < 2 || pos + segLen > data.Length)
            {
                throw new InvalidDataException("Corrupt JPEG segment length.");
            }

            bool isMetadata = (marker >= 0xE1 && marker <= 0xEF) || marker == 0xFE; // APP1-APP15 or COM
            if (!isMetadata)
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(marker);
                ms.Write(data, pos, segLen);
            }
            pos += segLen;

            if (marker == 0xDA) // SOS: entropy-coded scan follows until EOI
            {
                ms.Write(data, pos, data.Length - pos);
                break;
            }
        }

        return ms.ToArray();
    }

    internal static byte[] StripPng(byte[] data)
    {
        if (data.Length < 8 || !data.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            throw new InvalidDataException("Not a valid PNG file.");
        }

        using MemoryStream ms = new(data.Length);
        ms.Write(PngSignature, 0, 8);

        int pos = 8;
        while (pos + 12 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(data, pos + 4, 4);
            int totalChunkBytes = checked((int)(12 + len));
            if (pos + totalChunkBytes > data.Length)
            {
                throw new InvalidDataException("Corrupt PNG chunk.");
            }

            if (!PngDropChunks.Contains(type))
            {
                ms.Write(data, pos, totalChunkBytes);
            }
            pos += totalChunkBytes;
            if (type == "IEND")
            {
                break;
            }
        }

        return ms.ToArray();
    }

    internal static byte[] StripWebp(byte[] data)
    {
        if (data.Length < 12 ||
            Encoding.ASCII.GetString(data, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(data, 8, 4) != "WEBP")
        {
            throw new InvalidDataException("Not a valid WebP file.");
        }

        using MemoryStream body = new(data.Length);
        body.Write(data, 8, 4); // "WEBP"

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            string fourcc = Encoding.ASCII.GetString(data, pos, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4, 4));
            int padded = (int)(chunkSize + (chunkSize & 1));
            int total = checked(8 + padded);
            if (pos + total > data.Length)
            {
                break;
            }

            if (fourcc is not ("EXIF" or "XMP "))
            {
                if (fourcc == "VP8X" && chunkSize >= 10)
                {
                    byte[] copy = new byte[total];
                    Array.Copy(data, pos, copy, 0, total);
                    copy[8] = (byte)(copy[8] & ~0x0C); // Clear EXIF (bit 3) and XMP (bit 2) flags
                    body.Write(copy, 0, copy.Length);
                }
                else
                {
                    body.Write(data, pos, total);
                }
            }
            pos += total;
        }

        byte[] bodyBytes = body.ToArray();
        byte[] result = new byte[8 + bodyBytes.Length];
        Encoding.ASCII.GetBytes("RIFF", result.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)bodyBytes.Length);
        Buffer.BlockCopy(bodyBytes, 0, result, 8, bodyBytes.Length);
        return result;
    }
}
