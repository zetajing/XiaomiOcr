using System.IO;
using System.Text.Json;

namespace XiaomiOcr.Services;

public sealed class OcrSettings
{
    public string ServerPath { get; set; } = Path.Combine(AppContext.BaseDirectory, "runtime", "llama-server.exe");
    public string ModelPath { get; set; } = "";
    public string ProjectorPath { get; set; } = "";
    public int Port { get; set; } = 8091;
    public bool UseGpu { get; set; }
    public const int ContextSize = 16384;
    public const int OutputTokens = 4096;
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiaomiOcr");
    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static OcrSettings Load()
    {
        try { return JsonSerializer.Deserialize<OcrSettings>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        string temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, SettingsPath, true);
    }
}
