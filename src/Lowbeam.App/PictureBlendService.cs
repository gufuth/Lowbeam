using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lowbeam.App;

/// <summary>Blends an AI-restored photo with the original photo by a 0.0–1.0 strength factor.</summary>
internal static class PictureBlendService
{
    internal static BitmapSource Blend(BitmapSource original, BitmapSource restored, double strength)
    {
        double s = Math.Clamp(strength, 0.0, 1.0);
        if (s >= 0.999)
        {
            return restored;
        }

        int targetW = restored.PixelWidth;
        int targetH = restored.PixelHeight;
        BitmapSource alignedOriginal = AlignToSize(original, targetW, targetH);
        if (s <= 0.001)
        {
            return alignedOriginal;
        }

        byte[] origBytes = CopyBgra32(alignedOriginal, out int stride);
        byte[] restBytes = CopyBgra32(restored, out _);
        byte[] blended = BlendBytes(origBytes, restBytes, s);

        WriteableBitmap wb = new(targetW, targetH, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, targetW, targetH), blended, stride, 0);
        wb.Freeze();
        return wb;
    }

    internal static byte[] BlendBytes(byte[] origBytes, byte[] restBytes, double strength)
    {
        double s = Math.Clamp(strength, 0.0, 1.0);
        double inv = 1.0 - s;
        int len = Math.Min(origBytes.Length, restBytes.Length);
        byte[] output = new byte[len];
        for (int i = 0; i < len; i++)
        {
            output[i] = (byte)Math.Clamp((origBytes[i] * inv) + (restBytes[i] * s) + 0.5, 0, 255);
        }
        return output;
    }

    internal static BitmapSource AlignToSize(BitmapSource source, int width, int height)
    {
        if (source.PixelWidth == width && source.PixelHeight == height)
        {
            return source;
        }
        TransformedBitmap scaled = new(source, new ScaleTransform(
            width / (double)Math.Max(1, source.PixelWidth),
            height / (double)Math.Max(1, source.PixelHeight)));
        if (scaled.CanFreeze)
        {
            scaled.Freeze();
        }
        return scaled;
    }

    internal static byte[] CopyBgra32(BitmapSource source, out int stride)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        stride = bgra.PixelWidth * 4;
        byte[] pixels = new byte[bgra.PixelHeight * stride];
        bgra.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}

/// <summary>Caches downscaled Bgra32 byte buffers so dragging the Strength slider previews at 60 FPS.</summary>
internal sealed class PictureBlendCache
{
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly byte[] _origBytes;
    private readonly byte[] _restBytes;

    private PictureBlendCache(int width, int height, int stride, byte[] origBytes, byte[] restBytes)
    {
        _width = width;
        _height = height;
        _stride = stride;
        _origBytes = origBytes;
        _restBytes = restBytes;
    }

    internal static PictureBlendCache Create(BitmapSource original, BitmapSource restored, int previewMaxDim = 1400)
    {
        int maxEdge = Math.Max(restored.PixelWidth, restored.PixelHeight);
        BitmapSource previewRest = restored;
        if (previewMaxDim > 0 && maxEdge > previewMaxDim)
        {
            double scale = previewMaxDim / (double)maxEdge;
            previewRest = new TransformedBitmap(restored, new ScaleTransform(scale, scale));
        }

        int w = previewRest.PixelWidth;
        int h = previewRest.PixelHeight;
        BitmapSource previewOrig = PictureBlendService.AlignToSize(original, w, h);

        byte[] origBytes = PictureBlendService.CopyBgra32(previewOrig, out int stride);
        byte[] restBytes = PictureBlendService.CopyBgra32(previewRest, out _);
        return new PictureBlendCache(w, h, stride, origBytes, restBytes);
    }

    internal BitmapSource RenderPreview(double strength)
    {
        byte[] blended = PictureBlendService.BlendBytes(_origBytes, _restBytes, strength);
        WriteableBitmap wb = new(_width, _height, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, _width, _height), blended, _stride, 0);
        wb.Freeze();
        return wb;
    }
}
