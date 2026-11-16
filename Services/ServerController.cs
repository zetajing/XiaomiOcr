using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace XiaomiOcr.Services;

public sealed class ServerController : IDisposable
{
    private Process? process;
    private readonly HttpClient healthClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    public bool IsRunning => process is { HasExited: false };
    public int Port { get; private set; }
    public event Action<string>? Log;
    public event Action? UnexpectedExit;

    public async Task StartAsync(OcrSettings settings, CancellationToken ct)
    {
        if (IsRunning) throw new InvalidOperationException("服务已启动，请先停止再修改模型。");
        foreach (var (path, label) in new[] { (settings.ServerPath, "llama-server.exe"), (settings.ModelPath, "OCR 模型"), (settings.ProjectorPath, "视觉投影 mmproj") })
            if (!File.Exists(path)) throw new FileNotFoundException($"找不到{label}：{path}");
        if (!settings.ModelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || !settings.ProjectorPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("模型和 mmproj 必须是 GGUF 文件。");
        var probe = new TcpListener(IPAddress.Loopback, settings.Port);
        try { probe.Start(); }
        catch (SocketException e) { throw new InvalidOperationException($"端口 {settings.Port} 已被占用，请换一个端口。", e); }
        finally { probe.Stop(); }
        process?.Dispose();
        var start = new ProcessStartInfo(Path.GetFullPath(settings.ServerPath))
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(settings.ServerPath))!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string[] args = ["-m", Path.GetFullPath(settings.ModelPath), "--mmproj", Path.GetFullPath(settings.ProjectorPath),
            "--host", "127.0.0.1", "--port", settings.Port.ToString(), "--alias", "xiaomi-ocr",
            "-c", OcrSettings.ContextSize.ToString(), "-np", "1", "-ngl", settings.UseGpu ? "99" : "0",
            "--jinja", "--chat-template-kwargs", "{\"enable_thinking\":false}", "--no-mmproj-offload"];
        foreach (string arg in args) start.ArgumentList.Add(arg);
        process = new Process { StartInfo = start };
        var launchedProcess = process;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => { if (ReferenceEquals(process, launchedProcess)) UnexpectedExit?.Invoke(); };
        process.OutputDataReceived += OnLog;
        process.ErrorDataReceived += OnLog;
        Port = settings.Port;
        try
        {
            process.Start();
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new InvalidOperationException($"服务启动失败（退出码 {process.ExitCode}）。请检查日志，确认运行时支持 Qwen3.5 和配套视觉文件。");
                try
                {
                    using var response = await healthClient.GetAsync($"http://127.0.0.1:{Port}/health", deadline.Token);
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(500, deadline.Token);
            }
        }
        catch { Stop(); throw; }
    }

    private void OnLog(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is { Length: > 0 }) Log?.Invoke(e.Data.Length > 1500 ? e.Data[..1500] : e.Data);
    }

    public void Stop()
    {
        var stoppedProcess = process;
        process = null;
        if (stoppedProcess is null) return;
        try { if (!stoppedProcess.HasExited) stoppedProcess.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        finally { stoppedProcess.Dispose(); }
    }
    public void Dispose() { Stop(); healthClient.Dispose(); }
}
