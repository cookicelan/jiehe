using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Svm;

public sealed class SvmInferenceService(string? python, string packageDirectory) : ISvmInference
{
    private readonly SemaphoreSlim gate = new(1);
    private Process? process;
    private string? loadedModelPath;
    private Task? stderr;
    private readonly Queue<string> stderrTail = new();
    public Task<SvmResult> InferAsync(double[] forward, double[] reverse, double sampleRate, CancellationToken ct)
        => InferAsync(forward, reverse, sampleRate, "", ct);
    public async Task<SvmResult> InferAsync(double[] forward, double[] reverse, double sampleRate, string modelPath, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (forward.Length == 0 || reverse.Length == 0 || sampleRate <= 0 || !double.IsFinite(sampleRate)) throw new ArgumentException("综合指标分类 需要完整正反转波形。");
            string resolvedModel = Path.GetFullPath(string.IsNullOrEmpty(modelPath) ? Path.Combine(packageDirectory, "models", "model.joblib") : modelPath);
            if (!File.Exists(resolvedModel)) throw new FileNotFoundException("综合指标分类模型文件不存在。", resolvedModel);
            if (process is not null && (process.HasExited || !string.Equals(loadedModelPath, resolvedModel, StringComparison.OrdinalIgnoreCase))) await ResetAsync().ConfigureAwait(false);
            if (process is null || process.HasExited) await StartAsync(resolvedModel, ct).ConfigureAwait(false);
            var id = Guid.NewGuid().ToString("N");
            var request = JsonSerializer.Serialize(new { id, sample_rate = sampleRate,
                forward = Convert.ToBase64String(MemoryMarshal.AsBytes(forward.AsSpan())), reverse = Convert.ToBase64String(MemoryMarshal.AsBytes(reverse.AsSpan())) });
            await process!.StandardInput.WriteLineAsync(request.AsMemory(), ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            var line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new IOException("综合指标分类 服务提前退出。");
            using var response = JsonDocument.Parse(line);
            var value = response.RootElement;
            if (value.GetProperty("id").GetString() != id) throw new InvalidDataException("综合指标分类 返回任务身份不匹配。");
            if (!value.GetProperty("ok").GetBoolean()) throw new IOException(value.GetProperty("error").GetString());
            var label = value.GetProperty("result").GetString();
            if (label is not ("OK" or "NG")) throw new InvalidDataException("综合指标分类 判定无效。");
            double score = value.GetProperty("score").GetDouble();
            double[] thresholds = value.GetProperty("thresholds").EnumerateArray().Select(x => x.GetDouble()).ToArray();
            if (!double.IsFinite(score) || thresholds.Length != 5 || thresholds.Any(x => !double.IsFinite(x)) ||
                thresholds.Zip(thresholds.Skip(1)).Any(x => x.First > x.Second)) throw new InvalidDataException("综合指标分类分数或六段阈值无效。");
            int band = thresholds.Count(x => score > x);
            string[] bands = ["高置信OK", "倾向OK", "弱倾向OK", "弱倾向NG", "倾向NG", "高置信NG"];
            string detail = value.GetProperty("band").GetString() ?? "";
            if (detail != bands[band] || (label == "OK") != (band < 3)) throw new InvalidDataException("综合指标分类六段等级与分数/判定不一致。");
            return new SvmResult(label == "OK", score, detail) { Thresholds = thresholds };
        }
        catch (Exception ex)
        {
            try { await ResetAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(ex, cleanup); }
            if (ex is OperationCanceledException) throw;
            string tail;lock(stderrTail)tail=string.Join(Environment.NewLine,stderrTail);
            throw new IOException("综合指标分类推理失败："+ex.Message+(tail.Length==0?"":Environment.NewLine+tail),ex);
        }
        finally { gate.Release(); }
    }
    private async Task StartAsync(string modelPath, CancellationToken ct)
    {
        var script = Path.Combine(packageDirectory, "memory_service.py");
        if (!File.Exists(script)) throw new FileNotFoundException("缺少 SvmRuntime 服务文件。", script);
        string executable=python??ResolvePython(packageDirectory);
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = packageDirectory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false) };
        // The embedded interpreter ignores PYTHON* environment variables; force the pipe protocol explicitly.
        if(File.Exists(Path.Combine(Path.GetDirectoryName(executable)!,"python310._pth")))info.ArgumentList.Add("-I");
        info.ArgumentList.Add("-X"); info.ArgumentList.Add("utf8"); info.ArgumentList.Add("-B");
        info.ArgumentList.Add("-u"); info.ArgumentList.Add(script);
        info.ArgumentList.Add("--model"); info.ArgumentList.Add(modelPath);
        foreach (var key in new[] { "OMP_NUM_THREADS", "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS" }) info.Environment[key] = "1";
        info.Environment["PYTHONUTF8"] = "1";
        process = Process.Start(info) ?? throw new IOException("无法启动 综合指标分类 服务。");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
        var owned = process;
        lock(stderrTail)stderrTail.Clear();
        stderr = Task.Run(async () =>
        {
            while (await owned.StandardError.ReadLineAsync().ConfigureAwait(false) is {} line)
                lock(stderrTail){if(stderrTail.Count>=20)stderrTail.Dequeue();stderrTail.Enqueue(line);}
        });
        // A freshly copied Windows runtime may need extra time for its first scientific-library imports.
        // The caller still owns the complete inference deadline and cancellation.
        string? line;
        try { line = await process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false); }
        catch (TimeoutException ex) { throw new IOException("综合指标分类服务45秒内未就绪，请检查Python运行环境及错误日志。", ex); }
        using var ready = JsonDocument.Parse(line ?? throw new IOException("综合指标分类 服务未就绪。"));
        if (!ready.RootElement.GetProperty("ready").GetBoolean()) throw new IOException("综合指标分类 模型初始化失败。");
        loadedModelPath = modelPath;
    }
    private async Task ResetAsync()
    {
        var owned = process; process = null; loadedModelPath = null;
        if (owned is null) return;
        try { owned.StandardInput.Close(); if (!owned.HasExited) owned.Kill(entireProcessTree: true); await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        finally { if (stderr is not null) await stderr.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); owned.Dispose(); }
    }
    public static string ResolvePython(string packageDirectory)
    {
        string? configured = Environment.GetEnvironmentVariable("JIEHE_SVM_PYTHON");
        if (!string.IsNullOrEmpty(configured)) return RequirePython(configured);
        string bundled = Path.Combine(packageDirectory, "Python", "python.exe");
        if (File.Exists(bundled)) return bundled;
        if (OperatingSystem.IsWindows())
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            {
                using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var key = root.OpenSubKey(@"SOFTWARE\Python\PythonCore\3.10\InstallPath");
                string? executable = key?.GetValue("ExecutablePath") as string;
                if (string.IsNullOrEmpty(executable) && key?.GetValue("") is string folder) executable = Path.Combine(folder, "python.exe");
                if (!string.IsNullOrEmpty(executable) && File.Exists(executable)) return RequirePython(executable);
            }
        throw new FileNotFoundException("综合指标分类运行环境未找到：需要SvmRuntime/Python中的运行时，或已安装的64位Python 3.10及SvmRuntime/requirements.txt依赖。");
    }
    private static string RequirePython(string path) => Path.IsPathFullyQualified(path) && File.Exists(path) ? path
        : throw new FileNotFoundException("综合指标分类 Python配置必须是存在的绝对路径。", path);
    public async ValueTask DisposeAsync() { await gate.WaitAsync().ConfigureAwait(false); try { await ResetAsync().ConfigureAwait(false); } finally { gate.Release(); } }
}
