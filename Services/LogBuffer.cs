using System.Text;

namespace XiaomiOcr.Services;

// 子进程线程只入队，UI 定时批量取走；缓冲区满时保留较新的诊断信息。
public sealed class LogBuffer
{
    private readonly object _buffer_lock = new();
    private readonly Queue<string> _messages = new();
    private readonly int _max_characters;
    private int _character_count;
    private long _dropped_count;

    public LogBuffer(int max_characters = 24_000)
    {
        if (max_characters <= Environment.NewLine.Length)
            throw new ArgumentOutOfRangeException(nameof(max_characters));
        _max_characters = max_characters;
    }

    public void Append(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        lock (_buffer_lock)
        {
            int max_message_length = _max_characters - Environment.NewLine.Length;
            if (message.Length > max_message_length)
            {
                message = message[^max_message_length..];
                _dropped_count++;
            }
            string line = message + Environment.NewLine;
            while (_character_count + line.Length > _max_characters)
            {
                _character_count -= _messages.Dequeue().Length;
                _dropped_count++;
            }
            _messages.Enqueue(line);
            _character_count += line.Length;
        }
    }

    public string Drain()
    {
        lock (_buffer_lock)
        {
            if (_messages.Count == 0) return "";
            var batch = new StringBuilder();
            if (_dropped_count > 0)
                batch.AppendLine($"[日志过多，已省略或截短 {_dropped_count} 条较早的内容]");
            while (_messages.TryDequeue(out string? message)) batch.Append(message);
            _character_count = 0;
            _dropped_count = 0;
            return batch.ToString();
        }
    }
}
