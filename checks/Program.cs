using System.Net;
using System.Text;
using System.Text.Json;
using XiaomiOcr.Services;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// 作为本地假服务子进程运行，验证启动过程中关闭时不会遗留进程。
if (args.Contains("--list-devices"))
{
    Console.WriteLine("  Vulkan0: Intel(R) Graphics");
    Console.Error.WriteLine("  CUDA0: NVIDIA GeForce RTX 5070");
    return;
}
if (args.Contains("--alias"))
{
    if (args.Contains("--device"))
    {
        string device = args[Array.IndexOf(args, "--device") + 1];
        if (device != "none") Environment.Exit(1);
        Require(args.Contains("--no-mmproj-offload") && args.Contains("0"), "CPU fallback still uses GPU");
    }
    Console.WriteLine("TEST_SERVER_READY:" + Environment.ProcessId);
    await Task.Delay(Timeout.Infinite);
    return;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static T OnSta<T>(Func<T> action)
{
    T? result = default;
    Exception? failure = null;
    var thread = new Thread(() => { try { result = action(); } catch (Exception e) { failure = e; } });
    thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
    if (failure is not null) throw new Exception("STA check failed", failure);
    return result!;
}

if (args.Length >= 2 && args[0] == "--compare")
{
    using var compareServer = new ServerController();
    var compareSettings = OcrSettings.Load(); compareSettings.Port = 8092;
    if (args.Length > 2 && !args[2].StartsWith("--")) compareSettings.ModelPath = args[2];
    if (args.Contains("--cpu")) compareSettings.UseGpu = false;
    string serverLog = Path.Combine(Path.GetDirectoryName(args[1])!, "compare-server.log");
    File.WriteAllText(serverLog, "");
    var logLock = new object();
    compareServer.Log += line => { lock(logLock) File.AppendAllText(serverLog, line + Environment.NewLine); };
    await compareServer.StartAsync(compareSettings, default);
    var original = OnSta(() => { using var stream = File.OpenRead(args[1]); var source = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad); source.Freeze(); return source; });
    using var realHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(4) };
    var realClient = new OcrClient(realHttp);
    var scenarios = args[1].Contains("dense-equations") ? new[] { ("document-precision", OcrMode.Document, true, false) } : new[] {
        ("text-original", OcrMode.Text, false, false),
        ("formula-original", OcrMode.Formula, false, false),
        ("formula-precision", OcrMode.Formula, true, true),
        ("document-precision", OcrMode.Document, true, true) };
    foreach (var (name, mode, precision, dark) in scenarios)
    {
        var prepared = OnSta(() => ImagePreparation.Prepare(original, precision, dark));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var response = await realClient.RecognizeAsync(compareServer.Port, prepared.Png, mode, default);
        Console.WriteLine($"{name}: {prepared.Width}x{prepared.Height}, inverted={prepared.Inverted}, {watch.Elapsed.TotalSeconds:F1}s\n{response.Text}\n");
        string suffix = args.Length > 2 ? "-bf16" : "-q6";
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(args[1])!, Path.GetFileNameWithoutExtension(args[1]) + "-" + name + suffix + ".txt"), response.Text);
        if (name == "formula-precision") await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(args[1])!, "formula-prepared.png"), prepared.Png);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(args[1])!, "math-blocks.json"), JsonSerializer.Serialize(MathText.Split(response.Text, mode == OcrMode.Formula)));
    }
    return;
}

var log_buffer = new LogBuffer(200);
log_buffer.Append("first");
log_buffer.Append("second");
Require(log_buffer.Drain() == "first" + Environment.NewLine + "second" + Environment.NewLine,
    "Buffered logs lost ordering");
Require(log_buffer.Drain() == "", "Drained logs were duplicated");
for (int index = 0; index < 100; index++) log_buffer.Append("message-" + index);
string overflow_batch = log_buffer.Drain();
Require(overflow_batch.Contains("已省略") && overflow_batch.EndsWith("message-99" + Environment.NewLine)
    && overflow_batch.Length < 300, "Overflow must retain recent logs with a bounded omission notice");
