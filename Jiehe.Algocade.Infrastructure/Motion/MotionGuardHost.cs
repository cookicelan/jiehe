using System.Diagnostics;
using System.Text.Json;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Infrastructure.Logging;

namespace Jiehe.Algocade.Infrastructure.Motion;

public sealed record MotionGuardConfiguration(int OwnerPid,long OwnerStartTicks,MotionSettings Settings,string LogDirectory);
public sealed record MotionGuardRequest(long Id,string Operation,int Number=0,bool Enabled=false);
public sealed record MotionGuardReply(long Id,bool Ok,bool Value=false,MotionIoSnapshot? Snapshot=null,string? Error=null);

/// <summary>Owns the only native connection; stdin EOF or owner process termination performs independent ordered homing.</summary>
public static class MotionGuardHost
{
    public static async Task<int> RunAsync(TextReader input,TextWriter output,Func<MotionSettings,IMotionController>? factory=null)
    {
        SessionFileLog? fileLog=null;ShutdownMotionController? card=null;Process? owner=null;int exit=0;
        void Log(string text)=>fileLog?.Write("运动守护："+text);
        async Task Reply(MotionGuardReply value){await output.WriteLineAsync(JsonSerializer.Serialize(value));await output.FlushAsync();}
        try
        {
            string line=await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15))??throw new IOException("未收到运动守护配置。");
            var config=JsonSerializer.Deserialize<MotionGuardConfiguration>(line)??throw new InvalidDataException("运动守护配置为空。");
            config.Settings.Validate();
            if(!Path.IsPathFullyQualified(config.LogDirectory))throw new ArgumentException("守护日志目录必须为绝对路径。");
            fileLog=new(config.LogDirectory);
            owner=Process.GetProcessById(config.OwnerPid);
            if(owner.HasExited||owner.StartTime.ToUniversalTime().Ticks!=config.OwnerStartTicks)throw new IOException("检测主进程已结束或身份不匹配。");
            Task ownerExit=owner.WaitForExitAsync();
            card=new((factory??(s=>ZMotionController.Connect(s.IpAddress)))(config.Settings),config.Settings,Log);
            _=card.ReadSnapshot();Log($"已连接{config.Settings.IpAddress}，主进程PID={config.OwnerPid}；未写入输出。");
            await Reply(new(0,true));
            while(true)
            {
                Task<string?> read=input.ReadLineAsync();
                if(await Task.WhenAny(read,ownerExit)==ownerExit){Log("检测主进程已终止，开始独立顺序回原。");break;}
                string? requestLine=await read;
                if(requestLine is null){Log("主进程控制管道已关闭，开始顺序回原。");break;}
                if(ownerExit.IsCompleted){Log("检测主进程已终止，丢弃未执行指令。");break;}
                var request=JsonSerializer.Deserialize<MotionGuardRequest>(requestLine)??throw new InvalidDataException("守护指令为空。");
                try
                {
                    var current=card??throw new IOException("运动连接已经关闭。");
                    MotionGuardReply result;
                    switch(request.Operation)
                    {
                        case "input": result=new(request.Id,true,Value:current.ReadInput(request.Number));break;
                        case "output": result=new(request.Id,true,Value:current.ReadOutput(request.Number));break;
                        case "snapshot": result=new(request.Id,true,Snapshot:current.ReadSnapshot());break;
                        case "write": current.WriteOutput(request.Number,request.Enabled);result=new(request.Id,true);break;
                        case "begin-shutdown":current.BeginShutdown();result=new(request.Id,true);break;
                        case "close":
                            card=null;current.Dispose();Log("运动连接已正常关闭。");
                            await Reply(new(request.Id,true));return 0;
                        default:throw new InvalidDataException("未知运动守护指令。");
                    }
                    await Reply(result);
                }
                catch(Exception ex)
                {
                    fileLog.WriteError("运动守护指令失败："+ex);
                    await Reply(new(request.Id,false,Error:ex.ToString()));
                    if(request.Operation=="close")return 1;
                }
            }
        }
        catch(Exception ex)
        {
            exit=1;fileLog?.WriteError("运动守护异常："+ex);
            try{await Reply(new(0,false,Error:ex.ToString()));}catch{ }
        }
        finally
        {
            try {card?.Dispose();}
            catch(Exception ex){exit=1;fileLog?.WriteError("独立顺序回原失败："+ex);}
            owner?.Dispose();
            if(fileLog is not null)await fileLog.DisposeAsync();
        }
        return exit;
    }
}
