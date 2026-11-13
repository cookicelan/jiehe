using System.Diagnostics;

namespace Jiehe.Algocade.Core.Motion;

public interface IShutdownMotionController
{
    void BeginShutdown();
}

/// <summary>Seal advancing commands before cancellation; close all clamps before either slide can retract.</summary>
public sealed class ShutdownMotionController(IMotionController inner,MotionSettings settings,Action<string>? log=null) : IMotionController,IShutdownMotionController
{
    private readonly object gate=new();
    private bool shuttingDown,issued,disposed;
    public string IpAddress=>inner.IpAddress;
    public void BeginShutdown(){lock(gate)shuttingDown=true;}
    public bool ReadInput(int number){lock(gate){Ready();return inner.ReadInput(number);}}
    public bool ReadOutput(int number){lock(gate){Ready();return inner.ReadOutput(number);}}
    public MotionIoSnapshot ReadSnapshot(){lock(gate){Ready();return inner.ReadSnapshot();}}
    public void WriteOutput(int number,bool enabled)
    {
        lock(gate)
        {
            Ready();
            if(shuttingDown&&enabled)throw new InvalidOperationException("运动连接正在退出，禁止机构继续进位。");
            if(shuttingDown&&!enabled&&number is 3 or 6)EnsureSlidesClear(inner,settings);
            issued=true; // An unsuccessful reply can still mean the device accepted the command.
            inner.WriteOutput(number,enabled);
        }
    }
    private void Ready(){if(disposed)throw new ObjectDisposedException(nameof(ShutdownMotionController));}
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            shuttingDown=true;List<Exception> errors=[];
            try {if(issued)ReturnAllHomeAsync(inner,settings,log).GetAwaiter().GetResult();}
            catch(Exception ex){errors.Add(ex);}
            finally {disposed=true;try{inner.Dispose();}catch(Exception ex){errors.Add(ex);}}
            if(errors.Count>0)throw new AggregateException("退出回原或运动连接关闭失败。",errors);
        }
    }
    public static void EnsureSlidesClear(IMotionController card,MotionSettings settings)
    {
        var snapshot=card.ReadSnapshot();
        foreach(var map in new[]{StationIoMap.A,StationIoMap.B})
        {
            var v=snapshot.For(map.Station);
            bool Active(bool raw)=>settings.LimitsHigh?raw:!raw;
            if(!Active(v.SensorHome)||Active(v.SensorWork)||v.SensorValve||!Active(v.PressHome)||Active(v.PressWork)||v.PressValve)
                throw new InvalidOperationException($"{map.Station}工位顶针/夹紧尚未确认原位，禁止横移退出。");
        }
    }
    public static async Task ReturnAllHomeAsync(IMotionController card,MotionSettings settings,Action<string>? log=null)
    {
        settings.Validate();
        bool Active(bool raw)=>settings.LimitsHigh?raw:!raw;
        bool Home(int output,int home,int work)
        {
            bool h=Active(card.ReadInput(home)),w=Active(card.ReadInput(work));
            if(h&&w)throw new InvalidOperationException($"IN{home}/IN{work}原位和工作位同时有效。");
            return h&&!w&&!card.ReadOutput(output);
        }
        void ProbeClear()
        {
            foreach(var m in new[]{StationIoMap.A,StationIoMap.B})
                if(!Home(m.SensorValve,m.SensorHome,m.SensorWork))throw new InvalidOperationException($"{m.Station}顶针未保持原位，禁止松开/横移。");
        }
        for(int stage=0;stage<3;stage++)
        {
            if(stage==1)ProbeClear();
            if(stage==2)EnsureSlidesClear(card,settings);
            List<Exception> errors=[];
            foreach(var map in new[]{StationIoMap.A,StationIoMap.B})
            {
                int output=map.FirstOutput+stage,home=map.FirstInput+2*stage,work=home+1;
                try
                {
                    if(!Home(output,home,work))
                    {card.WriteOutput(output,false);log?.Invoke($"退出回原：{map.Station} OUT{output}=0，等待IN{home}原位。");}
                }
                catch(Exception ex){errors.Add(ex);}
            }
            if(errors.Count>0)throw new AggregateException("退出回原输出失败；禁止进入后续机构步骤。",errors);
            var wall=Stopwatch.StartNew();
            while(true)
            {
                if(stage>=1)ProbeClear();
                if(stage==2)EnsureSlidesClear(card,settings);
                bool allHome=true;
                foreach(var m in new[]{StationIoMap.A,StationIoMap.B})
                    allHome&=Home(m.FirstOutput+stage,m.FirstInput+2*stage,m.FirstInput+2*stage+1);
                if(allHome)break;
                if(wall.Elapsed.TotalSeconds>=settings.CylinderTimeoutSeconds)
                    throw new TimeoutException($"退出回原：两工位{new[]{"顶针","夹紧","横移"}[stage]}未在{settings.CylinderTimeoutSeconds:G}秒内全部确认原位；禁止后续动作。");
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
        log?.Invoke("退出回原完成：A/B顶针、夹紧全部确认原位后，两工位横移已确认原位。");
    }
}