log_buffer.Append(new string('x', 10_000) + "tail");
string long_batch = log_buffer.Drain();
Require(long_batch.Length < 300 && long_batch.EndsWith("tail" + Environment.NewLine), "Single large message exceeded bounds");
var concurrent_buffer = new LogBuffer(200_000);
var collected_lines = new List<string>();
Parallel.Invoke(
    () => Parallel.For(0, 1000, index => concurrent_buffer.Append("concurrent-" + index)),
    () =>
    {
        for (int index = 0; index < 100; index++)
            collected_lines.AddRange(concurrent_buffer.Drain().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    });
collected_lines.AddRange(concurrent_buffer.Drain().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
string[] concurrent_lines = collected_lines.ToArray();
Require(concurrent_lines.Length == 1000 && concurrent_lines.Distinct().Count() == 1000,
    "Concurrent producers lost or duplicated log messages");
Require(concurrent_buffer.Drain() == "", "Concurrent drain retained old messages");
Console.WriteLine("PASS: log batching order, empty drain, overflow retention, oversized message, concurrent producers");

string log_directory = Path.Combine(Path.GetTempPath(), "XiaomiOcr-log-check-" + Guid.NewGuid());
try
{
    var log = new LocalLog(log_directory, 1024, 2);
    Require(log.Write("用户取消识别"), "Information log failed");
    string log_path = Path.Combine(log_directory, "application.log");
    string first_entry = File.ReadAllText(log_path);
    Require(first_entry.Contains("[INFO]") && !first_entry.Contains("[ERROR]"), "Cancellation must not be logged as a fault");
    Require(DateTimeOffset.TryParse(first_entry.Split(' ')[0], out _), "Log timestamp/offset missing");
    try { throw new InvalidOperationException("outer failure", new IOException("inner failure")); }
    catch (Exception error) { Require(log.Write("识别失败", error), "Exception log failed"); }
    string error_entry = File.ReadAllText(log_path);
    Require(error_entry.Contains("outer failure") && error_entry.Contains("inner failure")
        && error_entry.Contains("Program."), "Exception chain or stack trace missing");
    Parallel.For(0, 80, index => Require(log.Write("并发日志 " + index + new string('x', 80)), "Concurrent log failed"));
    Require(Directory.GetFiles(log_directory, "application.log*").Length == 3, "Log backups are not bounded");
    Require(Directory.GetFiles(log_directory, "application.log*").All(path => new FileInfo(path).Length <= 1024),
        "Normal log entries exceeded rotation size");
    string settings_path = Path.Combine(log_directory, "settings.json");
    string debug_dir = Path.Combine(log_directory, "bin", "Debug", "net8.0-windows");
    string server_relative = Path.Combine("runtime", "cuda", "llama-server.exe");
    string server_local = Path.Combine(debug_dir, server_relative);
    string server_old = Path.Combine(log_directory, "dist", server_relative);
    Directory.CreateDirectory(Path.GetDirectoryName(server_local)!);
    Require(OcrSettings.ResolveServerPath(server_old, debug_dir) == server_old, "Missing local runtime broke fallback");
    File.WriteAllText(server_local, "fixture");
    Require(OcrSettings.ResolveServerPath(server_old, debug_dir) == server_local, "Legacy runtime was not migrated");
    Require(OcrSettings.ResolveServerPath(server_relative, debug_dir) == server_local, "Relative runtime did not follow EXE");
    Require(OcrSettings.ResolveServerPath(settings_path, debug_dir) == settings_path, "External path was changed");
    Require(OcrSettings.Load(settings_path, log).Port == 8091, "Missing configuration must use defaults");
    Require(OcrSettings.Load(settings_path, log).AutoBackend, "First run should use automatic selection");
    File.WriteAllText(settings_path, """{"UseGpu":true}""");
    var legacy = OcrSettings.Load(settings_path, log);
    Require(legacy.UseGpu && !legacy.UseGpuForVision && !legacy.AutoBackend, "Legacy GPU settings changed");
    legacy.UseGpuForVision = true;
    File.WriteAllText(settings_path, JsonSerializer.Serialize(legacy));
    Require(OcrSettings.Load(settings_path, log).UseGpuForVision, "GPU vision preference lost");
    File.WriteAllText(settings_path, "{broken json");
    Require(OcrSettings.Load(settings_path, log).Port == 8091, "Corrupt configuration must use defaults");
    Require(File.ReadAllText(log_path).Contains("读取配置失败"), "Configuration error was silently swallowed");
    var unavailable_log = new LocalLog(settings_path);
    Require(!unavailable_log.Write("测试日志不可写"), "Logging failure must be reported without throwing");
}
finally { if (Directory.Exists(log_directory)) Directory.Delete(log_directory, true); }
Console.WriteLine("PASS: log timestamp, cancellation severity, exception chain/stack, concurrent rotation, config recovery, logging failure");

const string VULKAN_SUBMIT_LIMIT = "GGML_VK_MAX_NODES_PER_SUBMIT";
foreach (bool use_gpu in new[] { false, true })
{
    foreach (bool gpu_vision in new[] { false, true })
    {
        var start = new System.Diagnostics.ProcessStartInfo();
        start.Environment.Remove(VULKAN_SUBMIT_LIMIT);
        var settings = new OcrSettings { UseGpu = use_gpu, UseGpuForVision = gpu_vision };
        ServerController.ConfigureVision(start, settings);
        bool should_offload = use_gpu && gpu_vision;
        string expected_flag = should_offload ? "--mmproj-offload" : "--no-mmproj-offload";
        Require(start.ArgumentList.SequenceEqual(new[] { expected_flag }), "Unexpected vision backend");
        Require(start.Environment.TryGetValue(VULKAN_SUBMIT_LIMIT, out string? limit) == should_offload,
            "Vulkan work limit must only apply to GPU vision");
        if (should_offload) Require(limit == "32", "GPU vision lost the tested submission limit");
    }
}
var custom_start = new System.Diagnostics.ProcessStartInfo();
custom_start.Environment[VULKAN_SUBMIT_LIMIT] = "16";
ServerController.ConfigureVision(custom_start, new OcrSettings { UseGpu = true, UseGpuForVision = true });
Require(custom_start.Environment[VULKAN_SUBMIT_LIMIT] == "16", "Existing Vulkan override was overwritten");
Console.WriteLine("PASS: legacy settings, GPU vision selection, bounded submissions and user overrides");

var mathParts = MathText.Split(@"正文\[\frac{1}{\sqrt{2\pi\sigma^2}}\]说明\((f*g)(z)\)");
Require(mathParts.Count == 4 && mathParts.Count(p => p.IsMath) == 2, "Mixed text/math boundaries were lost");
Require(mathParts[3].Text == "(f*g)(z)", "Preview must not change recognized formula semantics");
Require(MathText.Split(@"$$x^2$$ and $y_1$").Count(p => p.IsMath) == 2, "Dollar delimiters are unsupported");
Require(MathText.Split(@"\frac{x}{y}", true).Single().IsMath, "Bare formula mode is unsupported");
Require(!MathText.Split(@"unfinished \[x").Any(p => p.IsMath), "Unclosed formula must remain readable source");
OnSta(() =>
{
    byte[] pixels = new byte[457 * 212 * 4];
    for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = pixels[i+1] = pixels[i+2] = 24; pixels[i+3] = 255; }
    var dark = BitmapSource.Create(457,212,96,96,PixelFormats.Bgra32,null,pixels,457*4);
    var enhanced = ImagePreparation.Prepare(dark,true,true);
    Require(enhanced.Inverted && enhanced.Width >= 1400 && enhanced.Height >= 700, "Small dark screenshot preparation failed");
    Require(enhanced.Width % 32 == 0 && enhanced.Height % 32 == 0, "Prepared dimensions must align with vision patches");
    Require(!ImagePreparation.Prepare(dark,true,false).Inverted, "User must be able to disable background inversion");
    // 透明的黑色像素不应触发反色，浅色图片启用检测后输出应保持一致。
    Array.Clear(pixels);
    Array.Fill(pixels, (byte)255, 0, 457 * 4);
    var light = BitmapSource.Create(457, 212, 144, 144, PixelFormats.Bgra32, null, pixels, 457 * 4);
    var detected = ImagePreparation.Prepare(light, false, true);
    Require(!detected.Inverted && detected.Png.SequenceEqual(ImagePreparation.Prepare(light, false, false).Png),
        "Transparent background changed light image output");
    return true;
});
if (File.Exists("checks/dense-equations-document-precision-q6.txt"))
    await File.WriteAllTextAsync("checks/math-blocks.json", JsonSerializer.Serialize(MathText.Split(await File.ReadAllTextAsync("checks/dense-equations-document-precision-q6.txt"))));
Console.WriteLine("PASS: mixed math parsing, source preservation, dark image preparation, precision dimensions");

string image_path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
try
{
    OnSta(() =>
    {
        var pixels = new byte[4096 * 1024 * 4];
        var bitmap = BitmapSource.Create(4096, 1024, 96, 96, PixelFormats.Bgra32, null, pixels, 4096 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(image_path);
        encoder.Save(stream);
        return true;
    });
    var loaded_image = await ImagePreparation.LoadAsync(image_path, default);
    Require(loaded_image.OriginalWidth == 4096 && loaded_image.OriginalHeight == 1024,
        "Original dimensions must be retained for display");
    Require(loaded_image.Bitmap.IsFrozen && loaded_image.Bitmap.PixelWidth == 2048
        && loaded_image.Bitmap.PixelHeight == 512, "Decoded image must be bounded and transferable across threads");
    File.Delete(image_path); // OnLoad 必须释放文件，防止用户无法移动或删除图片。
    var prepared_image = await ImagePreparation.PrepareAsync(loaded_image.Bitmap, false, false, default);
    Require(prepared_image.Width == 2048 && prepared_image.Height == 512, "Async image preparation dimensions changed");
    var png_image = OnSta(() =>
    {
        using var stream = new MemoryStream(prepared_image.Png);
        return BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).PixelWidth;
    });
    Require(png_image == 2048, "Prepared PNG is invalid");
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try
    {
        await ImagePreparation.PrepareAsync(loaded_image.Bitmap, true, true, cancellation.Token);
        throw new Exception("Image preparation ignored cancellation");
    }
    catch (OperationCanceledException) { }
}
finally { File.Delete(image_path); }
Console.WriteLine("PASS: bounded async decoding, frozen cross-thread image, released file, PNG output, cancellation");

var detected = BackendDetection.ParseDevices("test", """
    Vulkan0: Intel(R) Graphics
    Vulkan1: AMD Radeon
    Vulkan2: llvmpipe
    CUDA0: NVIDIA GeForce RTX 5070
    """).OrderBy(BackendDetection.GetPriority).Select(item => item.Device);
Require(detected.SequenceEqual(new[] { "CUDA0", "Vulkan0", "Vulkan1" }), "Device priority or software filtering failed");
Require(!BackendDetection.ParseDevices("test", "Available devices:\n  (none)").Any(), "Missing GPU misdetected");
foreach (bool auto_backend in new[] { false, true })
{
    string model_path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".gguf");
    await File.WriteAllTextAsync(model_path, "test fixture");
    using var test_server = new ServerController();
    var attempts = new List<string>();
    var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    test_server.Log += line =>
    {
        if (line.StartsWith("启动 ")) attempts.Add(line.Split(' ')[1].Split('，')[0]);
        if (line.StartsWith("TEST_SERVER_READY:")) ready.TrySetResult(int.Parse(line.Split(':')[1]));
    };
    var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int test_port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    Task startup = test_server.StartAsync(new OcrSettings
    {
        ServerPath = Environment.ProcessPath!, ModelPath = model_path, ProjectorPath = model_path, Port = test_port,
        AutoBackend = auto_backend
    }, default);
    try
    {
        int child_id = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (auto_backend)
            Require(attempts.SequenceEqual(new[] { "CUDA0", "Vulkan0", "CPU" }), "Automatic fallback order changed");
        await test_server.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        try { await startup; throw new Exception("Startup cancellation was ignored"); }
        catch (OperationCanceledException) { }
        Require(!test_server.IsRunning, "Stopped server is still marked running");
        bool child_exited;
        try
        {
            using var child = System.Diagnostics.Process.GetProcessById(child_id);
            child_exited = child.HasExited;
        }
        catch (ArgumentException) { child_exited = true; }
        Require(child_exited, "Server child process survived StopAsync");
        await test_server.StopAsync();
    }
    finally
    {
        await test_server.StopAsync();
        File.Delete(model_path);
    }
}
Console.WriteLine("PASS: device selection, CUDA/Vulkan/CPU fallback, manual startup, cancellation and child exit");

