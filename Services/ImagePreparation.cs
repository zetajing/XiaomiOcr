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

    public static PreparedImage Prepare(BitmapSource source, bool precision, bool normalizeDark,
        CancellationToken cancellation_token = default)
    {
        cancellation_token.ThrowIfCancellationRequested();
        source = Resize(source);
        int width = source.PixelWidth, height = source.PixelHeight;
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        converted.CopyPixels(pixels, stride, 0);
        cancellation_token.ThrowIfCancellationRequested();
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
