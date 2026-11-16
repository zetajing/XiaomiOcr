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
    private CancellationTokenSource? operation;
    private byte[]? imagePng;
    private BitmapSource? originalImage;
    private bool resultIsFormula;
    private readonly System.Windows.Threading.DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private bool previewReady;
    private bool closing;

    public MainWindow()
    {
        InitializeComponent();
        var settings = OcrSettings.Load();
        ServerPathBox.Text = settings.ServerPath; ModelPathBox.Text = settings.ModelPath;
        ProjectorPathBox.Text = settings.ProjectorPath; PortBox.Text = settings.Port.ToString();
        DeviceBox.SelectedIndex = settings.UseGpu ? 1 : 0;
        server.Log += message => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (closing) return;
            if (LogBox.Text.Length > 40000) LogBox.Text = LogBox.Text[^24000..];
            LogBox.AppendText(message + Environment.NewLine); LogBox.ScrollToEnd();
        }));
        RefreshControls();
        server.UnexpectedExit += () => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (closing) return;
            if (operation is null) StatusText.Text = "模型服务已退出，请查看日志后重新启动。";
            RefreshControls();
        }));
        previewTimer.Tick += async (_, _) => { previewTimer.Stop(); await UpdatePreviewAsync(); };
        ContentRendered += async (_, _) =>
        {
            await InitializePreviewAsync();
            if (Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() is { } imagePath && File.Exists(imagePath)) LoadImage(imagePath);
        };
    }

    private OcrSettings ReadSettings()
    {
        if (!int.TryParse(PortBox.Text, out int port) || port is < 1024 or > 65535)
            throw new InvalidOperationException("本机端口应为 1024 到 65535 之间的数字。");
        return new() { ServerPath = ServerPathBox.Text.Trim(), ModelPath = ModelPathBox.Text.Trim(),
            ProjectorPath = ProjectorPathBox.Text.Trim(), Port = port, UseGpu = DeviceBox.SelectedIndex == 1 };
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
    private void LoadImage(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 50 * 1024 * 1024) throw new InvalidOperationException("图片文件超过 50 MB，请先裁剪或压缩。");
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            SetImage(decoder.Frames[0], Path.GetFileName(path));
        }
        catch (Exception e) { ShowError(e); }
    }
    private void PasteImage(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } source) SetImage(source, "剪贴板截图");
            else if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList() is { Count: > 0 } files) LoadImage(files[0]!);
            else StatusText.Text = "剪贴板中没有图片，请先截图或复制图片文件。";
        }
        catch (Exception error) { ShowError(error); }
    }
    private void SetImage(BitmapSource source, string name)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0 || (long)source.PixelWidth * source.PixelHeight > 100_000_000)
            throw new InvalidOperationException("图片尺寸无效或超过一亿像素，请先裁剪。");
        originalImage = source.Clone(); originalImage.Freeze();
        var prepared = ImagePreparation.Prepare(originalImage, false, false);
        imagePng = prepared.Png;
        PreviewImage.Source = originalImage; EmptyHint.Visibility = Visibility.Collapsed;
        ImageInfo.Text = $"{name} · {source.PixelWidth} × {source.PixelHeight}";
        ResultBox.Clear(); ResultInfo.Text = "";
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
        if (operation is not null) return;
        operation = new(); RefreshControls(); StatusText.Text = "正在加载模型，首次启动可能需要几分钟…";
        try
        {
            var settings = ReadSettings(); settings.Save();
            await server.StartAsync(settings, operation.Token);
            StatusText.Text = "模型已就绪 · 仅监听本机 · 可以开始识别";
        }
        catch (OperationCanceledException) { StatusText.Text = "模型加载已取消或超时。"; }
        catch (Exception error) { ShowError(error); }
        finally { operation.Dispose(); operation = null; RefreshControls(); }
    }
    private async void Recognize(object sender, RoutedEventArgs e)
    {
        if (operation is not null) { operation.Cancel(); return; }
        if (imagePng is null || !server.IsRunning) { StatusText.Text = "请先选择图片并启动模型。"; return; }
        operation = new(); RefreshControls();
        StatusText.Text = "正在识别… CPU 处理整页图片可能较慢。"; ResultInfo.Text = "";
        var timer = Stopwatch.StartNew();
        try
        {
            OcrMode mode = (OcrMode)ModeBox.SelectedIndex;
            var input = ImagePreparation.Prepare(originalImage!, PrecisionBox.IsChecked == true, DarkBackgroundBox.IsChecked == true);
            resultIsFormula = mode == OcrMode.Formula;
            var result = await new OcrClient(http).RecognizeAsync(server.Port, input.Png, mode, operation.Token);
            ResultBox.Text = result.Text;
            ResultTabs.SelectedIndex = 0;
            ResultInfo.Text = $"{result.Text.Length} 字符 · {timer.Elapsed.TotalSeconds:F1} 秒";
            StatusText.Text = result.Truncated ? "结果达到输出上限，可能未完整识别。请裁剪图片后重试。" : $"识别完成 · 输入 {input.Width} × {input.Height}" + (input.Inverted ? " · 已转浅色底" : "") + " · 请核对公式符号";
        }
        catch (OperationCanceledException) { StatusText.Text = "识别已取消或超时；服务可能仍在结束当前任务。"; }
        catch (Exception error) { ShowError(error); }
        finally { operation.Dispose(); operation = null; RefreshControls(); }
    }
    private void StopServer(object sender, RoutedEventArgs e)
    {
        server.Stop(); StatusText.Text = "模型已停止，内存将随进程退出释放。"; RefreshControls();
    }
    private void RefreshControls()
    {
        bool busy = operation is not null;
        SettingsPanel.IsEnabled = !busy && !server.IsRunning;
        StartButton.IsEnabled = !busy && !server.IsRunning;
        StopButton.IsEnabled = !busy && server.IsRunning;
        RecognizeButton.IsEnabled = busy || (server.IsRunning && imagePng is not null);
        RecognizeButton.Content = busy ? "取消任务" : "开始识别";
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
    private void ShowError(Exception error) { if (!closing) StatusText.Text = error.Message; }
    private void ResultChanged(object sender, TextChangedEventArgs e)
    {
        if (ResultBox is null) return;
        previewTimer.Stop(); previewTimer.Start();
    }
    private async Task InitializePreviewAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(OcrSettings.DataDirectory, "PreviewCache"));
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
            PreviewError.Visibility = Visibility.Visible;
            PreviewError.Text = "排版预览未能启动。请确认已安装 Microsoft Edge WebView2 Runtime；识别原文仍可使用。\n" + error.Message;
        }
    }
    private async Task UpdatePreviewAsync()
    {
        if (!previewReady || closing) return;
        try
        {
            string parts = JsonSerializer.Serialize(MathText.Split(ResultBox.Text, resultIsFormula));
            await MathPreview.CoreWebView2.ExecuteScriptAsync("window.showResult(" + parts + ");");
        }
        catch (Exception error)
        {
            if (closing) return;
            PreviewError.Text = "排版未完成，请查看原文：" + error.Message;
            PreviewError.Visibility = Visibility.Visible;
        }
    }
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) operation?.Cancel();
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && operation is null && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        { PasteImage(sender, e); e.Handled = true; }
    }
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        closing = true; previewTimer.Stop(); operation?.Cancel(); server.Dispose(); http.Dispose(); MathPreview.Dispose();
        try { ReadSettings().Save(); } catch { /* Closing must always release the child process. */ }
    }
}