if (args.Length == 6 && args[0] == "--live")
{
    using var server = new ServerController();
    server.Log += Console.WriteLine;
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    await server.StartAsync(new OcrSettings
    {
        ServerPath = args[1], ModelPath = args[2], ProjectorPath = args[3], Port = 8092,
        UseGpu = args[5] == "gpu", AutoBackend = args[5] == "auto"
    }, deadline.Token);
    Console.WriteLine("Backend: " + server.ActiveBackend);
    using var liveHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    var liveResult = await new OcrClient(liveHttp).RecognizeAsync(server.Port, await File.ReadAllBytesAsync(args[4]), false, deadline.Token);
    Console.WriteLine("LIVE RESULT: " + liveResult.Text);
    Require(liveResult.Text.Contains("128.50") && liveResult.Text.Contains("2026"), "OCR failed to recover reference amount/year");
    Console.WriteLine("PASS: real model + vision projector + image request + expected OCR text");
    return;
}

var handler = new StubHandler();
using var http = new HttpClient(handler);
var client = new OcrClient(http);
handler.Reply = """{"choices":[{"message":{"content":" 你好，OCR  "},"finish_reason":"stop"}]}""";
var result = await client.RecognizeAsync(8091, [1, 2, 3], false, default);
Require(result.Text == "你好，OCR" && !result.Truncated, "Unicode response parsing failed");
Require(handler.Url == "http://127.0.0.1:8091/v1/chat/completions", "Request must remain on loopback");
using (var request = JsonDocument.Parse(handler.Body!))
{
    var root = request.RootElement;
    var content = root.GetProperty("messages")[0].GetProperty("content");
    Require(content[0].GetProperty("image_url").GetProperty("url").GetString() == "data:image/png;base64,AQID", "Image transport is incorrect");
    Require(content[1].GetProperty("text").GetString() == OcrClient.TextPrompt, "Wrong OCR task prompt");
    Require(!root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean(), "Thinking must be disabled");
}
handler.Reply = """{"choices":[{"message":{"content":"# 表格"},"finish_reason":"length"}]}""";
result = await client.RecognizeAsync(8091, [4], true, default);
Require(result.Truncated, "Truncation must be visible to users");
using (var request = JsonDocument.Parse(handler.Body!))
    Require(request.RootElement.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("text").GetString() == OcrClient.DocumentPrompt, "Document mode must use structured parsing prompt");
