using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace XiaomiOcr.Services;

public sealed record OcrResult(string Text, bool Truncated);
public enum OcrMode { Text, Document, Formula }

public sealed class OcrClient(HttpClient http)
{
    public const string TextPrompt = "Extract the text in the image.";
    public const string FormulaPrompt = "Identify the formula in the image and represent it using LATEX format. Preserve every symbol and its exact position. Distinguish baseline operators from superscripts and subscripts. Do not simplify, infer, or correct the mathematical expression.";
    public const string DocumentPrompt = "Extract all information from the main body of the document image and represent it in markdown format, ignoring headers and footers. Tables should be expressed in OTSL format, formulas in the document should be represented using LATEX format, and the parsing should be organized according to the reading order.";

    public async Task<OcrResult> RecognizeAsync(int port, byte[] png, bool document, CancellationToken ct)
        => await RecognizeAsync(port, png, document ? OcrMode.Document : OcrMode.Text, ct);

    public async Task<OcrResult> RecognizeAsync(int port, byte[] png, OcrMode mode, CancellationToken ct)
    {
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
        using var body = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"http://127.0.0.1:{port}/v1/chat/completions", body, ct);
        string json = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string detail = json.Length > 1200 ? json[..1200] : json;
            throw new InvalidOperationException($"OCR 服务返回 {(int)response.StatusCode}：{detail}");
        }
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
}
