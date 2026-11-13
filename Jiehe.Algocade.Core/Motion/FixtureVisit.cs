using System.Diagnostics;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Motion;

/// <summary>Physical monitoring and ordered homing do not wait for inference, archives, UI or audio.</summary>
public sealed class FixtureVisit : IAsyncDisposable
{
    private readonly IMotionController card;
    private readonly StationIoMap map;
    private readonly MotionSettings settings;
    private readonly MotorReplacementGate replacement;
    private readonly Action<string> log;
    private readonly FixtureMotionSequence sequence;
    private readonly object gate=new();
    private readonly CancellationTokenSource monitorStop=new();
    private readonly TaskCompletionSource<Exception> failure=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? monitor,returnTask;
    private bool atWork;
    private CancellationTokenRegistration cancellation;
    private readonly Stopwatch wall=Stopwatch.StartNew();
    private readonly Action<FixturePhase>? progress;
    public double? MotionStartedMs { get; private set; }
    public double? WorkConfirmedMs { get; private set; }
    public double? HomeConfirmedMs { get; private set; }
    public Task<Exception> Failure=>failure.Task;
    public StationId Station=>map.Station;
    public bool IsEmptyFixtureTest { get; }
    public FixtureVisit(IMotionController card,StationId station,MotionSettings settings,MotorReplacementGate replacement,Action<string> log,bool emptyFixtureTest=false,Action<FixturePhase>? progress=null)
    {
        this.card=card;map=StationIoMap.For(station);this.settings=settings;this.replacement=replacement;this.log=log;
        this.progress=progress;IsEmptyFixtureTest=emptyFixtureTest;sequence=new FixtureMotionSequence(card,map,settings,log,requireMotorPresence:!emptyFixtureTest,progress:progress);
    }
    public async Task EnterAsync(CancellationToken ct)
    {
        while(true)
        {
            ct.ThrowIfCancellationRequested();var value=await Task.Run(()=>map.Read(card),ct);
            sequence.Validate(value,requireHome:true,requireMotor:false);
            if(IsEmptyFixtureTest){log($"{map.Station}空载机构调试：跳过电机在位IN{map.MotorPresent}，仍检查限位和动作顺序。");break;}
            bool present=sequence.Present(value.MotorPresent);replacement.Observe(map.Station,present,DateTimeOffset.UtcNow);
            if(present&&(settings.RepeatSameMotor||!replacement.NeedsRemoval(map.Station)))break;
            progress?.Invoke(present?FixturePhase.WaitingReplacement:FixturePhase.WaitingMotor);
            logOnce(present?$"{map.Station}工位等待上一件取走并换件":$"{map.Station}工位等待电机 IN{map.MotorPresent}");
            await Task.Delay(100,ct);
        }
        if(!IsEmptyFixtureTest)replacement.Begin(map.Station,settings.RepeatSameMotor);
        MotionStartedMs=wall.Elapsed.TotalMilliseconds;
        await sequence.MoveToWorkAsync(ct);WorkConfirmedMs=wall.Elapsed.TotalMilliseconds;
        lock(gate)atWork=true;
        cancellation=ct.Register(()=> {lock(gate){if(atWork)_=BeginReturnHome();}});
        ct.ThrowIfCancellationRequested();monitor=Task.Run(MonitorAsync);
    }
    private string? lastWait;
    private void logOnce(string text){if(text!=lastWait){lastWait=text;log(text);}}
    private async Task MonitorAsync()
    {
        try
        {
            while(!monitorStop.IsCancellationRequested)
            {
                var value=await Task.Run(()=>map.Read(card),monitorStop.Token);
                lock(gate) {if(!atWork)return;sequence.Validate(value,requireWork:true);}
                await Task.Delay(50,monitorStop.Token);
            }
        }
        catch(OperationCanceledException)when(monitorStop.IsCancellationRequested) { }
        catch(Exception ex){failure.TrySetResult(ex);log(ex.ToString());_=BeginReturnHome();}
    }
    public void ThrowIfFailed(){if(failure.Task.IsCompletedSuccessfully)throw new IOException("机构监视异常："+failure.Task.Result.Message,failure.Task.Result);}
    public Task BeginReturnHome(bool force=false)
    {
        lock(gate)
        {
            if(returnTask is not null)return returnTask;
            atWork=false;monitorStop.Cancel();
            return returnTask??=Task.Run(async()=>
            {
                try {if(sequence.HasIssuedOutput||force){await sequence.ReturnHomeAsync(CancellationToken.None);HomeConfirmedMs=wall.Elapsed.TotalMilliseconds;}}
                catch(Exception ex){failure.TrySetResult(ex);log(ex.ToString());throw;}
            });
        }
    }
    public async ValueTask DisposeAsync()
    {
        cancellation.Dispose();
        try {await BeginReturnHome();}
        finally {if(monitor is not null)await monitor;monitorStop.Dispose();}
    }
}
