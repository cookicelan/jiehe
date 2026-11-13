using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Motion;

public interface IMotionController : IDisposable
{
    string IpAddress { get; }
    bool ReadInput(int number);
    bool ReadOutput(int number);
    void WriteOutput(int number, bool enabled);
    MotionIoSnapshot ReadSnapshot();
}

public sealed record StationIoSnapshot(bool SensorHome, bool SensorWork, bool PressHome, bool PressWork,
    bool SlideHome, bool SlideWork, bool MotorPresent, bool SensorValve, bool PressValve, bool SlideValve)
{
    public bool[] Inputs => [SensorHome,SensorWork,PressHome,PressWork,SlideHome,SlideWork,MotorPresent];
    public bool[] Outputs => [SensorValve,PressValve,SlideValve];
}
public sealed record MotionIoSnapshot(StationIoSnapshot A,StationIoSnapshot B,DateTimeOffset Timestamp)
{
    public StationIoSnapshot For(StationId station)=>station==StationId.A?A:B;
}

// Original A terminals are unchanged. B duplicates the same seven inputs and three outputs.
public sealed record StationIoMap(StationId Station,int FirstInput,int FirstOutput)
{
    public static StationIoMap A { get; }=new(StationId.A,1,1);
    public static StationIoMap B { get; }=new(StationId.B,8,4);
    public static StationIoMap For(StationId station)=>station==StationId.A?A:B;
    public int SensorHome=>FirstInput; public int SensorWork=>FirstInput+1;
    public int PressHome=>FirstInput+2; public int PressWork=>FirstInput+3;
    public int SlideHome=>FirstInput+4; public int SlideWork=>FirstInput+5;
    public int MotorPresent=>FirstInput+6;
    public int SensorValve=>FirstOutput; public int PressValve=>FirstOutput+1; public int SlideValve=>FirstOutput+2;
    public StationIoSnapshot Read(IMotionController card)=>new(card.ReadInput(SensorHome),card.ReadInput(SensorWork),
        card.ReadInput(PressHome),card.ReadInput(PressWork),card.ReadInput(SlideHome),card.ReadInput(SlideWork),
        card.ReadInput(MotorPresent),card.ReadOutput(SensorValve),card.ReadOutput(PressValve),card.ReadOutput(SlideValve));
}

public sealed record MotionSettings
{
    public bool Enabled { get; init; }
    public string IpAddress { get; init; }="192.168.0.11";
    public bool LimitsHigh { get; init; }=true;
    public bool MotorPresentHigh { get; init; }=true;
    public double CylinderTimeoutSeconds { get; init; }=5;
    public double FixtureSettleSeconds { get; init; }=.3;
    // Retained for old settings files. The current client does not perform a motor spinup delay.
    public double SpinupSeconds { get; init; }
    public bool RepeatSameMotor { get; init; }=true;
    public void Validate()
    {
        if(!System.Net.IPAddress.TryParse(IpAddress,out var ip)||ip.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork)throw new ArgumentException("运动卡IP必须是有效IPv4地址。");
        if(!double.IsFinite(CylinderTimeoutSeconds)||CylinderTimeoutSeconds is <.1 or >60)throw new ArgumentException("气缸到位超时须为0.1–60秒。");
        if(!double.IsFinite(FixtureSettleSeconds)||FixtureSettleSeconds is <0 or >60||!double.IsFinite(SpinupSeconds)||SpinupSeconds is <0 or >60)throw new ArgumentException("机构建立/升速等待须为0–60秒。");
    }
}

public sealed class MotorReplacementGate
{
    private readonly object gate=new();
    private readonly bool[] used=new bool[2];
    private readonly DateTimeOffset?[] absent=new DateTimeOffset?[2];
    public void Observe(StationId station,bool present,DateTimeOffset now)
    {
        lock(gate)
        {
            int i=(int)station;
            if(present)absent[i]=null;
            else {absent[i]??=now;if(now-absent[i]>=TimeSpan.FromMilliseconds(300))used[i]=false;}
        }
    }
    public bool NeedsRemoval(StationId station){lock(gate)return used[(int)station];}
    public void Begin(StationId station,bool repeat)
    {
        lock(gate)
        {
            if(!repeat&&used[(int)station])throw new InvalidOperationException($"{station}工位上一件电机尚未确认离位300ms。");
            used[(int)station]=true;absent[(int)station]=null;
        }
    }
}
