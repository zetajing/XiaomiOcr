using System.Diagnostics;
using System.IO;
using System.Net.Http;
using XiaomiOcr.Services;

internal static class ModelComparison
{
    // 仅在显式指定 --compare 时运行，结果与受版本控制的回归样本分开存放。
    public static async Task RunAsync(string[] args)
    {
        var settings = OcrSettings.Load();
        // 检查工程的输出目录不复制运行时，使用项目根目录下已准备的程序。
        if (!File.Exists(settings.ServerPath))
            settings.ServerPath = Path.GetFullPath(Path.Combine("runtime", "llama-server.exe"));
        settings.Port = 8092;
        if (args.Length > 2 && !args[2].StartsWith("--")) settings.ModelPath = args[2];
        if (args.Contains("--cpu"))
        {
            settings.AutoBackend = false;
            settings.UseGpu = false;
        }

        string image_name = Path.GetFileNameWithoutExtension(args[1]);
        string model_name = Path.GetFileNameWithoutExtension(settings.ModelPath);
        string output = Path.Combine("artifacts", "compare", image_name, model_name, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(output);
        Console.WriteLine($"Output: {output}");
        using var server = new ServerController();
        var log_lock = new object();
        server.Log += line =>
        {
            lock (log_lock) File.AppendAllText(Path.Combine(output, "server.log"), line + Environment.NewLine);
        };
        var original = await ImagePreparation.LoadAsync(args[1], default);
        await server.StartAsync(settings, default);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(4) };
        var client = new OcrClient(http);
        bool dense = image_name.Contains("dense-equations");
        if (!dense)
        {
            await RunCaseAsync("text-original", OcrMode.Text, false, false);
            await RunCaseAsync("formula-original", OcrMode.Formula, false, false);
            await RunCaseAsync("formula-precision", OcrMode.Formula, true, true);
        }
        await RunCaseAsync("document-precision", OcrMode.Document, true, !dense);

        async Task RunCaseAsync(string name, OcrMode mode, bool precision, bool dark)
        {
            var image = await ImagePreparation.PrepareAsync(original.Bitmap, precision, dark, default);
            var watch = Stopwatch.StartNew();
            var result = await client.RecognizeAsync(server.Port, image.Png, mode, default);
            Console.WriteLine($"{name}: {image.Width}x{image.Height}, {watch.Elapsed.TotalSeconds:F1}s, truncated={result.Truncated}");
            await File.WriteAllTextAsync(Path.Combine(output, name + ".txt"), result.Text);
            if (name == "formula-precision")
                await File.WriteAllBytesAsync(Path.Combine(output, "formula-prepared.png"), image.Png);
        }
    }
}
