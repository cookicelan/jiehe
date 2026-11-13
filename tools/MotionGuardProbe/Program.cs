using System.Diagnostics;
using System.Text.Json;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Infrastructure.Motion;

namespace Jiehe.MotionGuardProbe;

public static class ProbeProgram
{
    public static ProcessStartInfo StartInfo(string mode,string directory,string scenario)
    {
        var info=GuardedMotionController.CreateStartInfo("dotnet");info.ArgumentList.Clear();info.WorkingDirectory=AppContext.BaseDirectory;
        info.ArgumentList.Add("exec");
        info.ArgumentList.Add("--runtimeconfig");info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"Jiehe.Algocade.Tests.runtimeconfig.json"));
        info.ArgumentList.Add("--depsfile");info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"Jiehe.Algocade.Tests.deps.json"));
        info.ArgumentList.Add(typeof(ProbeProgram).Assembly.Location);
        foreach(string arg in new[]{mode,directory,scenario})info.ArgumentList.Add(arg);
        return info;
    }
    public static async Task<int> Main(string[] args)
    {
        if(args.Length!=3)return 2;
        string directory=args[1],scenario=args[2];Directory.CreateDirectory(directory);
        if(args[0]=="server")return await MotionGuardHost.RunAsync(Console.In,Console.Out,_=>new FakeCard(directory,scenario));
        if(args[0]!="owner")return 2;
        var controller=GuardedMotionController.Connect(new(){CylinderTimeoutSeconds=.25},Path.Combine(directory,"logs"),StartInfo("server",directory,scenario));
        File.WriteAllText(Path.Combine(directory,"owner-ready.json"),JsonSerializer.Serialize(new{GuardPid=controller.GuardProcessId}));
        if(scenario!="read-only")foreach(int n in new[]{3,2,1,6,5,4})controller.WriteOutput(n,true);
        File.WriteAllText(Path.Combine(directory,"armed"),"ready");
        if(scenario is "close" or "read-only"){controller.BeginShutdown();controller.Dispose();return 0;}
        if(scenario=="eof")Environment.Exit(0); // No managed Dispose: emulate process exit/pipe EOF.
        await Task.Delay(Timeout.Infinite);return 0;
    }
    private sealed class FakeCard(string directory,string scenario) : IMotionController
    {
        private readonly bool[] outputs=new bool[7];
        private readonly List<(int Output,bool Enabled)> writes=[];
        public string IpAddress=>"192.168.0.11";
        public bool ReadOutput(int n)=>outputs[n];
        public bool ReadInput(int n)
        {
            if(n is 7 or 14)return true;
            int first=n<=7?1:8,output=(n<=7?1:4)+(n-first)/2;
            bool work=outputs[output]||(scenario=="clamp-fault"&&output==5&&writes.Any(x=>x==(5,true)));
            return (n-first)%2==0?!work:work;
        }
        public void WriteOutput(int n,bool value)
        {
            writes.Add((n,value));outputs[n]=value;
            if(scenario=="in-flight"&&n==1&&value)
            {File.WriteAllText(Path.Combine(directory,"inside-native"),"ready");Thread.Sleep(750);}
        }
        public MotionIoSnapshot ReadSnapshot()=>new(StationIoMap.A.Read(this),StationIoMap.B.Read(this),DateTimeOffset.UtcNow);
        public void Dispose()=>File.WriteAllText(Path.Combine(directory,"guard-result.json"),JsonSerializer.Serialize(new
        {Writes=writes.Select(x=>new{x.Output,x.Enabled}),Outputs=outputs.Skip(1),Snapshot=ReadSnapshot()}));
    }
}
