using System.Collections.Concurrent;
using System.Globalization;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Svm;
using Jiehe.Algocade.Infrastructure.Logging;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private StationAnalysisQueue analyses=null!;
    private DailyInspectionReport dailyReport=null!;
    private readonly ConcurrentQueue<StationAnalysisResult> pendingAnalyses=new();
    private void InitializeAnalysis(ISvmInference? svm)
    {
        dailyReport=new(LogError);
        dailyReport.Recover(StorageRoot);
        analyses=new(svm??new SvmInferenceService(null,Path.Combine(AppContext.BaseDirectory,"SvmRuntime")));
        analyses.Completed+=AnalysisCompleted;
        analyses.PersistenceError+=LogError;
    }
    private void QueueAnalysis(StationViewModel target,List<CaptureResult> captures,StationReportContext report,SvmInputSettings input)
    {
        if(closed)return;
        var request=new StationAnalysisRequest(target.AnalysisId,target.Station,
            captures.Single(x=>x.Direction==MotorDirection.Forward),captures.Single(x=>x.Direction==MotorDirection.Reverse)){Report=report,SvmInput=input};
        target.BeginSvm();
        if(analyses.TryEnqueue(request))Log($"{target.Station} 本轮{request.CycleId}：SVM已进入后台队列；正转除数={input.ForwardDivisor:R}；反转除数={input.ReverseDivisor:R}；模型={(input.ModelPath.Length==0?"随程序提供的归一化模型":input.ModelPath)}。");
        else AnalysisCompleted(new(request,new(null,Error:"SVM后台队列已满，本轮未完成SVM判定。"),0));
    }
    private void AnalysisCompleted(StationAnalysisResult result)
    {
        var request=result.Request;
        dailyReport.Record(result);
        string context=$"{request.Station} 本轮{request.CycleId} Run={request.Forward.RunId} 正转Scope={request.Forward.ScopeId} 反转Scope={request.Reverse.ScopeId}";
        if(result.Cancelled)Log(context+"；SVM因软件关闭取消，未完成判定。");
        else if(result.Svm.Error is {} error)LogError(context+"；SVM异常："+error+"；综合结果="+result.Verdict);
        else
        {
            string score=result.Svm.Score?.ToString("R",CultureInfo.InvariantCulture)??"缺失";
            string thresholds=string.Join(",",result.Svm.Thresholds.Select(x=>x.ToString("R",CultureInfo.InvariantCulture)));
            Log(context+$"；正转时频图={(request.Forward.Passed?"OK":"NG")}；反转时频图={(request.Reverse.Passed?"OK":"NG")}；SVM={result.Svm.Detail}；score={score}；六段分界=[{thresholds}]；SVM耗时={result.ElapsedMs:F1}ms；最终={result.Verdict}");
        }
        pendingAnalyses.Enqueue(result);
    }
    private void RefreshAnalysis()
    {
        while(pendingAnalyses.TryDequeue(out var result))
            Station(result.Request.Station).ApplyAnalysis(result.Request.CycleId,result.Svm);
    }
}