handler.Status = HttpStatusCode.BadRequest; handler.Reply = "context size exceeded";
try { await client.RecognizeAsync(8091, [1], false, default); throw new Exception("HTTP errors must not be accepted"); }
catch (InvalidOperationException e) { Require(e.Message.Contains("400") && e.Message.Contains("context size"), "HTTP detail lost"); }
handler.Status = HttpStatusCode.OK; handler.Reply = "{}";
try { await client.RecognizeAsync(8091, [1], false, default); throw new Exception("Malformed responses must not be accepted"); }
catch (InvalidOperationException) { }
handler.Reply = """{"choices":[{"message":{"content":""},"finish_reason":"stop"}]}""";
try { await client.RecognizeAsync(8091, [1], false, default); throw new Exception("Empty OCR results must be reported"); }
catch (InvalidOperationException e) { Require(e.Message.Contains("未返回"), "Missing empty-result error"); }
using var canceled = new CancellationTokenSource(); canceled.Cancel();
try { await client.RecognizeAsync(8091, [1], false, canceled.Token); throw new Exception("Cancellation was ignored"); }
catch (OperationCanceledException) { }
Require(!client.NeedsServerRestart, "Cancellation before sending must not require restart");
Console.WriteLine("PASS: image payload, task modes, Unicode, truncation, HTTP failures, malformed/empty results, cancellation");

