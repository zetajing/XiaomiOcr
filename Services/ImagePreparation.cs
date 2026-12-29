using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace XiaomiOcr.Services;

public sealed record PreparedImage(byte[] Png, int Width, int Height, bool Inverted);
public sealed record LoadedImage(BitmapSource Bitmap, int OriginalWidth, int OriginalHeight);

public static class ImagePreparation
{
    private const int MAX_IMAGE_SIDE = 2048;

    public static Task<LoadedImage> LoadAsync(string path, CancellationToken cancellation_token)
        => RunOnStaAsync(() =>
        {
            if (new FileInfo(path).Length > 50 * 1024 * 1024)
                throw new InvalidOperationException("图片文件超过 50 MB，请先裁剪或压缩。");
            using var stream = File.OpenRead(path);
            // 先读取尺寸，再按目标尺寸解码；具体解码器仍可能使用原图大小的内部缓冲区。
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            int width = decoder.Frames[0].PixelWidth;
            int height = decoder.Frames[0].PixelHeight;
            ValidateDimensions(width, height);
            cancellation_token.ThrowIfCancellationRequested();
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            if (Math.Max(width, height) > MAX_IMAGE_SIDE)
            {
                if (width >= height) bitmap.DecodePixelWidth = MAX_IMAGE_SIDE;
                else bitmap.DecodePixelHeight = MAX_IMAGE_SIDE;
            }
            bitmap.EndInit();
            bitmap.Freeze();
            return new LoadedImage(bitmap, width, height);
        }, cancellation_token);

    public static Task<LoadedImage> ResizeAsync(BitmapSource source, CancellationToken cancellation_token)
        => RunOnStaAsync(() =>
        {
            var bitmap = Resize(source);
            bitmap.Freeze();
            return new LoadedImage(bitmap, source.PixelWidth, source.PixelHeight);
        }, cancellation_token);

    public static Task<PreparedImage> PrepareAsync(BitmapSource source, bool precision, bool normalize_dark,
        CancellationToken cancellation_token)
        => RunOnStaAsync(() => Prepare(source, precision, normalize_dark, cancellation_token), cancellation_token);

    // DrawingVisual/RenderTargetBitmap 需要 STA；冻结的输入、输出才能安全跨线程使用。
    private static Task<T> RunOnStaAsync<T>(Func<T> action, CancellationToken cancellation_token)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                cancellation_token.ThrowIfCancellationRequested();
                T result = action();
                cancellation_token.ThrowIfCancellationRequested();
                completion.SetResult(result);
            }
            catch (OperationCanceledException) { completion.SetCanceled(cancellation_token); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "OCR image preparation" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }

    private static void ValidateDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000)
            throw new InvalidOperationException("图片尺寸无效或超过一亿像素，请先裁剪。");
    }

    private static BitmapSource Resize(BitmapSource source)
    {
        ValidateDimensions(source.PixelWidth, source.PixelHeight);
        double scale = Math.Min(1, (double)MAX_IMAGE_SIDE / Math.Max(source.PixelWidth, source.PixelHeight));
        if (scale == 1) return source;
        // 缩小后立即物化，避免剪贴板原始大图一直被变换对象引用。
        var resized = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        return new WriteableBitmap(resized);
    }

    private static bool ShouldInvert(BitmapSource bitmap, CancellationToken cancellation_token)
    {
        // 保留原采样位置和阈值。普通浅色图片只需要一行缓冲区。
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        int stride = checked(width * 4);
        byte[] row = new byte[stride];
        int dark = 0, gray = 0, samples = 0;
        for (int y = 0; y < height; y += Math.Max(1, height / 80))
        {
            cancellation_token.ThrowIfCancellationRequested();
            bitmap.CopyPixels(new Int32Rect(0, y, width, 1), row, stride, 0);
            for (int x = 0; x < width; x += Math.Max(1, width / 80))
            {
                int offset = x * 4;
                if (row[offset + 3] < 128) continue;
                int blue = row[offset], green = row[offset + 1], red = row[offset + 2];
                samples++;
                if ((red + green + blue) / 3 < 90) dark++;
                if (Math.Max(red, Math.Max(green, blue)) - Math.Min(red, Math.Min(green, blue)) < 35) gray++;
            }
        }
        return samples > 0 && dark > samples * .65 && gray > samples * .85;
    }

    public static PreparedImage Prepare(BitmapSource source, bool precision, bool normalizeDark,
        CancellationToken cancellation_token = default)
    {
        cancellation_token.ThrowIfCancellationRequested();
        source = Resize(source);
        int width = source.PixelWidth, height = source.PixelHeight;
        BitmapSource bitmap = source;
        if (source.Format != PixelFormats.Bgra32)
            bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        bool invert = normalizeDark && ShouldInvert(bitmap, cancellation_token);
        if (invert)
        {
            int stride = checked(width * 4);
            byte[] pixels = new byte[checked(stride * height)];
            bitmap.CopyPixels(pixels, stride, 0);
            for (int offset = 0; offset < pixels.Length; offset += 4)
            {
                pixels[offset] ^= 255;
                pixels[offset + 1] ^= 255;
                pixels[offset + 2] ^= 255;
            }
            bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        }
        cancellation_token.ThrowIfCancellationRequested();
        // 小截图可放大以增加视觉输入细节，但插值无法恢复原图缺失的信息。
        double scale = precision ? Math.Max(1, Math.Sqrt(1_048_576.0 / ((double)width * height))) : 1;
        scale = Math.Min(scale, (double)MAX_IMAGE_SIDE / Math.Max(width, height));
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
        cancellation_token.ThrowIfCancellationRequested();
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(rendered));
        using var memory = new MemoryStream(); encoder.Save(memory);
        return new(memory.ToArray(), outputWidth, outputHeight, invert);
    }
}
