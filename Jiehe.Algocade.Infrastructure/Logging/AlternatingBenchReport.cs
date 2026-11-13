using System.Globalization;
using System.Text;
using System.Text.Json;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Persistence;

namespace Jiehe.Algocade.Infrastructure.Logging;

public sealed class AlternatingBenchReport
{
    private readonly int[] counts=new int[2],analysisCounts=new int[2];
    private readonly double[] captureSums=new double[2],analysisSums=new double[2];
    private int completeRounds,incompleteRounds;
    private double pairTotal;
    private long episodes,startupEpisodes;
    public string DirectoryPath { get; }
    public AlternatingBenchReport(string root,BenchSettings? settings=null)
    {
        DirectoryPath = Path.Combine(root,"logs",$"{DateTime.Now:yyyyMMdd}","循环测试",$"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(Path.Combine(DirectoryPath,"rounds.csv"),"轮次,完整,已停止,A连接ms,A采集ms,A分析完成ms,A换向间隔ms,A工位总ms,B连接ms,B采集ms,B分析完成ms,B换向间隔ms,B工位总ms,双工位总ms,疑似卡顿次数,A机构联动,A运动至回原ms,A到位至回原ms,B机构联动,B运动至回原ms,B到位至回原ms\n",new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(DirectoryPath,"summary.json"),"{\"finished\":false}");
        File.WriteAllText(Path.Combine(DirectoryPath,"session.json"),JsonSerializer.Serialize(new {started=DateTimeOffset.Now,settings,sequence="A正转3s-等待2s-反转3s，B同样执行",pair_time_includes_connection_and_shutdown=true}));
    }
    public async Task StationAsync(StationBenchTiming value)
    {
        await File.AppendAllTextAsync(Path.Combine(DirectoryPath,"stations.jsonl"),JsonSerializer.Serialize(value)+"\n");
        episodes+=value.Metrics.StallEpisodes;startupEpisodes+=value.Metrics.StartupStallEpisodes;
        if(value.Complete)
        {
            int i=value.Station==StationId.A?0:1;
            if(value.AcquisitionMs is { } acquisition){counts[i]++;captureSums[i]+=acquisition;}
            if(value.AnalysisCompleteMs is { } analysis){analysisCounts[i]++;analysisSums[i]+=analysis;}
        }
    }
    public async Task RoundAsync(BenchRoundTiming value)
    {
        await File.AppendAllTextAsync(Path.Combine(DirectoryPath,"rounds.jsonl"),JsonSerializer.Serialize(value)+"\n");
        static string Number(double? n)=>n?.ToString("F3",CultureInfo.InvariantCulture)??"";
        string line=string.Join(',',value.Round,value.Complete,value.Cancelled,Number(value.Left?.ConnectionMs),Number(value.Left?.AcquisitionMs),Number(value.Left?.AnalysisCompleteMs),Number(value.Left?.ChangeoverMs),Number(value.Left?.TotalMs),
            Number(value.Right?.ConnectionMs),Number(value.Right?.AcquisitionMs),Number(value.Right?.AnalysisCompleteMs),Number(value.Right?.ChangeoverMs),Number(value.Right?.TotalMs),Number(value.TotalMs),(value.Left?.Metrics.StallEpisodes??0)+(value.Right?.Metrics.StallEpisodes??0),
            value.Left?.MotionEnabled,Number(value.Left?.HomeConfirmedMs-value.Left?.MotionStartedMs),Number(value.Left?.HomeConfirmedMs-value.Left?.WorkConfirmedMs),
            value.Right?.MotionEnabled,Number(value.Right?.HomeConfirmedMs-value.Right?.MotionStartedMs),Number(value.Right?.HomeConfirmedMs-value.Right?.WorkConfirmedMs));
        await File.AppendAllTextAsync(Path.Combine(DirectoryPath,"rounds.csv"),line+"\n");
        if(value.Complete){completeRounds++;pairTotal+=value.TotalMs;}else incompleteRounds++;
        await SaveSummaryAsync(false);
    }
    public Task FinishAsync()=>SaveSummaryAsync(true);
    private Task SaveSummaryAsync(bool finished)
    {
        static double? Average(double sum,int count)=>count==0?null:sum/count;
        return File.WriteAllTextAsync(Path.Combine(DirectoryPath,"summary.json"),JsonSerializer.Serialize(new
        {
            finished, complete_rounds=completeRounds, incomplete_rounds=incompleteRounds,
            average_pair_total_ms=Average(pairTotal,completeRounds),
            station=Enum.GetValues<StationId>().Select(s=>new { station=s.ToString(), complete=counts[(int)s],
                average_capture_ms=Average(captureSums[(int)s],counts[(int)s]),
                average_analysis_ms=Average(analysisSums[(int)s],analysisCounts[(int)s]) }),
            suspected_stall_episodes=episodes, startup_episodes=startupEpisodes,
            note="双工位总耗时包括左右连接、采集、分析、保存、进程收尾，以及启用时的机构动作/等待。分析耗时在公开结果结束帧到达时记录，不等待磁盘。未完成轮次不进入完整轮次平均值。"
        },new JsonSerializerOptions{WriteIndented=true}));
    }
}
