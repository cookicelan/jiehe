using Jiehe.Algocade.Core;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;
using System.Text;
using System.Runtime.InteropServices;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed class RuntimeProcess : IAsyncDisposable
{
    static RuntimeProcess() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    [DllImport("kernel32.dll")] private static extern uint GetACP();
    public static string DecodeRuntimeLine(byte[] bytes,int fallbackCodePage)
    {
        try { return new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF').TrimEnd('\r'); }
        catch(DecoderFallbackException) { return Encoding.GetEncoding(fallbackCodePage).GetString(bytes).TrimEnd('\r'); }
    }
    private static async IAsyncEnumerable<string> ReadLinesAsync(Stream source)
    {
        int codePage=OperatingSystem.IsWindows()?(int)GetACP():65001;
        byte[] chunk=new byte[4096];using var line=new MemoryStream();int count;
        while((count=await source.ReadAsync(chunk))>0)
        {
            for(int i=0;i<count;i++)
            {
                if(chunk[i]==10){yield return DecodeRuntimeLine(line.ToArray(),codePage);line.SetLength(0);}
                else {line.WriteByte(chunk[i]);if(line.Length>1024*1024)throw new IOException("Runtime单行输出超过1MiB，已停止读取并报告异常。");}
            }
        }
        if(line.Length>0)yield return DecodeRuntimeLine(line.ToArray(),codePage);
    }
    private Process? process;
    private Task stdout = Task.CompletedTask, stderr = Task.CompletedTask;
    private Task? shutdown;
    private readonly Queue<string> errors = new();
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public Uri? Address { get; private set; }
    public event Action<string>? Message;
    public static ProcessStartInfo CreateStartInfo(string executable)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!
        };
        // .NET single-file native dependencies must be found beside the installed runtime, not beside our UI.
        info.Environment.TryGetValue("PATH", out var inheritedPath);
        info.Environment["PATH"] = info.WorkingDirectory + Path.PathSeparator + inheritedPath;
        return info;
    }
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
    public static Uri ParseReady(string line, string? expectedHash = null)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != "ALGOCADE_READY" || parts[2] != (expectedHash ?? WorkflowContract.Hash) ||
            !Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            uri.Host != "127.0.0.1" || uri.Port is < 1 or > 65535 || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Algocade 就绪地址或接口指纹不匹配，请使用与导出项目兼容的安装版本。");
        return uri;
    }
    public async Task StartAsync(string projectDirectory, CancellationToken ct, string? executable = null, string? archiveRoot = null, WorkflowProfile? profile = null)
    {
        if (process is not null) throw new InvalidOperationException("运行进程只能启动一次。");
        // Model paths belong to the authored workflow. Algocade resolves and validates them;
        // requiring a historical filename here prevents a valid renamed model from ever loading.
        foreach (var asset in new[] { profile?.Workflow ?? WorkflowContract.Workflow, "捷和电机.bnproj" })
            if (!File.Exists(Path.Combine(projectDirectory, asset))) throw new FileNotFoundException("AlgocadeProject 缺少必要资源。", asset);
        var info = CreateStartInfo(ResolveExecutable(executable));
        foreach (var arg in new[] { "--workflow-runtime", "--project", Path.GetFullPath(projectDirectory), "--workflow", profile?.Workflow ?? WorkflowContract.Workflow })
            info.ArgumentList.Add(arg);
        if (archiveRoot is not null) { info.ArgumentList.Add("--archive-root"); info.ArgumentList.Add(Path.GetFullPath(archiveRoot)); }
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.ThrowIfCancellationRequested();
        process = Process.Start(info) ?? throw new IOException("无法启动 Algocade。");
        stdout = Task.Run(async () =>
        {
            try
            {
                await foreach (string line in ReadLinesAsync(process.StandardOutput.BaseStream))
                {
                    if (!line.StartsWith("ALGOCADE_READY ", StringComparison.Ordinal)) { Message?.Invoke("Runtime stdout: " + line.Replace(Token, "[redacted]")); continue; }
                    try { ready.TrySetResult(ParseReady(line, profile?.Hash)); }
                    catch (Exception ex) { ready.TrySetException(ex); }
                }
                ready.TrySetException(new IOException("Algocade 在就绪前关闭了输出。"));
            }
            catch (Exception ex) { ready.TrySetException(ex); throw; }
        });
        stderr = Task.Run(async () =>
        {
            await foreach (string line in ReadLinesAsync(process.StandardError.BaseStream))
            {
                string safe = line.Replace(Token, "[redacted]");
                lock (errors) { if (errors.Count >= 20) errors.Dequeue(); errors.Enqueue(safe); }
                Message?.Invoke("Runtime stderr: " + safe);
            }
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
