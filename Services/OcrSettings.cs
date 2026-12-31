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
    // 旧配置缺少此字段，沿用手动设备和 EXE 路径。
    public bool AutoBackend { get; set; }
    // 旧配置默认保留 CPU 视觉编码，以兼容大图处理不稳定的显卡驱动。
    public bool UseGpuForVision { get; set; }
    public const int ContextSize = 16384;
    public const int OutputTokens = 4096;
    public static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiaomiOcr");
    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static OcrSettings Load()
        => Load(SettingsPath, LocalLog.Default);

    internal static OcrSettings Load(string settings_path, LocalLog log)
    {
        try
        {
            return JsonSerializer.Deserialize<OcrSettings>(File.ReadAllText(settings_path))
                ?? throw new JsonException("配置文件内容为 null。");
        }
        // 首次运行尚无配置是正常情况；已有配置损坏或无法访问时保留完整异常。
        catch (FileNotFoundException) { return new() { AutoBackend = true }; }
        catch (DirectoryNotFoundException) { return new() { AutoBackend = true }; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            log.Write("读取配置失败，使用默认设置", error);
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        string temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, SettingsPath, true);
    }
}
