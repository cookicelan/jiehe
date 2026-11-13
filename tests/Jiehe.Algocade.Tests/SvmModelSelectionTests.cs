using Jiehe.Algocade.Infrastructure.Svm;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class SvmModelSelectionTests
{
    [Fact] public async Task BundledNormalizedModelRunsThroughActualCSharpPythonBridge()
    {
        string runtime = Path.Combine(AppContext.BaseDirectory, "SvmRuntime");
        await using var service = new SvmInferenceService(SvmInferenceService.ResolvePython(runtime), runtime);
        double[] forward = Enumerable.Range(0, 153600).Select(i => .12*Math.Sin(2*Math.PI*800*i/51200)+.03*Math.Sin(2*Math.PI*3200*i/51200)).ToArray();
        double[] reverse = Enumerable.Range(0, 153600).Select(i => .10*Math.Sin(2*Math.PI*950*i/51200)+.02*Math.Sin(2*Math.PI*3400*i/51200)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var result = await service.InferAsync(forward, reverse, 51200, timeout.Token);
        Assert.NotNull(result.Passed); Assert.NotNull(result.Score); Assert.True(double.IsFinite(result.Score.Value)); Assert.Null(result.Error);
        Assert.Equal(new[] { -1.4997532601400971, -1.1424794707051813, 0, 1.0565924142544327, 1.6078903736399783 }, result.Thresholds);
    }

    [Fact] public async Task ModelSwitchReloadsWorkerAndMissingModelNeverUsesPreviousModel()
    {
        using var temp = new Scratch();
        string python = SvmInferenceService.ResolvePython(Path.Combine(AppContext.BaseDirectory, "SvmRuntime"));
        // Protocol fixture: no acquisition device or customer data is involved.
        File.WriteAllText(Path.Combine(temp.Path, "memory_service.py"), """
import argparse, json, pathlib, sys
p = argparse.ArgumentParser()
p.add_argument('--model')
a = p.parse_args()
score = float(pathlib.Path(a.model).read_text())
print(json.dumps({'ready': True}), flush=True)
for line in sys.stdin:
    request = json.loads(line)
    result = {'id': request['id'], 'ok': True, 'score': score, 'thresholds': [-2,-1,0,1,2],
              'result': 'OK' if score < 0 else 'NG', 'band': '高置信OK' if score < 0 else '高置信NG'}
    print(json.dumps(result), flush=True)
""");
        string first = Path.Combine(temp.Path, "模型一.joblib"), second = Path.Combine(temp.Path, "模型二.joblib");
        File.WriteAllText(first, "-3"); File.WriteAllText(second, "3");
        await using var service = new SvmInferenceService(python, temp.Path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        Assert.Equal(-3, (await service.InferAsync([1], [2], 1000, first, timeout.Token)).Score);
        Assert.Equal(3, (await service.InferAsync([1], [2], 1000, second, timeout.Token)).Score);
        await Assert.ThrowsAsync<IOException>(() => service.InferAsync([1], [2], 1000, Path.Combine(temp.Path, "缺失.joblib"), timeout.Token));
        Assert.Equal(-3, (await service.InferAsync([1], [2], 1000, first, timeout.Token)).Score);
    }
}
