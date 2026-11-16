using BRCDAQdemo.Core.Motion;
using BRCDAQdemo.Core;
using BRCDAQdemo.Core.ViewModels;
using BRCDAQdemo.Core.Lib;
using System.Reflection;
using System.Text;
using static BRCDAQdemo.Core.Lib.BRCSDK;

int passed = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); passed++; Console.WriteLine("PASS " + message); }
async Task Reject(Func<Task> action, string message) { try { await action(); } catch (InvalidOperationException) { Check(true, message); return; } catch (TimeoutException) { Check(true, message); return; } catch (ArgumentException) { Check(true, message); return; } throw new Exception("未拒绝：" + message); }
var a = StationIoMap.A; var b = StationIoMap.B;
Check(new[] {a.SensorHome,a.SensorWork,a.PressHome,a.PressWork,a.SlideHome,a.SlideWork,a.MotorPresent}.SequenceEqual(Enumerable.Range(1,7)), "A工位IN1～IN7保持原接线");
Check(new[] {b.SensorHome,b.SensorWork,b.PressHome,b.PressWork,b.SlideHome,b.SlideWork,b.MotorPresent}.SequenceEqual(Enumerable.Range(8,7)), "B工位IN8～IN14");
Check(new[] {a.SensorValve,a.PressValve,a.SlideValve,b.SensorValve,b.PressValve,b.SlideValve}.SequenceEqual(Enumerable.Range(1,6)), "六路输出无复用");
Check(a.Channel == 1 && b.Channel == 2, "A/CH1、B/CH2固定归属");
foreach (var map in new[] {a,b})
{
    var fake = new FakeMotion(); var sequence = new FixtureMotionSequence(fake,map,true,true,TimeSpan.FromMilliseconds(180));
    await sequence.MoveToWorkAsync(CancellationToken.None);
    Check(fake.Writes.SequenceEqual(new[] {(map.SlideValve,true),(map.PressValve,true),(map.SensorValve,true)}), map.Station+"横移→夹紧→顶针，仅动作本工位");
    await sequence.ReturnHomeAsync(CancellationToken.None);
    Check(fake.Writes.Skip(3).SequenceEqual(new[] {(map.SensorValve,false),(map.PressValve,false),(map.SlideValve,false)}), map.Station+"顶针→松开→退出，另一工位未动作");
    fake = new FakeMotion(); fake.Inputs[map.MotorPresent] = false;
    sequence = new FixtureMotionSequence(fake,map,true,true,TimeSpan.FromMilliseconds(150));
    await Reject(() => sequence.MoveToWorkAsync(CancellationToken.None), map.Station+"无电机拒绝启动");
    Check(fake.Writes.Count == 0, "拒绝启动不写输出");
    fake = new FakeMotion(); fake.Inputs[map.SensorWork] = true;
    sequence = new FixtureMotionSequence(fake,map,true,true,TimeSpan.FromMilliseconds(150));
    await Reject(() => sequence.MoveToWorkAsync(CancellationToken.None), map.Station+"限位冲突拒绝启动");
    Check(fake.Writes.Count == 0, "限位冲突不写输出");
    fake = new FakeMotion { FreezeValve = map.SlideValve };
    sequence = new FixtureMotionSequence(fake,map,true,true,TimeSpan.FromMilliseconds(100));
    await Reject(() => sequence.MoveToWorkAsync(CancellationToken.None), map.Station+"横移超时");
    Check(fake.Writes.SequenceEqual(new[] {(map.SlideValve,true)}), "横移超时不继续夹紧/顶针");
    fake = new FakeMotion(); sequence = new FixtureMotionSequence(fake,map,true,true,TimeSpan.FromMilliseconds(100));
    await sequence.MoveToWorkAsync(CancellationToken.None); fake.Writes.Clear(); fake.FreezeValve = map.SensorValve;
    await Reject(() => sequence.ReturnHomeAsync(CancellationToken.None), map.Station+"顶针回原超时");
    Check(fake.Writes.SequenceEqual(new[] {(map.SensorValve,false)}), "顶针未退回不松开/不横移");
    fake = new FakeMotion { DropMotorOnOutput = map.SlideValve }; sequence = new FixtureMotionSequence(fake,map,true,true,TimeSpan.FromMilliseconds(100));
    await Reject(() => sequence.MoveToWorkAsync(CancellationToken.None), map.Station+"动作中电机离位停止");
    Check(fake.Writes.Count == 1, "电机离位不继续动作");
}
var turns = new StationTurnScheduler(); var now = DateTimeOffset.UtcNow;
Check(turns.CanStart(TestStation.A,true) && !turns.CanStart(TestStation.B,true), "默认A先测，不抢跑B");
turns.Begin(TestStation.A); turns.Complete(TestStation.A);
Check(turns.Next == TestStation.B && !turns.CanStart(TestStation.B,false), "A完成后仅等待B，不跳工位");
turns.Begin(TestStation.B); turns.Complete(TestStation.B);
Check(!turns.CanStart(TestStation.A,true), "A上件未取走不重复检测");
turns.Observe(TestStation.A,false,now); turns.Observe(TestStation.A,false,now.AddMilliseconds(100)); turns.Observe(TestStation.A,true,now.AddMilliseconds(120));
Check(!turns.CanStart(TestStation.A,true), "短促在位抖动不能当换件");
turns.Observe(TestStation.A,false,now.AddSeconds(1)); turns.Observe(TestStation.A,false,now.AddSeconds(1.4));
Check(turns.CanStart(TestStation.A,true), "确认取走后允许下一件");
turns.Begin(TestStation.A); turns.SelectFirst(TestStation.A);
Check(!turns.CanStart(TestStation.A,true), "停止后重启仍要求取走已测件");
var physical = new double[] {1,2,3,40,50,60};
Check(StationCaptureWriter.PhysicalBlock(physical,2,2).ToArray().SequenceEqual(new double[] {40,50,60}), "B听音从真实CH2块取数，不能取CH1前缀");
Check(physical.SequenceEqual(new double[] {1,2,3,40,50,60}), "听音选通不修改原始采集缓冲");
string temp = Path.Combine(Path.GetTempPath(), "JieheDualStationCheck_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    var writer = new RecordingWriter();
    var channel = new ScopeWindowViewModel.ChannelProperty {Id=2,SensitivityMvPerUnit=120};
    string rawPath = Path.Combine(temp,"B工位","OK_Test_B工位_20261021_120000_001_正转.tdms");
    await StationCaptureWriter.WriteAsync(writer,rawPath,MotorDirection.Forward,"test",51200,TestStation.B,channel,new double[] {.01,.02},CancellationToken.None);
    Check(writer.Records.Count==2 && writer.Records[0].Channel==2 && writer.Records[0].Source==2, "B原始TDMS真实ch2，独立保留");
    Check(writer.Records[1].Channel==1 && writer.Records[1].Source==2 && writer.Records[1].Station=="B", "模型输入ch1别名携带物理CH2和B工位元信息");
    Check(writer.Records.All(r=>r.Values.SequenceEqual(new double[] {.01,.02})), "推理输入与B原始g数据完全一致，无二次缩放");
    Check(StationCaptureWriter.AnalysisInput(rawPath)==writer.Records[1].Path, "旧模型自动使用B适配输入");
    string bytes=Encoding.UTF8.GetString(File.ReadAllBytes(rawPath));
    Check(bytes.Contains("/'Motor'/'ch2'") && bytes.Contains("source_channel_id") && bytes.Contains("station"), "实际生成TDMS包含ch2和来源元信息");
    string renamed=Path.Combine(Path.GetDirectoryName(rawPath)!,"OK_Test_B工位_20261021_120000_001_正转_备注.tdms");
    StationCaptureWriter.MoveWithAnalysisInput(rawPath,renamed);
    Check(File.Exists(renamed) && StationCaptureWriter.AnalysisInput(renamed)!=renamed && !File.Exists(rawPath), "B原始文件改名时模型适配副本同步改名");
    await Reject(() => StationCaptureWriter.WriteAsync(writer,Path.Combine(temp,"wrong.tdms"),MotorDirection.Forward,"test",51200,TestStation.A,channel,new double[1],CancellationToken.None), "错误工位通道拒绝保存");

    // Run the actual ViewModel's full A/B orchestration, using synthetic DAQ and IO only. Invalid acoustic fixtures skip real models.
    var fake = new FakeMotion(); writer = new RecordingWriter();
    using(var vm = MakeVm(fake, writer, temp))
    {
        Task run=vm.StartCommand.ExecuteAsync(null);
        await Until(()=>vm.StationB.CompletedCount==1 || !vm.Started,TimeSpan.FromSeconds(12));
        Check(vm.StationA.CompletedCount==1 && vm.StationB.CompletedCount==1, "实际VM完成A正反转→B正反转两轮");
        await Until(()=>vm.StatusMessage.Contains("先取走"),TimeSpan.FromSeconds(3));
        Check(writer.Records.Count(r=>r.Source==1)==2 && writer.Records.Count(r=>r.Source==2)==4, "A两份原始文件，B两份原始及两份模型适配文件");
        Check(fake.Writes.Take(6).SequenceEqual(new[] {(3,true),(2,true),(1,true),(1,false),(2,false),(3,false)}), "VM第一轮只控制A并完成复位");
        Check(fake.Writes.Skip(6).SequenceEqual(new[] {(6,true),(5,true),(4,true),(4,false),(5,false),(6,false)}), "VM第二轮只控制B，严格交替且不重复测旧件");
        vm.StopCommand.Execute(null); await run.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!vm.Started && string.IsNullOrEmpty(vm.AcquisitionAlarmText), "等待换件时停止正常收尾，不误报设备异常");
        Check(writer.Records.Where(r=>r.Source==2).All(r=>r.Values.All(v=>Math.Abs(v-.02)<1e-12)), "完整B采集取CH2并按CH2灵敏度标定");
        Check(writer.Records.Where(r=>r.Source==1).All(r=>r.Values.All(v=>Math.Abs(v-.01)<1e-12)), "完整A采集仍取CH1，A/B不混入");
    }
    fake = new FakeMotion(); fake.Inputs[14]=false;
    using(var vm=MakeVm(fake,new RecordingWriter(),temp))
    {
        Task run=vm.StartCommand.ExecuteAsync(null);
        await Until(()=>vm.StationA.CompletedCount==1 || !vm.Started,TimeSpan.FromSeconds(10));
        await Until(()=>vm.StatusMessage.Contains("IN14"),TimeSpan.FromSeconds(3));
        Check(fake.Writes.Count==6 && vm.StationB.CompletedCount==0, "A完成后B无电机等待，B不动作且A不重测");
        vm.StopCommand.Execute(null); await run.WaitAsync(TimeSpan.FromSeconds(3));
        Check(fake.Writes.Count==6, "未动作的等待工位停止时不会被强制复位");
    }
    fake=new FakeMotion();
    using(var vm=MakeVm(fake,new RecordingWriter(),temp))
    {
        vm.FirstStation="B";vm.ContinuousAlternating=false;
        await vm.StartCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(10));
        Check(vm.StationA.CompletedCount==0 && vm.StationB.CompletedCount==1 && !vm.Started, "单次调试可从B开始，完成一轮自动停止");
        Check(fake.Writes.Select(r=>r.Item1).All(i=>i>=4&&i<=6), "单次B调试绝不输出A机构");
    }
    // Two products at the same millisecond must not pair across A/B; model-input copies must not duplicate historical records.
    fake=new FakeMotion {FreezeValve=6};
    using(var vm=MakeVm(fake,new RecordingWriter(),temp))
    {
        vm.FirstStation="B";
        Task run=vm.StartCommand.ExecuteAsync(null);
        await Until(()=>fake.Writes.Count>0,TimeSpan.FromSeconds(3));
        vm.StopCommand.Execute(null); await run.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!vm.Started && fake.Writes.SequenceEqual(new[]{(6,true),(4,false),(5,false),(6,false)}), "B动作中停止按本工位顺序收尾，A不受影响");
    }
    fake=new FakeMotion {DropMotorOnOutput=6};
    using(var vm=MakeVm(fake,new RecordingWriter(),temp))
    {
        vm.FirstStation="B";
        await vm.StartCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Check(vm.AcquisitionAlarmText.Contains("IN14") && vm.StationA.CompletedCount==0 && vm.StationB.CompletedCount==0, "B电机离位告警绑定IN14，不计完成/不切A");
    }
    var scanMethod=typeof(ScopeWindowViewModel).GetMethod("ScanHistoricalInferencePairs",BindingFlags.NonPublic|BindingFlags.Static)!;
    string history=Path.Combine(temp,"history"); Directory.CreateDirectory(history);
    foreach(string station in new[]{"A","B"}) foreach(string direction in new[]{"正转","反转"})
        File.WriteAllBytes(Path.Combine(history,$"OK_Motor_{station}工位_20261021_120000_123_{direction}.tdms"),new byte[]{1});
    Directory.CreateDirectory(Path.Combine(history,"模型输入"));
    File.WriteAllBytes(Path.Combine(history,"模型输入","OK_Motor_B工位_20261021_120000_123_正转.tdms"),new byte[]{1});
    object scan=scanMethod.Invoke(null,new object[]{history})!;
    var pairList=(System.Collections.ICollection)scan.GetType().GetProperty("Pairs")!.GetValue(scan)!;
    Check(pairList.Count==2 && (int)scan.GetType().GetProperty("TotalTdmsCount")!.GetValue(scan)! == 4, "历史扫描区分同时间戳A/B，并忽略模型输入副本");
    Check(pairList.Cast<object>().Select(p=>(string)p.GetType().GetProperty("DataName")!.GetValue(p)!).Distinct().Count()==2, "历史结果名称保留工位，防止A/B表格记录同名");
    string fixture=Path.GetFullPath(Path.Combine("build","dual_station_debug","model_fixture"));
    foreach(var station in new[]{TestStation.A,TestStation.B}) foreach(var direction in new[]{MotorDirection.Forward,MotorDirection.Reverse})
    {
        double[] signal=Enumerable.Range(0,153600).Select(i=>.12*Math.Sin(2*Math.PI*(direction==MotorDirection.Forward?300:450)*i/51200.0)).ToArray();
        string path=Path.Combine(fixture,station+"工位",$"OK_Test_{station}工位_20261021_120000_001_{(direction==MotorDirection.Forward?"正转":"反转")}.tdms");
        await StationCaptureWriter.WriteAsync(new MinimalTdmsWriter(),path,direction,"synthetic",51200,station,new ScopeWindowViewModel.ChannelProperty{Id=station==TestStation.A?1:2,SensitivityMvPerUnit=100},signal,CancellationToken.None);
    }
}
finally { Directory.Delete(temp,true); }
Console.WriteLine($"TOTAL={passed} PASS={passed} FAIL=0 SKIP=0");