using (var pending_handler = new PendingRequestHandler())
using (var pending_http = new HttpClient(pending_handler))
using (var request_cancellation = new CancellationTokenSource())
{
    var pending_client = new OcrClient(pending_http);
    Task<OcrResult> pending_request = pending_client.RecognizeAsync(8091, [1], false, request_cancellation.Token);
    Require(pending_handler.CallCount == 1, "Expected an in-flight request");
    request_cancellation.Cancel();
    try { await pending_request; throw new Exception("In-flight cancellation was ignored"); }
    catch (OperationCanceledException) { }
    Require(pending_client.NeedsServerRestart && !pending_handler.BackendCompletion.Task.IsCompleted,
        "Canceled HTTP request must not imply backend completion");
    try
    {
        await pending_client.RecognizeAsync(8091, [2], false, default);
        throw new Exception("A second request was accepted while backend state was uncertain");
    }
    catch (InvalidOperationException) { }
    Require(pending_handler.CallCount == 1, "Blocked retry must not reach the server");
    pending_handler.BackendCompletion.SetResult("""{"choices":[{"message":{"content":"重启后识别成功"},"finish_reason":"stop"}]}""");
    Require(pending_client.NeedsServerRestart, "Completing old work must not silently clear the recovery requirement");
    pending_client.ConfirmServerRestarted();
    var recovered_result = await pending_client.RecognizeAsync(8091, [3], false, default);
    Require(recovered_result.Text == "重启后识别成功" && pending_handler.CallCount == 2,
        "New server session must permit recognition again");
}

