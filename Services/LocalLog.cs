using System.Diagnostics;
using System.IO;
using System.Text;

namespace XiaomiOcr.Services;

public sealed class LocalLog
{
    private readonly object _write_lock = new();
    private readonly string _directory;
    private readonly int _max_bytes;
    private readonly int _backup_count;

    public static LocalLog Default { get; } = new(Path.Combine(OcrSettings.DataDirectory, "Logs"));

    public LocalLog(string directory, int max_bytes = 1_048_576, int backup_count = 3)
    {
        if (max_bytes <= 0 || backup_count <= 0) throw new ArgumentOutOfRangeException(nameof(max_bytes));
        _directory = directory;
        _max_bytes = max_bytes;
        _backup_count = backup_count;
    }

    // 仅记录操作和异常，不写入设置内容、图片、识别正文或子进程的原始输出。
    public bool Write(string operation, Exception? error = null)
    {
        string entry = $"{DateTimeOffset.Now:O} [{(error is null ? "INFO" : "ERROR")}] {operation}";
        if (error is not null) entry += Environment.NewLine + error;
        entry += Environment.NewLine;
        lock (_write_lock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                string path = Path.Combine(_directory, "application.log");
                if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(entry) > _max_bytes)
                {
                    for (int index = _backup_count; index >= 1; index--)
                    {
                        string source = index == 1 ? path : path + "." + (index - 1);
                        if (File.Exists(source)) File.Move(source, path + "." + index, true);
                    }
                }
                File.AppendAllText(path, entry, new UTF8Encoding(false));
                return true;
            }
            catch (Exception log_error) when (log_error is IOException or UnauthorizedAccessException)
            {
                // 磁盘满、目录无权限时不能让日志异常掩盖原始错误，保留诊断回退并报告写入失败。
                Trace.TraceError($"本地日志写入失败：{log_error}");
                Trace.TraceError(entry);
                return false;
            }
        }
    }
}
