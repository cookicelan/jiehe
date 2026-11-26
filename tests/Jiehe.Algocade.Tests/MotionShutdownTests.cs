using System.Diagnostics;
using System.Text.Json;
using Jiehe.Algocade.Core.Motion;
using Jiehe.MotionGuardProbe;
using Jiehe.Algocade.Infrastructure.Motion;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class MotionShutdownTests
{
    private static void Work(SimulatedMotion card){foreach(int n in new[]{3,2,1,6,5,4})card.WriteOutput(n,true);while(card.Writes.TryDequeue(out _)){};}
    [Fact] public async Task BothClampsMustConfirmHomeBeforeEitherSlideRetracts()
    {
        using var card=new SimulatedMotion();Work(card);card.FrozenOutput=5;
        Task home=ShutdownMotionController.ReturnAllHomeAsync(card,new(){CylinderTimeoutSeconds=2});
        await CoordinatorTests.Wait(()=>card.Writes.Contains((5,false)));
        Assert.Equal(new[]{(1,false),(4,false),(2,false),(5,false)},card.Writes.ToArray());Assert.True(card.ReadOutput(3));Assert.True(card.ReadOutput(6));
        card.SetInput(10,true);card.SetInput(11,false);await home;
        Assert.Equal(new[]{(1,false),(4,false),(2,false),(5,false),(3,false),(6,false)},card.Writes.ToArray());
    }
    [Theory][InlineData(1)][InlineData(4)][InlineData(2)][InlineData(5)]
    public async Task AnyUnconfirmedProbeOrClampBlocksBothSlides(int frozen)
    {
        using var card=new SimulatedMotion();Work(card);card.FrozenOutput=frozen;
        await Assert.ThrowsAsync<TimeoutException>(()=>ShutdownMotionController.ReturnAllHomeAsync(card,new(){CylinderTimeoutSeconds=.1}));
        Assert.DoesNotContain((3,false),card.Writes);Assert.DoesNotContain((6,false),card.Writes);
        if(frozen is 1 or 4){Assert.DoesNotContain((2,false),card.Writes);Assert.DoesNotContain((5,false),card.Writes);}
    }
    [Fact] public void SealedControllerRejectsAdvanceAndDoesNotAllowEarlySlideRelease()
    {
        using var card=new SimulatedMotion();var guarded=new ShutdownMotionController(card,new(){CylinderTimeoutSeconds=.1});
        foreach(int n in new[]{3,2,1,6,5,4})guarded.WriteOutput(n,true);guarded.BeginShutdown();
        Assert.Throws<InvalidOperationException>(()=>guarded.WriteOutput(1,true));
        Assert.Throws<InvalidOperationException>(()=>guarded.WriteOutput(3,false));
        Assert.Throws<InvalidOperationException>(()=>guarded.WriteOutput(6,false));
        guarded.Dispose();guarded.Dispose();Assert.Equal(1,card.Disposals);Assert.All(card.ReadSnapshot().A.Outputs,x=>Assert.False(x));
    }
    [Fact] public void ReadOnlyConnectionDoesNotMoveEquipmentOnClose()
    {
        using var card=new SimulatedMotion();var guarded=new ShutdownMotionController(card,new());
        _=guarded.ReadSnapshot();guarded.BeginShutdown();guarded.Dispose();Assert.Empty(card.Writes);
    }
    [Fact] public void UncertainNativeWriteStillArmsExitHoming()
    {
        using var card=new SimulatedMotion();var guarded=new ShutdownMotionController(card,new());
        card.AfterWrite=(n,on)=>{if(on)throw new IOException("reply lost");};
        Assert.Throws<IOException>(()=>guarded.WriteOutput(3,true));guarded.Dispose();Assert.False(card.ReadOutput(3));Assert.Contains((3,false),card.Writes);
    }
    [Theory][InlineData("close")][InlineData("eof")][InlineData("kill")][InlineData("in-flight")][InlineData("clamp-fault")][InlineData("read-only")]
    public async Task IndependentGuardSurvivesOwnerTerminationAndLogsActualHomingResult(string scenario)
    {
        using var temp=new Scratch();using var owner=Process.Start(ProbeProgram.StartInfo("owner",temp.Path,scenario))!;
        Task<string> errors=owner.StandardError.ReadToEndAsync();Task<string> stdout=owner.StandardOutput.ReadToEndAsync();int? guardPid=null;
        try
        {
            await WaitFile(Path.Combine(temp.Path,"owner-ready.json"));
            using(var ready=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp.Path,"owner-ready.json"))))guardPid=ready.RootElement.GetProperty("GuardPid").GetInt32();
            if(scenario=="in-flight")await WaitFile(Path.Combine(temp.Path,"inside-native"));
            else if(scenario is "kill" or "clamp-fault")await WaitFile(Path.Combine(temp.Path,"armed"));
            if(scenario is "kill" or "in-flight" or "clamp-fault")owner.Kill(); // Intentionally end only the UI owner, exactly as a single-process termination does.
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await WaitFile(Path.Combine(temp.Path,"guard-result.json"));
            await WaitGuardExit(guardPid.Value);
            using var json=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp.Path,"guard-result.json")));var value=json.RootElement;
            var writes=value.GetProperty("Writes").EnumerateArray().Select(x=>(x.GetProperty("Output").GetInt32(),x.GetProperty("Enabled").GetBoolean())).ToArray();
            if(scenario=="read-only")Assert.Empty(writes);
            else if(scenario=="clamp-fault")
            {
                Assert.DoesNotContain((3,false),writes);Assert.DoesNotContain((6,false),writes);
                Assert.Contains("独立顺序回原失败",string.Join("\n",Directory.GetFiles(Path.Combine(temp.Path,"logs"),"*_error.log",SearchOption.AllDirectories).Select(File.ReadAllText)));
            }
            else
            {
                Assert.All(value.GetProperty("Outputs").EnumerateArray(),x=>Assert.False(x.GetBoolean()));
                var off=writes.Where(x=>!x.Item2).Select(x=>x.Item1).ToArray();
                Assert.Equal(scenario=="in-flight"?new[]{1,2,3}:new[]{1,4,2,5,3,6},off);
            }
            if(scenario is "close" or "read-only" or "eof")Assert.True(owner.ExitCode==0,await errors);
        }
        finally
        {
            if(!owner.HasExited){owner.Kill();await owner.WaitForExitAsync();}
            if(guardPid.HasValue)await WaitGuardExit(guardPid.Value);
        }
    }
    [Fact] public async Task WrongOwnerIdentityFailsBeforeOpeningAnyNativeConnection()
    {
        using var temp=new Scratch();using var owner=Process.GetCurrentProcess();int opens=0;
        var configuration=new MotionGuardConfiguration(owner.Id,owner.StartTime.ToUniversalTime().Ticks-1,new(),Path.Combine(temp.Path,"logs"));
        using var input=new StringReader(JsonSerializer.Serialize(configuration)+"\n");using var output=new StringWriter();
        int code=await MotionGuardHost.RunAsync(input,output,_=>{opens++;return new SimulatedMotion();});
        Assert.Equal(1,code);Assert.Equal(0,opens);
        Assert.Contains("身份不匹配",JsonSerializer.Deserialize<MotionGuardReply>(output.ToString().Trim())!.Error);
    }
    [Fact] public async Task BrokenProtocolHomesPreviouslyActuatedMechanismsAndLogsError()
    {
        using var temp=new Scratch();using var owner=Process.GetCurrentProcess();using var card=new SimulatedMotion();
        var configuration=new MotionGuardConfiguration(owner.Id,owner.StartTime.ToUniversalTime().Ticks,new(),Path.Combine(temp.Path,"logs"));
        using var input=new StringReader(JsonSerializer.Serialize(configuration)+"\n"+JsonSerializer.Serialize(new MotionGuardRequest(1,"write",3,true))+"\ninvalid-json\n");
        using var output=new StringWriter();int code=await MotionGuardHost.RunAsync(input,output,_=>card);
        Assert.Equal(1,code);Assert.Equal(new[]{(3,true),(3,false)},card.Writes.ToArray());
        Assert.Contains("运动守护异常",string.Join("\n",Directory.GetFiles(Path.Combine(temp.Path,"logs"),"*_error.log",SearchOption.AllDirectories).Select(File.ReadAllText)));
    }
    private static async Task WaitFile(string path)
    {
        var timer=Stopwatch.StartNew();while(!File.Exists(path)){if(timer.Elapsed.TotalSeconds>15)throw new TimeoutException("未生成子进程验证文件："+path);await Task.Delay(25);}
        // File publication and process teardown are separate barriers; wait for a complete JSON write where applicable.
        if(path.EndsWith(".json"))
            while(true){try{using var json=JsonDocument.Parse(File.ReadAllBytes(path));return;}catch(Exception ex)when(ex is JsonException or IOException){if(timer.Elapsed.TotalSeconds>15)throw;await Task.Delay(25);}}
    }
    private static async Task WaitGuardExit(int pid)
    {
        Process? process=null;
        try{process=Process.GetProcessById(pid);await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));}
        catch(ArgumentException){ }
        finally{process?.Dispose();}
    }
}