foreach (Exception failure in new Exception[] { new TaskCanceledException("simulated timeout"),
    new HttpRequestException("simulated connection loss") })
{
    using var failure_handler = new StubHandler { Failure = failure };
    using var failure_http = new HttpClient(failure_handler);
    var failure_client = new OcrClient(failure_http);
    try
    {
        await failure_client.RecognizeAsync(8091, [1], false, default);
        throw new Exception("Transport failure was ignored");
    }
    catch (Exception error) when (error is OperationCanceledException or HttpRequestException) { }
    Require(failure_client.NeedsServerRestart, "Timeout/connection loss must require server recovery");
}
Console.WriteLine("PASS: in-flight cancellation, blocked duplicate request, restart recovery, timeout and connection loss");

var stream_handler = new StubHandler { MediaType = "text/event-stream" };
using var stream_http = new HttpClient(stream_handler);
var stream_client = new OcrClient(stream_http);
var progress = new TextProgress();
stream_handler.Reply = """
    data: {"choices":[{"delta":{"role":"assistant"},"finish_reason":null}]}

    data: {"choices":[{"delta":{"content":"中文"},"finish_reason":null}]}

    data: {"choices":[{"delta":{"content":"\n$\\alpha$"},"finish_reason":null}]}

    data: {"choices":[{"delta":{},"finish_reason":"length"}]}

    data: [DONE]
    """;
var streamed = await stream_client.RecognizeAsync(8091, [251, 255], OcrMode.Document, default, progress);
Require(streamed.Text == "中文\n$\\alpha$" && streamed.Truncated && progress.First == "中文",
    "Streaming must report the first text immediately and retain every formula and the length limit");
using (var request = JsonDocument.Parse(stream_handler.Body!))
{
    var root = request.RootElement;
    var image_url = root.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("image_url");
    Require(root.GetProperty("stream").GetBoolean() && image_url.GetProperty("url").GetString() == "data:image/png;base64,+/8=",
        "Streaming flag or padded Base64 image encoding changed");
}
foreach (string incomplete in new[] { "data: {", """data: {"choices":[{"delta":{"content":"部分"}}]}""" })
{
    stream_handler.Reply = incomplete;
    try
    {
        await stream_client.RecognizeAsync(8091, [1], OcrMode.Text, default, progress);
        throw new Exception("Partial stream was treated as a finished result");
    }
    catch (Exception error) when (error is InvalidDataException or IOException)
    {
        Require(stream_client.NeedsServerRestart, "Invalid stream must block resubmission");
    }
    stream_client.ConfirmServerRestarted();
}
stream_handler.MediaType = "application/json";
stream_handler.Reply = """{"choices":[{"message":{"content":"完整结果"},"finish_reason":"stop"}]}""";
var fallback = await stream_client.RecognizeAsync(8091, [1], OcrMode.Text, default, progress);
Require(fallback.Text == "完整结果" && !fallback.Truncated, "Non-streaming response fallback failed");
Console.WriteLine("PASS: streaming progress, Unicode, formulas, truncation, interrupted stream and JSON fallback");

sealed class TextProgress : IProgress<string>
{
    public string? First { get; private set; }
    public void Report(string value) => First ??= value;
}

sealed class PendingRequestHandler : HttpMessageHandler
{
    public int CallCount { get; private set; }
    public TaskCompletionSource<string> BackendCompletion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        CallCount++;
        // 仅取消客户端等待，模拟后端仍在推理的情况。
        string response = await BackendCompletion.Task.WaitAsync(ct);
        return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
    }
}

sealed class StubHandler : HttpMessageHandler
{
    public string MediaType = "application/json";
    public Exception? Failure;
    public string Reply = "";
    public string? Body, Url;
    public HttpStatusCode Status = HttpStatusCode.OK;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Failure is not null) throw Failure;
        Url = request.RequestUri!.ToString(); Body = await request.Content!.ReadAsStringAsync(ct);
        return new(Status) { Content = new StringContent(Reply, Encoding.UTF8, MediaType) };
    }
}
