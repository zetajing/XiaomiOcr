using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace XiaomiOcr.Services;

public sealed record PreparedImage(byte[] Png, int Width, int Height, bool Inverted);

public static class ImagePreparation
{
    public static PreparedImage Prepare(BitmapSource source, bool precision, bool normalizeDark)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000)
            throw new InvalidOperationException("图片尺寸无效或超过一亿像素，请先裁剪。");
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        converted.CopyPixels(pixels, stride, 0);
        int dark = 0, gray = 0, samples = 0;
        for (int y = 0; y < height; y += Math.Max(1, height / 80))
        for (int x = 0; x < width; x += Math.Max(1, width / 80))
        {
            int p = y * stride + x * 4;
            int b = pixels[p], g = pixels[p + 1], r = pixels[p + 2], a = pixels[p + 3];
            if (a < 128) continue;
            samples++;
            if ((r + g + b) / 3 < 90) dark++;
            if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 35) gray++;
        }
        bool invert = normalizeDark && samples > 0 && dark > samples * .65 && gray > samples * .85;
        if (invert)
        {
            for (int p = 0; p < pixels.Length; p += 4)
            { pixels[p] = (byte)(255 - pixels[p]); pixels[p + 1] = (byte)(255 - pixels[p + 1]); pixels[p + 2] = (byte)(255 - pixels[p + 2]); }
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        // More image tokens for small screenshots; interpolation cannot recover missing source detail.
        double scale = precision ? Math.Max(1, Math.Sqrt(1_048_576.0 / ((double)width * height))) : 1;
        scale = Math.Min(scale, 2048.0 / Math.Max(width, height));
        int padding = precision ? 32 : 0;
        int imageWidth = Math.Max(1, (int)Math.Round(width * scale));
        int imageHeight = Math.Max(1, (int)Math.Round(height * scale));
        int outputWidth = (imageWidth + padding * 2 + 31) / 32 * 32;
        int outputHeight = (imageHeight + padding * 2 + 31) / 32 * 32;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, outputWidth, outputHeight));
            drawing.DrawImage(bitmap, new Rect((outputWidth - imageWidth) / 2.0, (outputHeight - imageHeight) / 2.0, imageWidth, imageHeight));
        }
        var rendered = new RenderTargetBitmap(outputWidth, outputHeight, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(rendered));
        using var memory = new MemoryStream(); encoder.Save(memory);
        return new(memory.ToArray(), outputWidth, outputHeight, invert);
    }
}
