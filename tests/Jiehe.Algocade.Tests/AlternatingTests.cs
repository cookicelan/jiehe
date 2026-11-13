using System.Text.Json;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Logging;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class AlternatingTests
{
    [Fact] public void AnalysisEndUsesFourUniqueEndpointEndsAndDoesNotIncludeDiskFlush()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.BeginCapture();now=.02;d.CaptureSignal(1024,51200,"g",false,false);
        now=3;d.CaptureSignal(0,51200,"g",false,true);d.CapturePartEnded("wave");d.CapturePartEnded("wave");d.CapturePartEnded("original");
        now=3.2;d.CapturePartEnded("overlay");d.CapturePartEnded("boolean");now=5;
        var t=d.FinishCapture("sn","scope",153600,51200,true);
        Assert.Equal(3000,t.TriggerToWaveformMs,4);Assert.Equal(3200,t.AnalysisCompleteMs!.Value,4);Assert.Equal(5000,t.CompleteAndFlushMs,4);
    }
    [Fact] public void RelatedAudioFaultsAreOneEpisodeAndLaterFaultIsAnother()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.AudioStarted();now=.3;d.AudioRead(1024,0);d.AudioDropped(100);now=.35;d.AudioRead(1024,0);
        Assert.Equal(1,d.Snapshot().StallEpisodes);Assert.Equal(2,d.Snapshot().Underruns);
        now=1;d.AudioDropped(100);Assert.Equal(2,d.Snapshot().StallEpisodes);Assert.Equal(3,d.DrainIncidents().Count());
        d.AudioStopped();now=2;d.AudioRead(1024,0);d.AudioCallback(960);Assert.Equal(2,d.Snapshot().StallEpisodes);
    }
    [Fact] public void MissingContinuousFramesRaiseOneTimeoutUntilDataReturnsAndIntentionalStopIsExcluded()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.Continuous(0,1024,51200,"g",false);
        now=.5;Assert.Equal(1,d.Snapshot().SourceLateIntervals);now=.7;Assert.Equal(1,d.Snapshot().SourceLateIntervals);
        d.Continuous(1024,1024,51200,"g",false);Assert.Equal(1,d.Snapshot().SourceLateIntervals);
        d.SourceStopped();now=10;Assert.Equal(1,d.Snapshot().SourceLateIntervals);
    }
    [Fact] public async Task FileLogExistsBeforeConnectionAndPersistsFullMultilineException()
    {
        using var temp=new Scratch();string path;
        await using(var log=new SessionFileLog(temp.Path))
        {
            path=log.ErrorFilePath;Assert.True(File.Exists(path));log.WriteError("连接失败：DllNotFoundException\n第二行：onnxruntime.dll\nstack trace");
            log.Write("最后一行");
        }
        string contents=await File.ReadAllTextAsync(path);Assert.Contains("第二行：onnxruntime.dll",contents);Assert.Contains("stack trace",contents);Assert.DoesNotContain("最后一行",contents);
        Assert.Contains("最后一行",await File.ReadAllTextAsync(path.Replace("_error.log",".log")));
    }
    [Fact] public void RuntimeUsesItsInstallationForNativeSearchWithoutChangingParentEnvironment()
    {
        using var temp=new Scratch();string original=Environment.GetEnvironmentVariable("PATH")??"";
        var info=RuntimeProcess.CreateStartInfo(Path.Combine(temp.Path,"Algocade.exe"));
        Assert.Equal(temp.Path,info.WorkingDirectory);Assert.StartsWith(temp.Path+Path.PathSeparator,info.Environment["PATH"]);
        Assert.Equal(original,Environment.GetEnvironmentVariable("PATH")??"");Assert.True(info.CreateNoWindow);Assert.False(info.UseShellExecute);
    }
    [Fact] public void RuntimeLogsKeepChineseForBothUtf8AndWindowsLegacyOutput()
    {
        const string expected="推理依赖缺失：onnxruntime.dll";
        Assert.Equal(expected,RuntimeProcess.DecodeRuntimeLine(System.Text.Encoding.UTF8.GetBytes(expected),936));
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        Assert.Equal(expected,RuntimeProcess.DecodeRuntimeLine(System.Text.Encoding.GetEncoding(936).GetBytes(expected),936));
    }
}
