using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace XiaomiOcr.Services;

public sealed record OcrResult(string Text, bool Truncated);
public enum OcrMode { Text, Document, Formula }

public sealed class OcrClient(HttpClient http)
{
    private const int PROGRESS_INTERVAL_MS = 200;
    public bool NeedsServerRestart { get; private set; }

    // 只有新服务成功启动后才能解除限制；HTTP 取消不能证明旧推理已经结束。
    public void ConfirmServerRestarted() => NeedsServerRestart = false;

    public const string TextPrompt = "Extract the text in the image.";
    public const string FormulaPrompt = "Identify the formula in the image and represent it using LATEX format. Preserve every symbol and its exact position. Distinguish baseline operators from superscripts and subscripts. Do not simplify, infer, or correct the mathematical expression.";
    public const string DocumentPrompt = "Extract all information from the main body of the document image and represent it in markdown format, ignoring headers and footers. Tables should be expressed in OTSL format, formulas in the document should be represented using LATEX format, and the parsing should be organized according to the reading order.";

    public async Task<OcrResult> RecognizeAsync(int port, byte[] png, bool document, CancellationToken ct)
        => await RecognizeAsync(port, png, document ? OcrMode.Document : OcrMode.Text, ct);

    public Task<OcrResult> RecognizeAsync(int port, byte[] png, OcrMode mode, CancellationToken ct)
        => RecognizeAsync(port, png, mode, ct, null);

    internal async Task<OcrResult> RecognizeAsync(int port, byte[] png, OcrMode mode, CancellationToken ct,
        IProgress<string>? progress)
    {
        ct.ThrowIfCancellationRequested();
        if (NeedsServerRestart)
            throw new InvalidOperationException("后端状态未确认，请停止模型后重新启动，再进行识别。");
        var request = new
        {
            model = "xiaomi-ocr",
            messages = new[] { new { role = "user", content = new object[] {
                new { type = "image_url", image_url = new { url = CreateImageUrl(png) } },
                new { type = "text", text = mode switch { OcrMode.Document => DocumentPrompt, OcrMode.Formula => FormulaPrompt, _ => TextPrompt } }
            } } },
            stream = progress != null,
            temperature = 0,
            max_tokens = OcrSettings.OutputTokens,
            chat_template_kwargs = new { enable_thinking = false }
        };
        // 直接生成 UTF-8 请求体，避免再保留一份包含整张图片的 UTF-16 JSON。
        using var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions");
        message.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request));
        message.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        // ResponseHeadersRead 只对响应头应用 HttpClient 超时，正文必须沿用同一截止时间。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(http.Timeout);
        ct.ThrowIfCancellationRequested();
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && progress != null &&
                response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                return await ReadStreamAsync(response.Content, progress, deadline.Token).ConfigureAwait(false);

            string json = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = json.Length > 1200 ? json[..1200] : json;
                throw new InvalidOperationException($"OCR 服务返回 {(int)response.StatusCode}：{detail}");
            }
            return ParseResponse(json);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException
            or IOException or InvalidDataException)
        {
            // 超时、取消和连接中断均无法确认服务端任务是否已结束，禁止直接提交下一张。
            NeedsServerRestart = true;
            throw;
        }
    }

    private static string CreateImageUrl(byte[] png)
    {
        const string PREFIX = "data:image/png;base64,";
        // 每 3 字节编码为 4 个字符，末组不足 3 字节时补齐。
        int length = checked(PREFIX.Length + (png.Length + 2) / 3 * 4);
        return string.Create(length, png, static (buffer, bytes) =>
        {
            PREFIX.CopyTo(buffer);
            if (!Convert.TryToBase64Chars(bytes, buffer[PREFIX.Length..], out _))
                throw new InvalidOperationException("图片编码失败。");
        });
    }

    private static OcrResult ParseResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var choice = doc.RootElement.GetProperty("choices")[0];
            string text = choice.GetProperty("message").GetProperty("content").GetString() ?? "";
            bool truncated = choice.TryGetProperty("finish_reason", out var reason) && reason.GetString() == "length";
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("模型未返回文字。请检查图片、配套 mmproj 和服务日志。");
            return new(text.Trim(), truncated);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            if (e is InvalidOperationException && e.Message.StartsWith("模型未返回")) throw;
            throw new InvalidOperationException("OCR 服务返回了无法解析的结果，请检查服务版本及日志。", e);
        }
    }

    private static async Task<OcrResult> ReadStreamAsync(HttpContent content, IProgress<string> progress,
        CancellationToken cancellation_token)
    {
        using var stream = await content.ReadAsStreamAsync(cancellation_token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        var timer = Stopwatch.StartNew();
        int reported = 0;
        string? finish_reason = null;
        while (await reader.ReadLineAsync(cancellation_token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string payload = line[5..].Trim();
            if (payload == "[DONE]") break;
            try
            {
                using var chunk = JsonDocument.Parse(payload);
                var choices = chunk.RootElement.GetProperty("choices");
                if (choices.GetArrayLength() == 0) continue;
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var reason))
                    finish_reason = reason.GetString() ?? finish_reason;
                if (choice.GetProperty("delta").TryGetProperty("content", out var value))
                    text.Append(value.GetString());
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new InvalidDataException("OCR 服务返回了无效的流式数据。", error);
            }
            // 首段立即显示，后续只推送增量，避免逐字刷新 WPF 或重复排版半截公式。
            if (text.Length > reported && (reported == 0 || timer.ElapsedMilliseconds >= PROGRESS_INTERVAL_MS))
            {
                progress.Report(text.ToString(reported, text.Length - reported));
                reported = text.Length;
                timer.Restart();
            }
        }
        if (finish_reason is not ("stop" or "length"))
            throw new IOException("OCR 数据流提前结束，未收到完整结果。");
        string result = text.ToString().Trim();
        if (result.Length == 0) throw new InvalidOperationException("模型未返回文字。请检查图片、配套 mmproj 和服务日志。");
        return new(result, finish_reason == "length");
    }
}
