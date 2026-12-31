using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace XiaomiOcr.Services;

internal sealed record BackendChoice(string ServerPath, string Device, string Name);

internal static class BackendDetection
{
    // 只探测应用自带目录和用户明确选择的 EXE，不从 PATH 搜索程序。
    internal static async Task<List<BackendChoice>> DetectAsync(string selected_path, Action<string> log,
        CancellationToken token)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "runtime");
        string[] paths = [selected_path, Path.Combine(root, "cuda", "llama-server.exe"),
            Path.Combine(root, "llama-server.exe"), Path.Combine(root, "cpu", "llama-server.exe")];
        var devices = new List<BackendChoice>();
        var cpu = new List<BackendChoice>();
        foreach (string path in paths.Where(File.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            cpu.Add(new BackendChoice(path, "none", "CPU"));
            try
            {
                string output = await ListDevicesAsync(path, token);
                devices.AddRange(ParseDevices(path, output));
            }
            catch (Exception error) when (error is Win32Exception or IOException or TimeoutException)
            {
                log($"设备探测失败，{path}，{error.Message}");
            }
        }
        if (cpu.Count == 0) throw new FileNotFoundException("未找到运行时，请安装或选择 llama-server.exe。");
        // CUDA 优先，其次是 Vulkan。无独立 CPU 包时也能用 GPU 包的 CPU 后端。
        var choices = devices.OrderBy(device => GetPriority(device)).ToList();
        choices.AddRange(cpu.OrderByDescending(item => Path.GetDirectoryName(item.ServerPath) == Path.Combine(root, "cpu")));
        return choices;
    }

    internal static int GetPriority(BackendChoice choice)
    {
        if (choice.Device.StartsWith("CUDA", StringComparison.Ordinal)) return 0;
        if (choice.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    internal static IEnumerable<BackendChoice> ParseDevices(string path, string output)
    {
        foreach (string line in output.Split('\n'))
        {
            var match = Regex.Match(line.Trim(), @"^(CUDA\d+|Vulkan\d+):\s+(.+)$");
            if (!match.Success) continue;
            string device = match.Groups[1].Value;
            string name = match.Groups[2].Value;
            if (Regex.IsMatch(name, "llvmpipe|lavapipe|SwiftShader|Microsoft Basic Render|software rasterizer",
                RegexOptions.IgnoreCase)) continue;
            yield return new BackendChoice(path, device, device + " " + name);
        }
    }

    private static async Task<string> ListDevicesAsync(string path, CancellationToken token)
    {
        var start = new ProcessStartInfo(path, "--list-devices")
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var probe = new Process { StartInfo = start };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        probe.Start();
        try
        {
            var output = probe.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = probe.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(output, errors, probe.WaitForExitAsync(deadline.Token)).WaitAsync(deadline.Token);
            if (probe.ExitCode != 0) throw new IOException($"设备列表退出码 {probe.ExitCode}");
            return await output + "\n" + await errors;
        }
        catch (OperationCanceledException)
        {
            if (!probe.HasExited) probe.Kill(entireProcessTree: true);
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("设备列表读取超时。");
        }
    }
}
