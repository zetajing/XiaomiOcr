using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using XiaomiOcr.Services;

namespace XiaomiOcr;

public partial class MainWindow : Window
{
    private readonly ServerController server = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly OcrClient ocrClient;
    private CancellationTokenSource? operation;
    private Task operationCompletion = Task.CompletedTask;
    private Task previewInitialization = Task.CompletedTask;
    private Task previewTask = Task.CompletedTask;
    private BitmapSource? originalImage;
    private bool resultIsFormula;
    private readonly System.Windows.Threading.DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private bool previewReady;
    private bool closing;
    private bool closeReady;
    private const int MAX_DISPLAYED_LOG_CHARACTERS = 40_000;
    private readonly LogBuffer logBuffer = new();
    private readonly System.Windows.Threading.DispatcherTimer logTimer = new()
        { Interval = TimeSpan.FromMilliseconds(200) };

    public MainWindow()
    {
        ocrClient = new OcrClient(http);
        InitializeComponent();
        var settings = OcrSettings.Load();
        ServerPathBox.Text = settings.ServerPath; ModelPathBox.Text = settings.ModelPath;
        ProjectorPathBox.Text = settings.ProjectorPath; PortBox.Text = settings.Port.ToString();
        if (settings.AutoBackend)
            DeviceBox.SelectedItem = AutoMode;
        else if (settings.UseGpu)
            DeviceBox.SelectedItem = settings.UseGpuForVision ? GpuVisionMode : GpuLanguageMode;
        server.Log += logBuffer.Append;
        logTimer.Tick += (_, _) => FlushServerLogs();
        logTimer.Start();
        RefreshControls();
        server.UnexpectedExit += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (closing) return;
            if (operation is null)
                StatusText.Text = GpuVisionMode.IsSelected
                    ? "模型服务已退出，可切换到 GPU（CPU 处理图片）后重新启动。"
                    : "模型服务已退出，请查看日志后重新启动。";
            RefreshControls();
        }));
        previewTimer.Tick += async (_, _) => { previewTimer.Stop(); await UpdatePreviewAsync(); };
        ContentRendered += async (_, _) =>
        {
            await (previewInitialization = InitializePreviewAsync());
            if (!closing && Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() is { } imagePath && File.Exists(imagePath)) LoadImage(imagePath);
        };
    }

    private void FlushServerLogs()
    {
        if (closing) return;
        string batch = logBuffer.Drain();
        if (batch.Length == 0) return;
        int retained_length = Math.Max(0, MAX_DISPLAYED_LOG_CHARACTERS - batch.Length);
        if (LogBox.Text.Length > retained_length)
            LogBox.Text = LogBox.Text[^retained_length..];
        LogBox.AppendText(batch);
        LogBox.ScrollToEnd();
    }

    private OcrSettings ReadSettings()
    {
        if (!int.TryParse(PortBox.Text, out int port) || port is < 1024 or > 65535)
            throw new InvalidOperationException("本机端口应为 1024 到 65535 之间的数字。");
        return new()
        {
            ServerPath = ServerPathBox.Text.Trim(),
            ModelPath = ModelPathBox.Text.Trim(),
            ProjectorPath = ProjectorPathBox.Text.Trim(),
            Port = port,
            AutoBackend = AutoMode.IsSelected,
            UseGpu = GpuLanguageMode.IsSelected || GpuVisionMode.IsSelected,
            UseGpuForVision = GpuVisionMode.IsSelected
        };
    }

    private static string? PickFile(string title, string filter)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
    private void SelectServer(object sender, RoutedEventArgs e) { if (PickFile("选择 llama-server.exe", "推理程序|llama-server.exe|EXE 文件|*.exe") is { } file) ServerPathBox.Text = file; }
    private void SelectProjector(object sender, RoutedEventArgs e) { if (PickFile("选择配套视觉投影", "GGUF 模型|*.gguf") is { } file) ProjectorPathBox.Text = file; }
    private void SelectModel(object sender, RoutedEventArgs e)
    {
        if (PickFile("选择 Xiaomi OCR 模型", "GGUF 模型|*.gguf") is not { } file) return;
        ModelPathBox.Text = file;
        var companion = Path.Combine(Path.GetDirectoryName(file)!, "Xiaomi-OCR-0.mmproj-bf16.gguf");
        if (File.Exists(companion)) ProjectorPathBox.Text = companion;
    }
    private void OpenImage(object sender, RoutedEventArgs e)
    {
        if (PickFile("选择待识别图片", "图片|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp|所有文件|*.*") is { } file) LoadImage(file);
    }
    private async void LoadImage(string path)
    {
        await RunOperationAsync(async cancellation_token =>
        {
            StatusText.Text = "正在读取图片…";
            var loaded_image = await ImagePreparation.LoadAsync(path, cancellation_token);
            if (!closing) SetImage(loaded_image, Path.GetFileName(path));
        }, "读取图片已取消。");
    }
    private async void PasteImage(object sender, RoutedEventArgs e)
    {
        if (closing || operation is not null) return;
        try
        {
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } source)
            {
                source.Freeze();
                await RunOperationAsync(async cancellation_token =>
                {
                    var loaded_image = await ImagePreparation.ResizeAsync(source, cancellation_token);
                    if (!closing) SetImage(loaded_image, "剪贴板截图");
                }, "读取图片已取消。");
            }
            else if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList() is { Count: > 0 } files) LoadImage(files[0]!);
            else StatusText.Text = "剪贴板中没有图片，请先截图或复制图片文件。";
        }
        catch (Exception error) { ShowError(error); }
    }
    private void SetImage(LoadedImage image, string name)
    {
        // 选图时仅保存缩小且已冻结的位图，识别时才按用户选项编码一次 PNG。
        originalImage = image.Bitmap;
        PreviewImage.Source = originalImage; EmptyHint.Visibility = Visibility.Collapsed;
        ImageInfo.Text = $"{name} · {image.OriginalWidth} × {image.OriginalHeight}";
        ResultBox.Clear(); ResultInfo.Text = "";
        if (ocrClient.NeedsServerRestart && server.IsRunning)
            StatusText.Text = "图片已准备好；后端状态未确认，请停止模型后重新启动。";
        else
            StatusText.Text = server.IsRunning ? "图片已准备好，可以开始识别。" : "图片已准备好，请启动模型。";
        RefreshControls();
    }
    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = operation is null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true;
    }
    private void OnDrop(object sender, DragEventArgs e)
    {
        if (operation is null && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) LoadImage(files[0]);
    }
    private async void StartServer(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync(async cancellation_token =>
        {
            StatusText.Text = "正在加载模型，首次启动可能需要几分钟…";
            var settings = ReadSettings(); settings.Save();
            await server.StartAsync(settings, cancellation_token);
            ocrClient.ConfirmServerRestarted();
            if (!closing) StatusText.Text = $"模型已就绪 · {server.ActiveBackend} · 仅监听本机";
        }, "模型加载已取消。");
    }
    private async void Recognize(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        if (operation is not null) { CancelOperation(); return; }
        if (ocrClient.NeedsServerRestart && server.IsRunning)
        {
            StatusText.Text = "后端状态未确认，请停止模型后重新启动。";
            return;
        }
        if (originalImage is null || !server.IsRunning) { StatusText.Text = "请先选择图片并启动模型。"; return; }
        await RunOperationAsync(async cancellation_token =>
        {
            StatusText.Text = $"正在识别… {server.ActiveBackend}";
            var timer = Stopwatch.StartNew();
            OcrMode mode = (OcrMode)ModeBox.SelectedIndex;
            var input = await ImagePreparation.PrepareAsync(originalImage, PrecisionBox.IsChecked == true,
                DarkBackgroundBox.IsChecked == true, cancellation_token);
            cancellation_token.ThrowIfCancellationRequested();
            var result = await RecognizeWithProgressAsync(input, mode, cancellation_token);
            if (closing) return;
            resultIsFormula = mode == OcrMode.Formula;
            ResultBox.Text = result.Text;
            ResultTabs.SelectedIndex = 0;
            ResultInfo.Text = $"{result.Text.Length} 字符 · {timer.Elapsed.TotalSeconds:F1} 秒";
            StatusText.Text = result.Truncated ? "结果达到输出上限，可能未完整识别。请裁剪图片后重试。" : $"识别完成 · 输入 {input.Width} × {input.Height}" + (input.Inverted ? " · 已转浅色底" : "") + " · 请核对公式符号";
        }, "识别已取消。");
    }

    private async Task<OcrResult> RecognizeWithProgressAsync(PreparedImage input, OcrMode mode,
        CancellationToken cancellation_token)
    {
        // 临时显示原文，识别成功后才替换可编辑结果并触发排版。
        ResultTabs.Visibility = Visibility.Collapsed;
        StreamingText.Visibility = Visibility.Visible;
        CopyButton.IsEnabled = ExportButton.IsEnabled = false;
        bool is_active = true;
        int received = 0;
        string previous_info = ResultInfo.Text;
        ResultInfo.Text = "正在处理图片…";
        var progress = new Progress<string>(chunk =>
        {
            if (!is_active || closing || cancellation_token.IsCancellationRequested) return;
            StreamingText.AppendText(chunk);
            StreamingText.ScrollToEnd();
            received += chunk.Length;
            ResultInfo.Text = $"已收到 {received} 字符";
            StatusText.Text = "正在识别，完成后自动排版…";
        });
        try
        {
            return await ocrClient.RecognizeAsync(server.Port, input.Png, mode, cancellation_token, progress);
        }
        finally
        {
            // 已经排入 Dispatcher 的进度回调可能晚于任务结束。
            is_active = false;
            StreamingText.Clear();
            StreamingText.Visibility = Visibility.Collapsed;
            ResultTabs.Visibility = Visibility.Visible;
            ResultInfo.Text = previous_info;
            CopyButton.IsEnabled = ExportButton.IsEnabled = true;
        }
    }

    private void CancelOperation()
    {
        if (operation is null) return;
        operation.Cancel();
        if (!closing) StatusText.Text = "正在结束当前请求，请稍候…";
        RefreshControls();
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action, string canceled_message,
        [System.Runtime.CompilerServices.CallerMemberName] string operation_name = "")
    {
        if (closing || operation is not null) return;
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operation = cancellation;
        operationCompletion = completion.Task;
        RefreshControls();
        try { await action(cancellation.Token); }
        catch (OperationCanceledException error)
        {
            if (cancellation.IsCancellationRequested)
            {
                LocalLog.Default.Write(operation_name + (closing ? "：关闭窗口时取消" : "：用户取消"));
                if (!closing) StatusText.Text = canceled_message + GetRestartHint();
            }
            else
            {
                LocalLog.Default.Write(operation_name + "：操作超时", error);
                if (!closing) StatusText.Text = "操作超时，请查看本地日志。" + GetRestartHint();
            }
        }
        catch (Exception error) { ShowError(error, operation_name); }
        finally
        {
            operation = null;
            if (!closing) RefreshControls();
            completion.SetResult();
        }
    }
    private async void StopServer(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync(async cancellation_token =>
        {
            await server.StopAsync();
            if (!closing) StatusText.Text = "模型已停止，内存已释放。";
        }, "停止模型已取消。");
    }
    private void RefreshControls()
    {
        if (closing) return;
        bool busy = operation is not null;
        SettingsPanel.IsEnabled = !busy && !server.IsRunning;
        StartButton.IsEnabled = !busy && !server.IsRunning;
        StopButton.IsEnabled = !busy && server.IsRunning;
        bool is_canceling = operation?.IsCancellationRequested == true;
        RecognizeButton.IsEnabled = busy ? !is_canceling
            : server.IsRunning && originalImage is not null && !ocrClient.NeedsServerRestart;
        if (is_canceling) RecognizeButton.Content = "正在结束任务…";
        else if (busy) RecognizeButton.Content = "取消任务";
        else if (ocrClient.NeedsServerRestart && server.IsRunning) RecognizeButton.Content = "等待停止模型";
        else RecognizeButton.Content = "开始识别";
        OpenButton.IsEnabled = PasteButton.IsEnabled = ModeBox.IsEnabled = PrecisionBox.IsEnabled = DarkBackgroundBox.IsEnabled = !busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
    private void CopyResult(object sender, RoutedEventArgs e)
    {
        try { if (!string.IsNullOrEmpty(ResultBox.Text)) { Clipboard.SetText(ResultBox.Text); StatusText.Text = "识别结果已复制。"; } }
        catch (Exception error) { ShowError(error); }
    }
    private void SaveResult(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ResultBox.Text)) { StatusText.Text = "还没有可导出的识别结果。"; return; }
        var dialog = new SaveFileDialog { Filter = "文本文件|*.txt|Markdown|*.md", FileName = "OCR结果", FilterIndex = ModeBox.SelectedIndex == 1 ? 2 : 1 };
        try { if (dialog.ShowDialog() == true) { File.WriteAllText(dialog.FileName, ResultBox.Text, new System.Text.UTF8Encoding(false)); StatusText.Text = "文件已导出。"; } }
        catch (Exception error) { ShowError(error); }
    }
    private string GetRestartHint()
    {
        if (!ocrClient.NeedsServerRestart) return "";
        if (!server.IsRunning) return " 模型服务已退出，请重新启动。";
        return " 后端状态未确认，请停止模型后重新启动。";
    }

    private void ShowError(Exception error,
        [System.Runtime.CompilerServices.CallerMemberName] string operation_name = "")
    {
        bool has_logged = LocalLog.Default.Write(operation_name, error);
        if (closing) return;
        string hint = GetRestartHint();
        if (GpuVisionMode.IsSelected && operation_name == nameof(Recognize) && ocrClient.NeedsServerRestart)
            hint = server.IsRunning
                ? " 可停止模型，切换到 GPU（CPU 处理图片）后重新启动。"
                : " 模型服务已退出，可切换到 GPU（CPU 处理图片）后重新启动。";
        StatusText.Text = error.Message + hint
            + (has_logged ? " 详细错误已写入本地日志。" : " 本地日志写入失败，请检查磁盘空间或目录权限。");
    }
    private void ResultChanged(object sender, TextChangedEventArgs e)
    {
        if (ResultBox is null || closing) return;
        previewTimer.Stop(); previewTimer.Start();
    }
    private async Task InitializePreviewAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(OcrSettings.DataDirectory, "PreviewCache"));
            if (closing) return;
            await MathPreview.EnsureCoreWebView2Async(environment);
            if (closing) return;
            var core = MathPreview.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.SetVirtualHostNameToFolderMapping("ocr.preview", Path.Combine(AppContext.BaseDirectory, "Assets", "katex"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.NavigationStarting += (_, e) => { if (e.Uri != "https://ocr.preview/preview.html") e.Cancel = true; };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.NavigationCompleted += async (_, e) => { previewReady = e.IsSuccess; if (previewReady) await UpdatePreviewAsync(); };
            core.Navigate("https://ocr.preview/preview.html");
        }
        catch (Exception error)
        {
            LocalLog.Default.Write("初始化排版预览失败", error);
            if (closing) return;
            PreviewError.Visibility = Visibility.Visible;
            PreviewError.Text = "排版预览未能启动。请确认已安装 Microsoft Edge WebView2 Runtime；识别原文仍可使用。\n" + error.Message;
        }
    }
    private Task UpdatePreviewAsync()
    {
        if (!previewReady || closing) return previewTask;
        return previewTask = RenderPreviewAsync(previewTask);
    }

    private async Task RenderPreviewAsync(Task previous_task)
    {
        await previous_task;
        if (!previewReady || closing) return;
        try
        {
            string text = JsonSerializer.Serialize(ResultBox.Text);
            await MathPreview.CoreWebView2.ExecuteScriptAsync("window.showDocument(" + text + ","
                + (resultIsFormula ? "true" : "false") + ");");
        }
        catch (Exception error)
        {
            LocalLog.Default.Write("更新排版预览失败", error);
            if (closing) return;
            PreviewError.Text = "排版未完成，请查看原文：" + error.Message;
            PreviewError.Visibility = Visibility.Visible;
        }
    }
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CancelOperation();
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && operation is null && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        { PasteImage(sender, e); e.Handled = true; }
    }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closeReady) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        IsEnabled = false;
        previewTimer.Stop();
        operation?.Cancel();
        logTimer.Stop();
        // 保持 Dispatcher 运转，等待取消后的续体及 WebView 调用结束，再释放它们使用的资源。
        try
        {
            // 即使没有待处理任务，也必须先退出本轮 Closing 事件，才能再次调用 Close。
            await Task.Yield();
            await Task.WhenAll(operationCompletion, previewInitialization, previewTask)
                .WaitAsync(TimeSpan.FromSeconds(15));
            await server.StopAsync();
            server.Dispose();
            http.Dispose();
            MathPreview.Dispose();
            try { ReadSettings().Save(); }
            catch (Exception error) { LocalLog.Default.Write("退出时保存设置失败", error); }
            closeReady = true;
            Close();
        }
        catch (Exception error)
        {
            LocalLog.Default.Write("关闭程序失败", error);
            closing = false;
            logTimer.Start();
            IsEnabled = true;
            StatusText.Text = "关闭失败，请重试：" + error.Message;
        }
    }
}
