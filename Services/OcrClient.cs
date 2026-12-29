using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace XiaomiOcr.Services;

public sealed record OcrResult(string Text, bool Truncated);
public enum OcrMode { Text, Document, Formula }

public sealed class OcrClient(HttpClient http)
{
    public bool NeedsServerRestart { get; private set; }

    // 只有新服务成功启动后才能解除限制；HTTP 取消不能证明旧推理已经结束。
    public void ConfirmServerRestarted() => NeedsServerRestart = false;

    public const string TextPrompt = "Extract the text in the image.";
    public const string FormulaPrompt = "Identify the formula in the image and represent it using LATEX format. Preserve every symbol and its exact position. Distinguish baseline operators from superscripts and subscripts. Do not simplify, infer, or correct the mathematical expression.";
    public const string DocumentPrompt = "Extract all information from the main body of the document image and represent it in markdown format, ignoring headers and footers. Tables should be expressed in OTSL format, formulas in the document should be represented using LATEX format, and the parsing should be organized according to the reading order.";

    public async Task<OcrResult> RecognizeAsync(int port, byte[] png, bool document, CancellationToken ct)
        => await RecognizeAsync(port, png, document ? OcrMode.Document : OcrMode.Text, ct);

    public async Task<OcrResult> RecognizeAsync(int port, byte[] png, OcrMode mode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (NeedsServerRestart)
            throw new InvalidOperationException("后端状态未确认，请停止模型后重新启动，再进行识别。");
        var request = new
        {
            model = "xiaomi-ocr",
            messages = new[] { new { role = "user", content = new object[] {
                new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(png) } },
                new { type = "text", text = mode switch { OcrMode.Document => DocumentPrompt, OcrMode.Formula => FormulaPrompt, _ => TextPrompt } }
            } } },
            stream = false,
            temperature = 0,
            max_tokens = OcrSettings.OutputTokens,
            chat_template_kwargs = new { enable_thinking = false }
        };
        string json = await SendRequestAsync(port, request, ct);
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

    private async Task<string> SendRequestAsync(int port, object request, CancellationToken cancellation_token)
    {
        using var body = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        // 发送前取消不会留下后端任务，不需要重启服务。
        cancellation_token.ThrowIfCancellationRequested();
        try
        {
            using var response = await http.PostAsync($"http://127.0.0.1:{port}/v1/chat/completions", body,
                cancellation_token);
            string json = await response.Content.ReadAsStringAsync(cancellation_token);
            if (!response.IsSuccessStatusCode)
            {
                string detail = json.Length > 1200 ? json[..1200] : json;
                throw new InvalidOperationException($"OCR 服务返回 {(int)response.StatusCode}：{detail}");
            }
            return json;
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException)
        {
            // 超时、取消和连接中断均无法确认服务端任务是否已结束，禁止直接提交下一张。
            NeedsServerRestart = true;
            throw;
        }
    }
}
