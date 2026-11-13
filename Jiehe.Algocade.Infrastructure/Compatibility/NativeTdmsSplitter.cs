using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Infrastructure.Svm;

namespace Jiehe.Algocade.Infrastructure.Compatibility;

public static class NativeTdmsSplitter
{
    public static string DataFile(CaptureResult capture) =>
        Path.Combine(capture.Directory, Path.GetFileName(capture.Directory) + ".tdms");

    public static async Task SplitAsync(string source, string runId, string endpoint, IReadOnlyList<CaptureResult> captures)
    {
        string package = Path.Combine(AppContext.BaseDirectory, "SvmRuntime");
        string plan = Path.Combine(Path.GetDirectoryName(source)!, "split-" + Guid.NewGuid().ToString("N") + ".json");
        var request = new
        {
            source, run_id = runId, endpoint,
            captures = captures.Select(capture => new
            {
                scope_id = capture.ScopeId, samples = capture.Samples, rate = capture.SampleRate,
                direction = capture.Direction.ToString(), destination = DataFile(capture),
                sha256 = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(capture.CalibratedSamples.AsSpan())))
            })
        };
        await File.WriteAllTextAsync(plan, JsonSerializer.Serialize(request));
        try
        {
            var info = new ProcessStartInfo(SvmInferenceService.ResolvePython(package))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            foreach (string argument in new[] { "-I", "-X", "utf8", "-B", Path.Combine(package, "split_native_tdms.py"), plan })
                info.ArgumentList.Add(argument);
            using var process = Process.Start(info) ?? throw new IOException("无法启动原生TDMS切分。");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw new IOException("原生TDMS切分超时，暂存原件已保留。");
            }
            await stdout;
            string errors = await stderr;
            if (process.ExitCode != 0) throw new IOException("原生TDMS切分失败：" + errors);
            foreach (var capture in captures)
                if (!File.Exists(DataFile(capture))) throw new IOException("切分后缺少方向TDMS。");
        }
        finally { if (File.Exists(plan)) File.Delete(plan); }
    }
}
