using Jiehe.Algocade.Core;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed class RuntimeProcess : IAsyncDisposable
{
    private Process? process;
    private Task stdout = Task.CompletedTask, stderr = Task.CompletedTask;
    private Task? shutdown;
    private readonly Queue<string> errors = new();
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public Uri? Address { get; private set; }
    public static string ResolveExecutable(string? explicitPath = null)
    {
        var value = explicitPath ?? Environment.GetEnvironmentVariable("ALGOCADE_RUNTIME");
        if (value is null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Algocade 联调需要 Windows。");
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Boray Technology\Algocade");
            var folder = key?.GetValue("InstallFolder") as string;
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                throw new FileNotFoundException("未检测到 Algocade 安装，请安装或修复 Algocade。");
            value = Path.Combine(folder, "Algocade.exe");
        }
        if (!Path.IsPathFullyQualified(value) || !File.Exists(value))
            throw new FileNotFoundException("Algocade 可执行文件配置无效（不回退到其他安装）。", value);
        return value;
    }
    public static Uri ParseReady(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != "ALGOCADE_READY" || parts[2] != WorkflowContract.Hash ||
            !Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            uri.Host != "127.0.0.1" || uri.Port is < 1 or > 65535 || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Algocade 就绪地址或接口指纹不匹配，请使用与导出项目兼容的安装版本。");
        return uri;
    }
    public async Task StartAsync(string projectDirectory, CancellationToken ct, string? executable = null, string? archiveRoot = null)
    {
        if (process is not null) throw new InvalidOperationException("运行进程只能启动一次。");
        foreach (var asset in new[] { WorkflowContract.Workflow, "捷和电机.bnproj", "model.raw-rgb.onnx" })
            if (!File.Exists(Path.Combine(projectDirectory, asset))) throw new FileNotFoundException("AlgocadeProject 缺少必要资源。", asset);
        var info = new ProcessStartInfo(ResolveExecutable(executable))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var arg in new[] { "--workflow-runtime", "--project", Path.GetFullPath(projectDirectory), "--workflow", WorkflowContract.Workflow })
            info.ArgumentList.Add(arg);
        if (archiveRoot is not null) { info.ArgumentList.Add("--archive-root"); info.ArgumentList.Add(Path.GetFullPath(archiveRoot)); }
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.ThrowIfCancellationRequested();
        process = Process.Start(info) ?? throw new IOException("无法启动 Algocade。");
        stdout = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (!line.StartsWith("ALGOCADE_READY ", StringComparison.Ordinal)) continue;
                    try { ready.TrySetResult(ParseReady(line)); }
                    catch (Exception ex) { ready.TrySetException(ex); }
                }
                ready.TrySetException(new IOException("Algocade 在就绪前关闭了输出。"));
            }
            catch (Exception ex) { ready.TrySetException(ex); throw; }
        });
        stderr = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
                lock (errors) { if (errors.Count >= 20) errors.Dequeue(); errors.Enqueue(line.Replace(Token, "[redacted]")); }
        });
        await process.StandardInput.WriteLineAsync(Token.AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
        Address = await ready.Task.WaitAsync(TimeSpan.FromSeconds(40), ct);
    }
    public ValueTask DisposeAsync()
    {
        lock (errors) return new ValueTask(shutdown ??= CloseAsync());
    }
    private async Task CloseAsync()
    {
        if (process is null) return;
        List<Exception> failures = [];
        try { process.StandardInput.Close(); } catch (Exception ex) { failures.Add(ex); }
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
        catch (TimeoutException)
        {
            failures.Add(new IOException("Algocade 退出超时，已尝试强制终止；设备清理未确认。"));
            try { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { failures.Add(ex); }
        }
        catch (Exception ex) { failures.Add(ex); }
        try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { failures.Add(ex); }
        if (process.HasExited && process.ExitCode != 0)
            failures.Add(new IOException($"Algocade 异常退出 ({process.ExitCode})，设备清理未确认。" + string.Join("\n", errors)));
        process.Dispose();
        if (failures.Count > 0) throw new AggregateException(failures);
    }
}
