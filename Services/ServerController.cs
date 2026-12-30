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
    public int Port { get; private set; }
    public event Action<string>? Log;
    public event Action? UnexpectedExit;

    public async Task StartAsync(OcrSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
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
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] args = ["-m", Path.GetFullPath(settings.ModelPath), "--mmproj", Path.GetFullPath(settings.ProjectorPath),
            "--host", "127.0.0.1", "--port", settings.Port.ToString(), "--alias", "xiaomi-ocr",
            "-c", OcrSettings.ContextSize.ToString(), "-np", "1", "-ngl", settings.UseGpu ? "99" : "0",
            "--jinja", "--chat-template-kwargs", "{\"enable_thinking\":false}"];
        foreach (string arg in args) start.ArgumentList.Add(arg);
        ConfigureVision(start, settings);
        process = new Process { StartInfo = start };
        var launchedProcess = process;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        startupCancellation = deadline;
        startupStopRequested = false;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        startupCompletion = completion.Task;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => { if (ReferenceEquals(process, launchedProcess)) UnexpectedExit?.Invoke(); };
        process.OutputDataReceived += OnLog;
        process.ErrorDataReceived += OnLog;
        Port = settings.Port;
        try
        {
            launchedProcess.Start();
            launchedProcess.BeginOutputReadLine(); launchedProcess.BeginErrorReadLine();
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (launchedProcess.HasExited) throw new InvalidOperationException($"服务启动失败（退出码 {launchedProcess.ExitCode}）。请检查日志，确认运行时支持 Qwen3.5 和配套视觉文件。");
                try
                {
                    using var response = await healthClient.GetAsync($"http://127.0.0.1:{Port}/health", deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(500, deadline.Token);
            }
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && !startupStopRequested)
        {
            await StopProcessAsync(launchedProcess);
            throw new TimeoutException("模型加载超时（5 分钟），请检查模型与运行时。", error);
        }
        catch { await StopProcessAsync(launchedProcess); throw; }
        finally
        {
            startupCancellation = null;
            completion.SetResult();
        }
    }

    internal static void ConfigureVision(ProcessStartInfo start, OcrSettings settings)
    {
        if (!settings.UseGpu || !settings.UseGpuForVision)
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

    private async Task StopProcessAsync(Process stopped_process)
    {
        bool has_stopped = false;
        try
        {
            // Start 失败时 Process 尚未关联系统进程，无需执行终止操作。
            try { _ = stopped_process.Id; }
            catch (InvalidOperationException) { has_stopped = true; return; }
            if (!stopped_process.HasExited)
            {
                stopped_process.Kill(entireProcessTree: true);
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
        var stoppedProcess = process;
        process = null;
        if (stoppedProcess is null) return;
        try { if (!stoppedProcess.HasExited) stoppedProcess.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        finally { stoppedProcess.Dispose(); }
    }
    public void Dispose() { Stop(); healthClient.Dispose(); }
}
