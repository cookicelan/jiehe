using Jiehe.Algocade.Core.Motion;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private OutputJog? outputJog;
    private int jogOperations;
    private bool jogBusy=>jogOperations>0||outputJog?.HasActive==true;
    public IReadOnlyList<OutputJogPointViewModel> JogPoints { get; private set; }=[];
    public IReadOnlyList<OutputJogPointViewModel> JogPointsA=>JogPoints.Take(3).ToArray();
    public IReadOnlyList<OutputJogPointViewModel> JogPointsB=>JogPoints.Skip(3).ToArray();
    public bool CanToggleOutputs=>!closed&&!testing&&!busy&&!motionBusy&&!LifecycleBusy&&jogOperations==0&&!motionClosing&&activeFixture is null&&MotionConnected&&AllowRealOutputs&&motionReadError.Length==0;
    public bool CanTurnOutputOff(int number)=>!closed&&!testing&&!busy&&!motionBusy&&!LifecycleBusy&&jogOperations==0&&!motionClosing&&activeFixture is null&&MotionConnected;
    public AsyncCommand CloseManualOutputsCommand { get; private set; }=null!;
    private void InitializeJog()
    {
        JogPoints=Enumerable.Range(1,6).Select(n=>new OutputJogPointViewModel(this,n,$"{(n<=3?"A":"B")}工位{new[]{"顶针阀","夹紧阀","横移阀"}[(n-1)%3]}")).ToArray();
        CloseManualOutputsCommand=new(TurnAllOutputsOffAsync,Error,()=>CanTurnOutputOff(1));
    }
    private void RefreshJog()
    {
        foreach(var point in JogPoints)
        {
            var values=(point.Number<=3?motionSnapshot?.A:motionSnapshot?.B)?.Outputs;
            point.Refresh(values?[(point.Number-1)%3]);
        }
        Changed(nameof(CanToggleOutputs));CloseManualOutputsCommand?.Refresh();
    }
    public async Task ToggleOutputAsync(int number)
    {
        if(number is <1 or >6)throw new ArgumentOutOfRangeException(nameof(number));
        EnsureMotionReady();
        if(!CanToggleOutputs)throw new InvalidOperationException("采集、机构动作或输出写入正在执行。");
        var jog=outputJog!;jogOperations++;RefreshCommands();
        Log($"OUT{number}切换请求");
        try {await jog.ToggleAsync(number);MotionDetail=$"OUT{number}切换完成";Log(MotionDetail);}
        catch(Exception ex){MotionDetail=$"OUT{number}切换失败：{ex.GetBaseException().Message}";LogError(ex.ToString());throw;}
        finally {await FinishJogOperationAsync(jog);}
    }
    public async Task EndOutputJogAsync(int? expectedOutput=null)
    {
        var jog=outputJog;if(jog is null)return;
        jogOperations++;
        try {await jog.ReleaseAsync(expectedOutput);MotionDetail=expectedOutput.HasValue?$"OUT{expectedOutput}=0，回读已确认":"手动输出已关闭";Log(MotionDetail);}
        catch(Exception ex){MotionDetail=$"手动输出未确认关闭：{ex.GetBaseException().Message}";LogError(ex.ToString());throw;}
        finally {await FinishJogOperationAsync(jog);}
    }
    public async Task TurnOutputOffAsync(int number)
    {
        if(number is <1 or >6)throw new ArgumentOutOfRangeException(nameof(number));
        if(!CanTurnOutputOff(number))throw new InvalidOperationException("请连接运动卡，并先停止采集或完整机构动作后再单点置0。");
        var jog=outputJog!;jogOperations++;RefreshCommands();
        try {await jog.TurnOffAsync(number);MotionDetail=$"OUT{number}=0，回读已确认";Log(MotionDetail);}
        catch(Exception ex){MotionDetail=$"OUT{number}置0失败：{ex.GetBaseException().Message}";LogError(ex.ToString());throw;}
        finally {await FinishJogOperationAsync(jog);}
    }
    public async Task TurnAllOutputsOffAsync()
    {
        if(!CanTurnOutputOff(1))throw new InvalidOperationException("请先停止采集或机构动作，再关闭手动输出。");
        var jog=outputJog!;jogOperations++;RefreshCommands();
        try {foreach(int number in new[]{1,4,2,5,3,6})await jog.TurnOffAsync(number);MotionDetail="OUT1～OUT6已关闭";Log(MotionDetail);}
        catch(Exception ex){MotionDetail="关闭输出失败："+ex.GetBaseException().Message;LogError(ex.ToString());throw;}
        finally {await FinishJogOperationAsync(jog);}
    }
    private async Task FinishJogOperationAsync(OutputJog jog)
    {
        try {await RefreshOutputSnapshotAsync();}
        finally {jogOperations--;RefreshCommands();}
    }
    private async Task RefreshOutputSnapshotAsync()
    {
        var card=motionCard;if(card is null)return;
        try {motionSnapshot=await Task.Run(card.ReadSnapshot);}
        catch(Exception ex){motionReadError=ex.ToString();LogError("输出切换后IO回读失败："+ex);}
        RefreshJog();
    }
    public async Task ReleaseJogForUiAsync()
    {
        if(!jogBusy)return;
        try {await EndOutputJogAsync();}catch(Exception ex){Error(ex);}
    }
}
