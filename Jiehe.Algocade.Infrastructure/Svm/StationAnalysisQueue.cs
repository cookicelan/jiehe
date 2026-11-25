using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Svm;

/// <summary>Bounded background analysis. Hardware and acquisition never wait for this queue.</summary>
public sealed class StationAnalysisQueue : IAsyncDisposable
{
    private readonly ISvmInference svm;
    private readonly Channel<StationAnalysisRequest> queue;
    private readonly CancellationTokenSource stop = new();
    private readonly TimeSpan budget;
    private readonly Task worker;
    private Task? disposal;
    public event Action<StationAnalysisResult>? Completed;
    public event Action<string>? PersistenceError;
    public StationAnalysisQueue(ISvmInference svm, int capacity = 4, TimeSpan? timeout = null)
    {
        this.svm = svm; budget = timeout ?? TimeSpan.FromSeconds(60);
        queue = Channel.CreateBounded<StationAnalysisRequest>(new BoundedChannelOptions(capacity) { SingleReader = true });
        worker = Task.Run(WorkAsync);
    }
    public bool TryEnqueue(StationAnalysisRequest request) => !stop.IsCancellationRequested && queue.Writer.TryWrite(request);
    private static void Validate(StationAnalysisRequest request)
    {
        var f = request.Forward; var r = request.Reverse;
        if (f.Direction != MotorDirection.Forward || r.Direction != MotorDirection.Reverse || f.RunId != r.RunId || f.ScopeId == r.ScopeId)
            throw new InvalidDataException("综合指标分类正反转身份或Scope不匹配。");
        if (f.SampleRate != r.SampleRate || f.SampleRate is < 1000 or > 192000 || !double.IsFinite(f.SampleRate))
            throw new InvalidDataException("综合指标分类正反转采样率不一致或不合法。");
        foreach (var capture in new[] { f, r })
            if (capture.Unit != "g" || capture.Samples != capture.CalibratedSamples.LongLength ||
                capture.Samples != Math.Round(capture.SampleRate * 3) || capture.CalibratedSamples.Any(x => !double.IsFinite(x)))
                throw new InvalidDataException("综合指标分类必须使用本轮完整的三秒g单位标定波形。");
    }
    private async Task WorkAsync()
    {
        await foreach (var request in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var wall = Stopwatch.StartNew(); SvmResult result; bool cancelled=false;
            try
            {
                stop.Token.ThrowIfCancellationRequested();Validate(request);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(budget);
                request.SvmInput.Validate();
                // Normalize copies only: saved g waveforms and listening remain in the original scale.
                var forward = SvmInputSettings.Divide(request.Forward.CalibratedSamples, request.SvmInput.ForwardDivisor);
                var reverse = SvmInputSettings.Divide(request.Reverse.CalibratedSamples, request.SvmInput.ReverseDivisor);
                result = await svm.InferAsync(forward, reverse,
                    request.Forward.SampleRate, request.SvmInput.ModelPath, timeout.Token).ConfigureAwait(false);
                if (result.Passed is null || result.Score is not { } score || !double.IsFinite(score) || result.Error is not null)
                    throw new InvalidDataException("综合指标分类没有返回有效判定和分数：" + result.Error);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) {cancelled=true;result=new(null,Error:"软件关闭，综合指标分类尚未完成。");}
            catch (Exception ex) { result = new(null, Error: ex.ToString()); }
            var analysis = new StationAnalysisResult(request, result, wall.Elapsed.TotalMilliseconds){Cancelled=cancelled};
            try
            {
                string path = Path.Combine(request.Reverse.Directory, "inspection.json");
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                await JsonSerializer.SerializeAsync(file, new { request.CycleId, request.Station,
                    ForwardScope = request.Forward.ScopeId, ReverseScope = request.Reverse.ScopeId,
                    ForwardPassed = request.Forward.Passed, ReversePassed = request.Reverse.Passed,
                    ForwardDetection = request.Forward.Detection, ReverseDetection = request.Reverse.Detection,
                    request.Report, request.SvmInput, Svm = result, analysis.Verdict, analysis.ElapsedMs, analysis.Cancelled }).ConfigureAwait(false);
                file.Flush(true);
            }
            catch (Exception ex) { PersistenceError?.Invoke($"{request.Station} 本轮{request.CycleId}综合结果保存失败：{ex}"); }
            Completed?.Invoke(analysis);
        }
    }
    public ValueTask DisposeAsync() => new(disposal ??= CloseAsync());
    private async Task CloseAsync()
    {
        queue.Writer.TryComplete(); stop.Cancel();
        try { await worker.ConfigureAwait(false); }
        finally { await svm.DisposeAsync().ConfigureAwait(false); stop.Dispose(); }
    }
}