static ScopeWindowViewModel MakeVm(FakeMotion fake,RecordingWriter writer,string root)
{
    var vm=new ScopeWindowViewModel {Renderer=new NullRenderer(),FileWriter=writer,SaveFolder=root,FixtureSettleSeconds=0,MotorSpinupDelaySeconds=0,ReverseIntervalSeconds=0,LiveListeningEnabled=false,ContinuousAlternating=true,FirstStation="A"};
    typeof(ScopeWindowViewModel).GetField("_motionController",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(vm,fake);
    typeof(ScopeWindowViewModel).GetProperty("Device")!.SetValue(vm,new SyntheticDaq());
    vm.MotionConnected=true;vm.LiveMotionEnabled=true;
    vm.ChannelProperties.Add(new ScopeWindowViewModel.ChannelProperty {Id=1,IsEnabled=true,SensitivityMvPerUnit=100});
    vm.ChannelProperties.Add(new ScopeWindowViewModel.ChannelProperty {Id=2,IsEnabled=true,SensitivityMvPerUnit=200});
    return vm;
}
static async Task Until(Func<bool> predicate,TimeSpan timeout)
{
    var timer=System.Diagnostics.Stopwatch.StartNew();
    while(!predicate()) { if(timer.Elapsed>timeout) throw new TimeoutException("集成流程等待超时");await Task.Delay(10); }
}
sealed class NullRenderer : IRenderable {public Task Render(AcquisitionBlock block)=>Task.CompletedTask;}
sealed class RecordingWriter : IAcquisitionFileWriter
{
    public List<(string Path,int Channel,int Source,string Station,double[] Values)> Records {get;}=new();
    public async Task WriteAsync(string path,MotorDirection direction,string motor,double rate,IReadOnlyList<ScopeWindowViewModel.ChannelProperty> channels,IReadOnlyList<double[]> values,CancellationToken token)
    {
        foreach(var c in channels) Records.Add((path,c.Id,c.SourceChannelId,c.StationName,values[0].ToArray()));
        await new MinimalTdmsWriter().WriteAsync(path,direction,motor,rate,channels,values,token);
    }
}
sealed class SyntheticDaq : BrcDevice
{
    public SyntheticDaq():base(0,new ModuleInfo{ChannelCount=2,ProductName="合成数据，不接硬件",DeviceId="test"}){}
    public override void Start(bool rawValue=false){} public override void Stop(){} public override void Disconnect(){}
    public override void GetChannelsData(Memory<double> buffer,TimeSpan timeout)
    {int n=buffer.Length/2;buffer.Span.Slice(0,n).Fill(1);buffer.Span.Slice(n,n).Fill(4);}
    public override double GetModulePropertySampleRate()=>51200;
    public override void SetModulePropertyClockSource(SourceType value){} public override void SetModulePropertyTrigerSource(SourceType value){}
    public override void SetModulePropertySampleRate(double value){} public override void SetChannelPropertyEnabled(int i,bool value){}
    public override void SetChannelPropertyCurrent(int i,double value){} public override void SetChannelPropertyCouplingMode(int i,CouplingMode value){}
}

sealed class FakeMotion : IMotionController
{
    public string IpAddress => "模拟，不连接硬件";
    public Dictionary<int,bool> Inputs {get;} = Enumerable.Range(1,14).ToDictionary(i=>i,i=>i==7||i==14||i==1||i==3||i==5||i==8||i==10||i==12);
    public Dictionary<int,bool> Outputs {get;} = new();
    public List<(int,bool)> Writes {get;} = new();
    public int FreezeValve {get;set;} = -1;
    public int DropMotorOnOutput {get;set;} = -1;
    public bool ReadInput(int i) => Inputs[i]; public bool ReadOutput(int i) => Outputs.TryGetValue(i,out bool v)&&v;
    public void WriteOutput(int i,bool enabled)
    {
        Writes.Add((i,enabled)); Outputs[i]=enabled;
        var m=i<=3?StationIoMap.A:StationIoMap.B;
        if(i==DropMotorOnOutput) Inputs[m.MotorPresent]=false;
        if(i==FreezeValve) return;
        int home=i==m.SensorValve?m.SensorHome:i==m.PressValve?m.PressHome:m.SlideHome;
        Inputs[home]=!enabled; Inputs[home+1]=enabled;
    }
    public MotionIoSnapshot ReadSnapshot() {var s=StationIoMap.A.Read(this);s.StationB=StationIoMap.B.Read(this);return s;}
    public void Dispose() {}
}
