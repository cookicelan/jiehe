using System.Diagnostics;

namespace Jiehe.Algocade.Core.Motion;

public enum FixturePhase { WaitingMotor,WaitingReplacement,SlidingIn,Clamping,Probing,RetractingProbe,Unclamping,SlidingOut }

public sealed class FixtureMotionSequence(IMotionController card,StationIoMap map,MotionSettings settings,Action<string>? log=null,bool requireMotorPresence=true,Action<FixturePhase>? progress=null)
{
    private bool slideWorking,pressWorking;
    public bool HasIssuedOutput { get; private set; }
    private bool Active(bool raw)=>settings.LimitsHigh?raw:!raw;
    public bool Present(bool raw)=>settings.MotorPresentHigh?raw:!raw;
    public void Validate(StationIoSnapshot value,bool requireHome=false,bool requireWork=false,bool requireMotor=true)
    {
        if((Active(value.SensorHome)&&Active(value.SensorWork))||(Active(value.PressHome)&&Active(value.PressWork))||(Active(value.SlideHome)&&Active(value.SlideWork)))
            throw new InvalidOperationException($"{map.Station}工位原位/工作位同时有效，限位冲突。");
        if(requireMotorPresence&&requireMotor&&!Present(value.MotorPresent))throw new InvalidOperationException($"{map.Station}工位 IN{map.MotorPresent} 电机不在位。");
        if(requireHome&&(!Active(value.SensorHome)||!Active(value.PressHome)||!Active(value.SlideHome)||Active(value.SensorWork)||Active(value.PressWork)||Active(value.SlideWork)||value.SensorValve||value.PressValve||value.SlideValve))
            throw new InvalidOperationException($"{map.Station}工位启动前必须三个原位有效、工作位无效、输出全部关闭。");
        if(requireWork&&(!Active(value.SensorWork)||!Active(value.PressWork)||!Active(value.SlideWork)||!value.SensorValve||!value.PressValve||!value.SlideValve))throw new InvalidOperationException($"{map.Station}工位测试中机构离开工作位或输出被关闭。");
    }
    public async Task MoveToWorkAsync(CancellationToken ct)
    {
        Validate(await SnapshotAsync(ct),requireHome:true);
        progress?.Invoke(FixturePhase.SlidingIn);
        await MoveAsync(map.SlideValve,map.SlideWork,map.SlideHome,"横移进入",ct);
        progress?.Invoke(FixturePhase.Clamping);
        await MoveAsync(map.PressValve,map.PressWork,map.PressHome,"夹紧/接电机构下降",ct);
        progress?.Invoke(FixturePhase.Probing);
        await MoveAsync(map.SensorValve,map.SensorWork,map.SensorHome,"顶针伸出",ct);
        Validate(await SnapshotAsync(ct),requireWork:true);
    }
    public async Task ReturnHomeAsync(CancellationToken ct)
    {
        progress?.Invoke(FixturePhase.RetractingProbe);
        await RetractAsync(map.SensorValve,map.SensorHome,map.SensorWork,"顶针退回",ct);
        progress?.Invoke(FixturePhase.Unclamping);
        await RetractAsync(map.PressValve,map.PressHome,map.PressWork,"夹紧松开",ct);
        progress?.Invoke(FixturePhase.SlidingOut);
        await RetractAsync(map.SlideValve,map.SlideHome,map.SlideWork,"横移退出",ct);
    }
    private Task<StationIoSnapshot> SnapshotAsync(CancellationToken ct)=>Task.Run(()=>map.Read(card),ct);
    private async Task MoveAsync(int output,int target,int opposite,string name,CancellationToken ct)
    {
        var initial=await SnapshotAsync(ct);Validate(initial);ValidateHeld(initial);ct.ThrowIfCancellationRequested();HasIssuedOutput=true;
        await Task.Run(()=>card.WriteOutput(output,true),ct);log?.Invoke($"{map.Station} OUT{output}=1，等待{name} IN{target}");
        await WaitAsync(target,opposite,name,true,ct);
        if(output==map.SlideValve)slideWorking=true;if(output==map.PressValve)pressWorking=true;
    }
    private async Task RetractAsync(int output,int target,int opposite,string name,CancellationToken ct)
    {
        if(output!=map.SensorValve)ValidateRetracted(await SnapshotAsync(ct),output);
        await Task.Run(()=>card.WriteOutput(output,false),ct);log?.Invoke($"{map.Station} OUT{output}=0，等待{name} IN{target}");
        await WaitAsync(target,opposite,name,false,ct,output);
    }
    private void ValidateHeld(StationIoSnapshot value)
    {
        if(slideWorking&&(!Active(value.SlideWork)||Active(value.SlideHome)||!value.SlideValve))throw new InvalidOperationException($"{map.Station}横移工作位或输出丢失，禁止继续夹紧/顶针。");
        if(pressWorking&&(!Active(value.PressWork)||Active(value.PressHome)||!value.PressValve))throw new InvalidOperationException($"{map.Station}夹紧工作位或输出丢失，禁止继续顶针。");
    }
    private void ValidateRetracted(StationIoSnapshot value,int output)
    {
        if(output!=map.SensorValve&&(!Active(value.SensorHome)||Active(value.SensorWork)||value.SensorValve))throw new InvalidOperationException($"{map.Station}顶针未保持原位，禁止松开/横移。");
        if(output==map.SlideValve&&(!Active(value.PressHome)||Active(value.PressWork)||value.PressValve))throw new InvalidOperationException($"{map.Station}夹紧未保持原位，禁止横移退出。");
    }
    private async Task WaitAsync(int target,int opposite,string name,bool checkMotor,CancellationToken ct,int retracting=0)
    {
        var wall=Stopwatch.StartNew();
        while(wall.Elapsed.TotalSeconds<settings.CylinderTimeoutSeconds)
        {
            ct.ThrowIfCancellationRequested();
            var value=await SnapshotAsync(ct);Validate(value,requireMotor:checkMotor);
            if(checkMotor)ValidateHeld(value);else ValidateRetracted(value,retracting);
            var pair=await Task.Run(()=>(Active(card.ReadInput(target)),Active(card.ReadInput(opposite))),ct);
            if(pair.Item1&&pair.Item2)throw new InvalidOperationException($"{map.Station} {name} IN{target}/IN{opposite}冲突。");
            if(pair.Item1&&!pair.Item2)return;
            await Task.Delay(50,ct);
        }
        throw new TimeoutException($"{map.Station} {name} IN{target}在{settings.CylinderTimeoutSeconds:F1}秒内未到位。");
    }
}
