using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Motion;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<MotionSettings,IMotionController> motionFactory=null!;
    private IMotionController? motionCard;
    private FixtureVisit? activeFixture;
    private readonly MotorReplacementGate replacements=new();
    private MotionIoSnapshot? motionSnapshot;
    private CancellationTokenSource? motionPollStop,manualMotionStop;
    private Task? motionPoll,motionConnectionTask,manualMotionTask;
    private bool motionBusy,motionClosing,motionEnabled,allowRealOutputs,limitsHigh=true,presentHigh=true;
    private string motionIp="192.168.0.11",motionStatus="运动控制卡未连接",motionReadError="";
    private double cylinderTimeout=5,fixtureSettle=.3;
    private bool motionPageVisible;
    private int motionStation;
    private bool emptyFixtureTest;
    private string motionDetail="请先连接运动卡，再允许机构输出。",motionProgress="";
    public bool MotionPageVisible { get=>motionPageVisible;private set {if(Set(ref motionPageVisible,value))Changed(nameof(IsHome));} }
    public DelegateCommand MotionPageCommand { get; private set; }=null!;
    public MotionIoViewModel MotionA { get; }=new(StationIoMap.A);
    public MotionIoViewModel MotionB { get; }=new(StationIoMap.B);
    public IReadOnlyList<string> MotionStationOptions { get; }=["A工位 / 左工位","B工位 / 右工位"];
    public bool MotionSelectionEnabled=>!closed&&!testing&&!motionBusy&&!jogBusy&&!motionClosing&&!LifecycleBusy&&activeFixture is null;
    public int SelectedMotionStation
    {
        get=>motionStation;
        set {if(MotionSelectionEnabled&&value is >=0 and <=1&&Set(ref motionStation,value)){Changed(nameof(EnterFixtureText));Changed(nameof(HomeFixtureText));Changed(nameof(MotionActionHint));RefreshMotionSelection();}}
    }
    public bool EmptyFixtureTest
    {
        get=>emptyFixtureTest;
        set {if(MotionSelectionEnabled&&Set(ref emptyFixtureTest,value)){Changed(nameof(EnterFixtureText));RefreshCommands();}}
    }
    public string EnterFixtureText=>$"{(SelectedMotionStation==0?"A":"B")}工位：{(EmptyFixtureTest?"空载进位":"机构进位")}";
    public string HomeFixtureText=>$"{(SelectedMotionStation==0?"A":"B")}工位：顺序回原";
    public string MotionDetail { get=>motionDetail;private set=>Set(ref motionDetail,value); }
    public string MotionActionHint=>motionClosing?"正在断开运动卡，已暂停手动操作。"
        :!MotionConnected&&motionBusy?"正在连接运动卡，请等待连接和IO回读完成。"
        :!MotionConnected?"运动卡未连接：请先点击“连接运动卡”；连接采集不等于连接运动卡。"
        :!AllowRealOutputs?"运动卡已连接：请勾选“允许真实机构输出”后操作。"
        :motionReadError.Length>0?"IO回读异常：请查看日志；可尝试顺序回原或重新连接。"
        :jogBusy?"手动输出未关闭，先关闭输出再操作完整机构或采集。"
        :busy?"采集连接/收尾正在执行，请稍后再操作机构。"
        :testing?"采集/自动循环正在执行，手动机构操作已暂停。"
        :motionBusy?"机构正在动作或等待信号，详情见下方；可点击停止。"
        :activeFixture?.IsEmptyFixtureTest==true?"空载机构已进位；不执行采集，切换模式/工位前请先顺序回原。"
        :activeFixture is not null?"机构已进位，切换工位前请先顺序回原。"
        :EmptyFixtureTest?$"当前{(SelectedMotionStation==0?"A":"B")}工位空载调试：忽略电机在位；保留原位、到位和顺序检查，不执行采集。"
        :$"当前机构调试工位：{(SelectedMotionStation==0?"A":"B")}；完整进位需电机在位、三个原位有效。";
    public bool MotionEnabled { get=>motionEnabled;set{if(Set(ref motionEnabled,value))RefreshCommands();} }
    public bool AllowRealOutputs
    {
        get=>allowRealOutputs;
        set {if(Set(ref allowRealOutputs,value)){if(!value&&(testing||motionBusy||jogBusy||activeFixture is not null))RequestStop();RefreshCommands();}}
    }
    public string MotionIp { get=>motionIp;set=>Set(ref motionIp,value); }
    public bool LimitsHigh { get=>limitsHigh;set=>Set(ref limitsHigh,value); }
    public bool PresentHigh { get=>presentHigh;set=>Set(ref presentHigh,value); }
    public double CylinderTimeout { get=>cylinderTimeout;set=>Set(ref cylinderTimeout,value); }
    public double FixtureSettle { get=>fixtureSettle;set=>Set(ref fixtureSettle,value); }
    public bool MotionConnected=>motionCard is not null;
    public bool MotionParametersEnabled=>motionCard is null&&!motionBusy&&!motionClosing&&!testing&&!closed&&!LifecycleBusy;
    public string MotionStatus { get=>motionStatus;private set=>Set(ref motionStatus,value); }
    public AsyncCommand ConnectMotionCommand { get; private set; }=null!;
    public AsyncCommand DisconnectMotionCommand { get; private set; }=null!;
    public AsyncCommand EnterFixtureCommand { get; private set; }=null!;
    public AsyncCommand HomeFixtureCommand { get; private set; }=null!;
    private MotionSettings MotionSettingsSnapshot()=>new(){Enabled=MotionEnabled,IpAddress=MotionIp,LimitsHigh=LimitsHigh,MotorPresentHigh=PresentHigh,CylinderTimeoutSeconds=CylinderTimeout,FixtureSettleSeconds=FixtureSettle,SpinupSeconds=0,RepeatSameMotor=true};
    private void InitializeMotion(MotionSettings value,Func<MotionSettings,IMotionController>? factory)
    {
        motionFactory=factory is null
            ?s=>GuardedMotionController.Connect(s,Path.Combine(StorageRoot,"logs"))
            :s=>new ShutdownMotionController(factory(s),s,MotionLog);
        motionEnabled=value.Enabled;motionIp=value.IpAddress;limitsHigh=value.LimitsHigh;presentHigh=value.MotorPresentHigh;
        cylinderTimeout=value.CylinderTimeoutSeconds;fixtureSettle=value.FixtureSettleSeconds;
        motionStation=station;InitializeJog();
        RefreshMotionSelection();
        ConnectMotionCommand=new(ConnectMotionAsync,Error,()=>!closed&&!testing&&!motionBusy&&!motionClosing&&!LifecycleBusy&&motionCard is null);
        DisconnectMotionCommand=new(DisconnectMotionAsync,Error,()=>!closed&&!testing&&!motionBusy&&!motionClosing&&!LifecycleBusy&&motionCard is not null);
        EnterFixtureCommand=new(EnterFixtureAsync,Error,()=>CanManualMotion&&activeFixture is null&&motionReadError.Length==0);
        HomeFixtureCommand=new(HomeFixtureAsync,Error,()=>CanManualMotion);
        MotionPageCommand=new(()=>{SettingsVisible=false;LogsExpanded=false;MotionPageVisible=true;});
    }
    private bool CanManualMotion=>!closed&&!testing&&!motionBusy&&!jogBusy&&!motionClosing&&!busy&&!LifecycleBusy&&MotionConnected&&AllowRealOutputs;
    private void RefreshMotionCommands()
    {
        ConnectMotionCommand?.Refresh();DisconnectMotionCommand?.Refresh();EnterFixtureCommand?.Refresh();HomeFixtureCommand?.Refresh();
        Changed(nameof(MotionConnected));Changed(nameof(MotionParametersEnabled));Changed(nameof(MotionSelectionEnabled));Changed(nameof(MotionActionHint));RefreshJog();
        RefreshMotionSelection();
    }
    private void RefreshMotionSelection(){MotionA.IsSelected=SelectedMotionStation==0;MotionB.IsSelected=SelectedMotionStation==1;}
    public Task ConnectMotionAsync()
    {
        if(motionBusy||motionClosing||testing||closed||motionCard is not null)return Task.CompletedTask;
        return motionConnectionTask=ConnectMotionCoreAsync();
    }
    private async Task ConnectMotionCoreAsync()
    {
        var settings=MotionSettingsSnapshot();settings.Validate();motionBusy=true;RefreshCommands();MotionStatus="正在连接运动卡…";
        IMotionController? opened=null;
        try
        {
            opened=await Task.Run(()=>motionFactory(settings));
            if(closed)throw new OperationCanceledException("窗口正在关闭。");
            motionSnapshot=await Task.Run(opened.ReadSnapshot);motionCard=opened;outputJog=new(motionCard);opened=null;motionReadError="";
            motionPollStop=new();var card=motionCard;var ct=motionPollStop.Token;
            motionPoll=Task.Run(async()=>
            {
                try
                {
                    while(!ct.IsCancellationRequested)
                    {
                        var snapshot=await Task.Run(card.ReadSnapshot,ct);Volatile.Write(ref motionSnapshot,snapshot);
                        foreach(var station in new[]{StationId.A,StationId.B})replacements.Observe(station,settings.MotorPresentHigh?snapshot.For(station).MotorPresent:!snapshot.For(station).MotorPresent,DateTimeOffset.UtcNow);
                        await Task.Delay(100,ct);
                    }
                }
                catch(OperationCanceledException)when(ct.IsCancellationRequested){}
                catch(Exception ex){motionReadError=ex.ToString();LogError("运动卡IO监视失败："+ex);repetitions?.Cancel();manualMotionStop?.Cancel();try{await outputJog!.ReleaseAsync();}catch(Exception cleanup){LogError("IO故障后的点动关闭失败："+cleanup);}}
            });
            MotionStatus="运动卡已连接："+motionCard.IpAddress;MotionDetail="连接及IO回读成功；尚未写入输出。";Log(MotionStatus+"；只回读IO，尚未动作。");
        }
        catch(Exception ex){MotionStatus="运动卡连接失败："+ex.GetBaseException().Message;MotionDetail=MotionStatus;LogError(ex.ToString());throw;}
        finally {opened?.Dispose();motionBusy=false;RefreshCommands();}
    }
    private void EnsureMotionReady(bool requireHealthy=true)
    {
        if(!MotionConnected)throw new InvalidOperationException("请先连接运动控制卡。");
        if(!AllowRealOutputs)throw new InvalidOperationException("请先启用“允许真实机构输出”。");
        if(requireHealthy&&motionReadError.Length>0)throw new IOException("运动卡IO监视异常，请处理并重新连接。",new IOException(motionReadError));
    }
    private async Task ValidateMotionStartAsync(MotionSettings settings)
    {
        EnsureMotionReady();
        if(activeFixture is not null)throw new InvalidOperationException("请先将手动进位的工位复位，再启动自动流程。");
        var snapshot=await Task.Run(motionCard!.ReadSnapshot);
        foreach(var station in new[]{StationId.A,StationId.B})
        {
            try {new FixtureMotionSequence(motionCard!,StationIoMap.For(station),settings).Validate(snapshot.For(station),requireHome:true,requireMotor:false);Stage(station,StationRunStage.Ready);}
            catch {Stage(station,StationRunStage.Fault);throw;}
        }
    }
    public Task EnterFixtureAsync()
    {
        if(!CanManualMotion||activeFixture is not null){MotionDetail=MotionActionHint;Log("未执行进位："+MotionDetail);return Task.CompletedTask;}
        return manualMotionTask=EnterFixtureCoreAsync();
    }
    private async Task EnterFixtureCoreAsync()
    {
        EnsureMotionReady();motionBusy=true;manualMotionStop=new();RefreshCommands();
        var visit=new FixtureVisit(motionCard!,SelectedMotionStation==0?StationId.A:StationId.B,MotionSettingsSnapshot(),replacements,MotionLog,emptyFixtureTest:EmptyFixtureTest);activeFixture=visit;
        try {Status=MotionDetail=$"{visit.Station}{(EmptyFixtureTest?"空载进位中；等待气缸到位信号":"机构进位中；等待电机在位和到位信号")}";await visit.EnterAsync(manualMotionStop.Token);Status=MotionDetail=$"{visit.Station}{(visit.IsEmptyFixtureTest?"空载机构":"机构")}已到工作位";}
        catch(OperationCanceledException)when(manualMotionStop?.IsCancellationRequested==true)
        {
            try {await visit.DisposeAsync();visit.ThrowIfFailed();Status=MotionDetail=$"{visit.Station}机构调试已停止，已动作机构已顺序回原";}
            catch(Exception cleanup){MotionDetail="停止后回原失败："+cleanup.GetBaseException().Message;throw;}
            finally {activeFixture=null;manualMotionStop?.Dispose();manualMotionStop=null;}
        }
        catch(Exception ex)
        {
            MotionDetail="机构进位失败："+ex.GetBaseException().Message;
            try {await visit.DisposeAsync();}finally {activeFixture=null;manualMotionStop?.Dispose();manualMotionStop=null;}
            throw;
        }
        finally {motionBusy=false;RefreshCommands();}
    }
    public Task HomeFixtureAsync()
    {
        if(!CanManualMotion){MotionDetail=MotionActionHint;Log("未执行回原："+MotionDetail);return Task.CompletedTask;}
        return manualMotionTask=HomeFixtureCoreAsync();
    }
    private async Task HomeFixtureCoreAsync()
    {
        EnsureMotionReady(false);motionBusy=true;RefreshCommands();
        var visit=activeFixture??new FixtureVisit(motionCard!,SelectedMotionStation==0?StationId.A:StationId.B,MotionSettingsSnapshot(),replacements,MotionLog);activeFixture=visit;
        try {Status=MotionDetail=$"{visit.Station}机构顺序复位中";await visit.BeginReturnHome(true);Status=MotionDetail=$"{visit.Station}顶针、夹紧和横移已确认回原";}
        catch(Exception ex){MotionDetail="机构回原失败："+ex.GetBaseException().Message;throw;}
        finally {try {await visit.DisposeAsync();}finally {activeFixture=null;manualMotionStop?.Dispose();manualMotionStop=null;motionBusy=false;RefreshCommands();}}
    }
    private void RequestStop()
    {
        if(closed)return;
        if(client is not null)Stage(client.Profile.Station,StationRunStage.Stopping);
        repetitions?.Cancel();manualMotionStop?.Cancel();
        _=ReleaseJogForUiAsync();
        Status="正在停止；已动作工位顺序复位，禁止直接进入下一工位";
        Log(Status);
        StopLiveAcquisition();
        if(!testing&&!motionBusy&&activeFixture is not null)manualMotionTask=ReleaseStoppedManualFixtureAsync();
        RefreshPanels();RefreshCommands();
    }
    private async Task ReleaseStoppedManualFixtureAsync()
    {
        var visit=activeFixture;if(visit is null)return;
        motionBusy=true;RefreshCommands();
        try {await visit.DisposeAsync();visit.ThrowIfFailed();Status=MotionDetail="本工位已停止并顺序复位";}
        catch(Exception ex){MotionDetail="停止后回原失败："+ex.GetBaseException().Message;Error(ex);}
        finally {if(ReferenceEquals(activeFixture,visit))activeFixture=null;manualMotionStop?.Dispose();manualMotionStop=null;motionBusy=false;RefreshCommands();}
    }
    public async Task DisconnectMotionAsync()
    {
        if(testing||motionBusy||motionClosing)return;
        motionClosing=true;RefreshCommands();
        try {await CloseMotionAsync();}finally {motionClosing=false;RefreshCommands();}
    }
    private async Task CloseMotionAsync()
    {
        List<Exception> errors=[];
        try {if(motionCard is IShutdownMotionController shutdown)await Task.Run(shutdown.BeginShutdown);}catch(Exception ex){errors.Add(ex);}
        // The ordered controller releases both stations by feedback stages, rather than blindly zeroing jog outputs.
        if(motionCard is not IShutdownMotionController)try {await EndOutputJogAsync();}catch(Exception ex){errors.Add(ex);}
        if(motionConnectionTask is {IsCompleted:false})try{await motionConnectionTask;}catch(Exception ex){errors.Add(ex);}
        manualMotionStop?.Cancel();
        if(manualMotionTask is {IsCompleted:false})try{await manualMotionTask;}catch(Exception ex){errors.Add(ex);}
        if(activeFixture is {} visit){try{await visit.DisposeAsync();}catch(Exception ex){errors.Add(ex);}finally{activeFixture=null;}}
        motionPollStop?.Cancel();if(motionPoll is not null)await motionPoll;
        var card=motionCard;motionCard=null;
        if(card is not null)try{await Task.Run(card.Dispose);}catch(Exception ex){errors.Add(ex);}
        motionSnapshot=null;outputJog=null;motionPollStop?.Dispose();motionPollStop=null;manualMotionStop?.Dispose();manualMotionStop=null;motionReadError="";MotionStatus="运动控制卡未连接";
        foreach(var error in errors)LogError("运动卡关闭/复位异常："+error);
        if(errors.Count>0)throw new AggregateException(errors);
    }
    private void RefreshMotion()
    {
        var snapshot=Volatile.Read(ref motionSnapshot);MotionA.Apply(snapshot?.A);MotionB.Apply(snapshot?.B);
        if(motionReadError.Length>0)MotionStatus="运动卡IO异常："+motionReadError.Split('\n')[0];
        else if(motionCard is not null)MotionStatus="运动卡已连接："+motionCard.IpAddress;
        if(!testing&&!motionBusy&&activeFixture?.Failure.IsCompletedSuccessfully==true)manualMotionTask=ReleaseStoppedManualFixtureAsync();
        if(motionBusy&&Volatile.Read(ref motionProgress) is {Length:>0} progress)MotionDetail=progress;
        RefreshMotionCommands();
    }
    private void MotionLog(string text){Log(text);Volatile.Write(ref motionProgress,text);}
    private static async Task<T> WithFixtureGuardAsync<T>(Task<T> task,FixtureVisit? visit)
    {
        if(visit is null)return await task;
        if(await Task.WhenAny(task,visit.Failure)==visit.Failure)throw new IOException("机构监视失败",await visit.Failure);
        T result=await task;visit.ThrowIfFailed();return result;
    }
    private static async Task WithFixtureGuardAsync(Task task,FixtureVisit? visit)
    {
        if(visit is null){await task;return;}
        if(await Task.WhenAny(task,visit.Failure)==visit.Failure)throw new IOException("机构监视失败",await visit.Failure);
        await task;visit.ThrowIfFailed();
    }
}
