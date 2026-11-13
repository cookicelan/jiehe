using System.Collections.Concurrent;
using System.Diagnostics;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Infrastructure.Algocade;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ConcurrentDictionary<StationId,StationRunStage> stages=new();
    private double stabilityTimeout=10;
    private double forwardWait,reverseWait=2;
    public double StabilityTimeoutSeconds {get=>stabilityTimeout;set=>Set(ref stabilityTimeout,value);}
    public double ForwardWaitSeconds {get=>forwardWait;set=>Set(ref forwardWait,value);}
    public double ReverseWaitSeconds {get=>reverseWait;set=>Set(ref reverseWait,value);}
    private void Stage(StationId station,StationRunStage value)=>stages[station]=value;
    private void FixtureStage(StationId station,FixturePhase value)
    {
        if(stages.TryGetValue(station,out var current)&&current==StationRunStage.AnalyzingAndReturning&&value is FixturePhase.RetractingProbe or FixturePhase.Unclamping or FixturePhase.SlidingOut)return;
        Stage(station,value switch {
        FixturePhase.WaitingMotor=>StationRunStage.WaitingMotor,FixturePhase.WaitingReplacement=>StationRunStage.WaitingReplacement,
        FixturePhase.SlidingIn=>StationRunStage.SlidingIn,FixturePhase.Clamping=>StationRunStage.Clamping,FixturePhase.Probing=>StationRunStage.Probing,
        FixturePhase.RetractingProbe=>StationRunStage.RetractingProbe,FixturePhase.Unclamping=>StationRunStage.Unclamping,_=>StationRunStage.SlidingOut
        });
    }
    private async Task WaitForStationSwitchAsync(StationId from,StationId to,double seconds,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(seconds<=0)return;
        Stage(to,StationRunStage.WaitingStationSwitch);
        Log($"工位切换等待：{from}→{to}，上一工位测试及收尾完成，额外等待{seconds:0.###}秒再启动下一工位。");
        var wall=Stopwatch.StartNew();
        try
        {
            while(wall.Elapsed.TotalSeconds<seconds)
            {
                ct.ThrowIfCancellationRequested();
                double remaining=seconds-wall.Elapsed.TotalSeconds;
                if(remaining<=0)break;
                Status=$"工位切换等待：{from}→{to} · 剩余{remaining:0.0}秒";
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(.1,remaining)),ct);
            }
            ct.ThrowIfCancellationRequested();
        }
        finally {if(ct.IsCancellationRequested)Stage(to,StationRunStage.Stopped);}
    }
    private async Task WaitForSensorStableAsync(IBenchClient value,FixtureVisit? fixture,double timeout,CancellationToken ct)
    {
        value.ResetStability();Stage(value.Profile.Station,StationRunStage.Stabilizing);
        var wall=Stopwatch.StartNew();string previous="";
        Log($"{value.Profile.Station}开始判稳：只使用本次等待期间新收到的数据；每0.3秒判断，超时{timeout:0.###}秒。");
        while(true)
        {
            ct.ThrowIfCancellationRequested();fixture?.ThrowIfFailed();
            if(!value.IsReady)throw new IOException("判稳期间采集会话已结束："+value.Error);
            if(value.IsStable){Log($"{value.Profile.Station}传感器判稳通过，等待{wall.Elapsed.TotalSeconds:F3}秒；即将正式采集。");return;}
            if(wall.Elapsed.TotalSeconds>=timeout)throw new TimeoutException($"{value.Profile.Station}传感器在{timeout:0.###}秒内未判稳，不启动正式采集。");
            string state=value.StabilityStatus;
            Status=$"{value.Profile.Title} · 传感器判稳中 · {state} · 已等待{wall.Elapsed.TotalSeconds:F1}秒";
            if(state!=previous){previous=state;Log($"{value.Profile.Station}判稳：{state}");}
            await Task.Delay(50,ct);
        }
    }
}
