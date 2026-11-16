using System.Net;
using System.Text;
using System.Text.Json;
using XiaomiOcr.Services;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
    return true;
});
if (File.Exists("checks/dense-equations-document-precision-q6.txt"))
    await File.WriteAllTextAsync("checks/math-blocks.json", JsonSerializer.Serialize(MathText.Split(await File.ReadAllTextAsync("checks/dense-equations-document-precision-q6.txt"))));
Console.WriteLine("PASS: mixed math parsing, source preservation, dark image preparation, precision dimensions");

if (args.Length == 6 && args[0] == "--live")
{
    using var server = new ServerController();
    server.Log += Console.WriteLine;
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    await server.StartAsync(new OcrSettings { ServerPath = args[1], ModelPath = args[2], ProjectorPath = args[3], Port = 8092, UseGpu = args[5] == "gpu" }, deadline.Token);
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
Console.WriteLine("PASS: image payload, task modes, Unicode, truncation, HTTP failures, malformed/empty results, cancellation");

sealed class StubHandler : HttpMessageHandler
{
    public string Reply = "";
    public string? Body, Url;
    public HttpStatusCode Status = HttpStatusCode.OK;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Url = request.RequestUri!.ToString(); Body = await request.Content!.ReadAsStringAsync(ct);
        return new(Status) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
    }
}
