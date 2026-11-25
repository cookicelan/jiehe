using System.Text.Json;
using Jiehe.Algocade.Infrastructure.Svm;

namespace Jiehe.Algocade.Desktop;

/// <summary>Explicit packaging diagnostic. Does not create a window or connect to acquisition/motion hardware.</summary>
internal static class SvmRuntimeVerification
{
    public static async Task<int> RunAsync(string reportPath)
    {
        string root=Path.Combine(AppContext.BaseDirectory,"SvmRuntime");
        try
        {
            string python=SvmInferenceService.ResolvePython(root);
            if (!Path.GetFullPath(python).Equals(Path.GetFullPath(Path.Combine(root,"Python","python.exe")),StringComparison.OrdinalIgnoreCase))
                throw new IOException("成品验证必须使用随包Python，不允许回退本机环境。");
            var forward=Enumerable.Range(0,153600).Select(n=>.12*Math.Sin(2*Math.PI*800*n/51200)).ToArray();
            var reverse=Enumerable.Range(0,153600).Select(n=>.10*Math.Sin(2*Math.PI*950*n/51200)).ToArray();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));
            await using var service=new SvmInferenceService(null,root);
            var first=await service.InferAsync(forward,reverse,51200,timeout.Token);
            var second=await service.InferAsync(forward,reverse,51200,timeout.Token);
            if (first.Passed!=second.Passed || first.Score!=second.Score || first.Detail!=second.Detail)
                throw new IOException("常驻综合指标分类重复推理结果不一致。");
            await File.WriteAllTextAsync(reportPath,JsonSerializer.Serialize(new{Success=true,Python=python,Fixture="合成正反转各3秒，51200Hz",Calls=2,Result=first},new JsonSerializerOptions{WriteIndented=true}));
            return 0;
        }
        catch(Exception ex)
        {
            await File.WriteAllTextAsync(reportPath,JsonSerializer.Serialize(new{Success=false,Error=ex.ToString()}));
            return 1;
        }
    }
}
