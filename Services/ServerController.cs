using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace XiaomiOcr.Services;

public sealed class ServerController : IDisposable
{
    private const string VULKAN_SUBMIT_LIMIT = "GGML_VK_MAX_NODES_PER_SUBMIT";
    private const string VULKAN_NODES_PER_SUBMIT = "32";
    private Process? process;
    private readonly HttpClient healthClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? startupCancellation;
    private Task startupCompletion = Task.CompletedTask;
    private bool startupStopRequested;
    public bool IsRunning => process is { HasExited: false };
    public string ActiveBackend { get; private set; } = "";
    public int Port { get; private set; }
    public event Action<string>? Log;
    public event Action? UnexpectedExit;

    public async Task StartAsync(OcrSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (startupCancellation != null || IsRunning) throw new InvalidOperationException("服务已启动或正在启动。");
        ActiveBackend = "";
        if (!settings.AutoBackend && !File.Exists(settings.ServerPath))
            throw new FileNotFoundException($"找不到 llama-server.exe：{settings.ServerPath}");
        foreach (var (path, label) in new[] { (settings.ModelPath, "OCR 模型"), (settings.ProjectorPath, "视觉投影 mmproj") })
            if (!File.Exists(path)) throw new FileNotFoundException($"找不到{label}：{path}");
        if (!settings.ModelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || !settings.ProjectorPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("模型和 mmproj 必须是 GGUF 文件。");
        var probe = new TcpListener(IPAddress.Loopback, settings.Port);
        try { probe.Start(); }
        catch (SocketException e) { throw new InvalidOperationException($"端口 {settings.Port} 已被占用，请换一个端口。", e); }
        finally { probe.Stop(); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        startupCancellation = deadline;
        startupStopRequested = false;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        startupCompletion = completion.Task;
        try
        {
            List<BackendChoice> choices;
            if (settings.AutoBackend)
                choices = await BackendDetection.DetectAsync(settings.ServerPath, message => Log?.Invoke(message), deadline.Token);
            else
                choices = [new BackendChoice(settings.ServerPath, "", settings.UseGpu ? "GPU（手动）" : "CPU")];

            for (int i = 0; i < choices.Count; i++)
            {
                var choice = choices[i];
                deadline.Token.ThrowIfCancellationRequested();
                Log?.Invoke($"启动 {choice.Name}，{choice.ServerPath}");
                // 自动模式下为后续候选保留启动时间，手动模式仍使用完整的五分钟。
                bool can_retry = i + 1 < choices.Count;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                if (can_retry) attempt.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    await LaunchAsync(settings, choice, attempt.Token);
                    ActiveBackend = choice.Name;
                    Log?.Invoke($"推理后端已就绪：{ActiveBackend}");
                    return;
                }
                catch (OperationCanceledException) when (can_retry && !deadline.IsCancellationRequested && process is null)
                {
                    Log?.Invoke($"{choice.Name} 启动超时，尝试下一后端。");
                }
                catch (Exception error) when (can_retry && process is null &&
                    error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Log?.Invoke($"{choice.Name} 启动失败，尝试下一后端。{error.Message}");
                }
            }
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && !startupStopRequested)
        {
            throw new TimeoutException("模型加载超时（5 分钟），请检查模型与运行时。", error);
        }
        finally
        {
            startupCancellation = null;
            completion.SetResult();
        }
    }

    private async Task LaunchAsync(OcrSettings settings, BackendChoice choice, CancellationToken token)
    {
        bool use_gpu = settings.AutoBackend ? choice.Device != "none" : settings.UseGpu;
        process?.Dispose();
        process = null;
        var start = new ProcessStartInfo(Path.GetFullPath(choice.ServerPath))
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(choice.ServerPath))!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] args = ["-m", Path.GetFullPath(settings.ModelPath), "--mmproj", Path.GetFullPath(settings.ProjectorPath),
            "--host", "127.0.0.1", "--port", settings.Port.ToString(), "--alias", "xiaomi-ocr",
            "-c", OcrSettings.ContextSize.ToString(), "-np", "1", "-ngl", use_gpu ? "99" : "0",
            "--jinja", "--chat-template-kwargs", "{\"enable_thinking\":false}"];
        foreach (string arg in args) start.ArgumentList.Add(arg);
        if (choice.Device.Length > 0)
        {
            start.ArgumentList.Add("--device");
            start.ArgumentList.Add(choice.Device);
        }
        ConfigureVision(start, settings, use_gpu);
        process = new Process { StartInfo = start };
        var launchedProcess = process;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            if (startupCancellation is null && ReferenceEquals(process, launchedProcess)) UnexpectedExit?.Invoke();
        };
        process.OutputDataReceived += OnLog;
        process.ErrorDataReceived += OnLog;
        Port = settings.Port;
        try
        {
            launchedProcess.Start();
            launchedProcess.BeginOutputReadLine(); launchedProcess.BeginErrorReadLine();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (launchedProcess.HasExited) throw new InvalidOperationException($"服务启动失败（退出码 {launchedProcess.ExitCode}）。请检查日志，确认运行时支持 Qwen3.5 和配套视觉文件。");
                try
                {
                    using var response = await healthClient.GetAsync($"http://127.0.0.1:{Port}/health", token);
                    token.ThrowIfCancellationRequested();
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                await Task.Delay(500, token);
            }
        }
        catch
        {
            await StopProcessAsync(launchedProcess);
            throw;
        }
    }

    internal static void ConfigureVision(ProcessStartInfo start, OcrSettings settings, bool auto_gpu = false)
    {
        bool use_vision = settings.AutoBackend ? auto_gpu : settings.UseGpu && settings.UseGpuForVision;
        if (!use_vision)
        {
            start.ArgumentList.Add("--no-mmproj-offload");
            return;
        }

        start.ArgumentList.Add("--mmproj-offload");
        // Intel Vulkan 处理密集文档时可能因单次计算过长而丢失设备。
        // 仅在子进程中分批提交计算节点，不缩小图片，也不覆盖用户已有的环境变量。
        start.Environment.TryAdd(VULKAN_SUBMIT_LIMIT, VULKAN_NODES_PER_SUBMIT);
    }

    private void OnLog(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is { Length: > 0 }) Log?.Invoke(e.Data.Length > 1500 ? e.Data[..1500] : e.Data);
    }

    public async Task StopAsync()
    {
        // 先结束启动轮询，避免它继续访问已释放的 Process 或健康检查客户端。
        startupStopRequested = true;
        startupCancellation?.Cancel();
        await startupCompletion;
        var stopped_process = process;
        if (stopped_process is not null) await StopProcessAsync(stopped_process);
    }

    // 正常停止与 Dispose 兜底共用终止逻辑，只有异步停止需要等待进程退出。
    private static bool RequestProcessExit(Process stopped_process)
    {
        try
        {
            if (stopped_process.HasExited) return false;
            stopped_process.Kill(entireProcessTree: true);
            return true;
        }
        // 进程尚未启动或恰好在检查后退出时，不需要再发送终止命令。
        catch (InvalidOperationException) { return false; }
    }

    private async Task StopProcessAsync(Process stopped_process)
    {
        bool has_stopped = false;
        try
        {
            if (RequestProcessExit(stopped_process))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await stopped_process.WaitForExitAsync(timeout.Token);
            }
            has_stopped = true;
        }
        finally
        {
            // 终止失败时保留句柄，让调用者能够重试，并且不误报已经停止。
            if (has_stopped)
            {
                if (ReferenceEquals(process, stopped_process)) process = null;
                stopped_process.Dispose();
            }
        }
    }

    public void Stop()
    {
        var stopped_process = process;
        if (stopped_process == null) return;
        process = null;
        try { RequestProcessExit(stopped_process); }
        finally { stopped_process.Dispose(); }
    }

    public void Dispose()
    {
        try { Stop(); }
        finally { healthClient.Dispose(); }
    }
}
