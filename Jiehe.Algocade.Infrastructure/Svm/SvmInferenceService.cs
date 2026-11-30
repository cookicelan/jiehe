using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Svm;

public sealed class SvmInferenceService(string python, string packageDirectory) : ISvmInference
{
    private readonly SemaphoreSlim gate = new(1);
    private Process? process;
    private Task? stderr;
    public async Task<SvmResult> InferAsync(double[] forward, double[] reverse, double sampleRate, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (forward.Length == 0 || reverse.Length == 0 || sampleRate <= 0 || !double.IsFinite(sampleRate)) throw new ArgumentException("综合指标分类 需要完整正反转波形。");
            if (process is null || process.HasExited) await StartAsync(ct).ConfigureAwait(false);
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
            return new SvmResult(label == "OK", value.GetProperty("score").GetDouble(), value.GetProperty("band").GetString() ?? "");
        }
        catch { await ResetAsync().ConfigureAwait(false); throw; }
        finally { gate.Release(); }
    }
    private async Task StartAsync(CancellationToken ct)
    {
        var script = Path.Combine(packageDirectory, "memory_service.py");
        if (!File.Exists(script) || !File.Exists(Path.Combine(packageDirectory, "models", "model.joblib"))) throw new FileNotFoundException("缺少 SvmRuntime 模型或服务文件。");
        var info = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = packageDirectory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false) };
        info.ArgumentList.Add("-u"); info.ArgumentList.Add(script);
        foreach (var key in new[] { "OMP_NUM_THREADS", "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS" }) info.Environment[key] = "1";
        info.Environment["PYTHONUTF8"] = "1";
        process = Process.Start(info) ?? throw new IOException("无法启动 综合指标分类 服务。");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
        var owned = process;
        stderr = Task.Run(async () => { while (await owned.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } });
        var line = await process.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        using var ready = JsonDocument.Parse(line ?? throw new IOException("综合指标分类 服务未就绪。"));
        if (!ready.RootElement.GetProperty("ready").GetBoolean()) throw new IOException("综合指标分类 模型初始化失败。");
    }
    private async Task ResetAsync()
    {
        var owned = process; process = null;
        if (owned is null) return;
        try { owned.StandardInput.Close(); if (!owned.HasExited) owned.Kill(entireProcessTree: true); await owned.WaitForExitAsync().ConfigureAwait(false); }
        finally { if (stderr is not null) await stderr.ConfigureAwait(false); owned.Dispose(); }
    }
    public async ValueTask DisposeAsync() { await gate.WaitAsync().ConfigureAwait(false); try { await ResetAsync().ConfigureAwait(false); } finally { gate.Release(); } }
}
