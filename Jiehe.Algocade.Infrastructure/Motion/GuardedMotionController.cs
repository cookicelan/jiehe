using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Jiehe.Algocade.Core.Motion;

namespace Jiehe.Algocade.Infrastructure.Motion;

/// <summary>The native connection lives in an independent process, not in the UI that Task Manager may terminate.</summary>
public sealed class GuardedMotionController : IMotionController,IShutdownMotionController
{
    private readonly object gate=new();
    private readonly Process process;
    private readonly MotionSettings settings;
    private readonly Task stderr;
    private long next;
    private bool disposed,broken;
    public string IpAddress=>settings.IpAddress;
    public int GuardProcessId=>process.Id;
    private GuardedMotionController(Process process,MotionSettings settings)
    {this.process=process;this.settings=settings;stderr=process.StandardError.ReadToEndAsync();}
    public static ProcessStartInfo CreateStartInfo(string executable)
    {
        var info=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8,
            WorkingDirectory=Path.GetDirectoryName(Path.GetFullPath(executable))!};
        info.ArgumentList.Add("--motion-guard");return info;
    }
    public static GuardedMotionController Connect(MotionSettings settings,string logDirectory,ProcessStartInfo? startInfo=null)
    {
        settings.Validate();
        var info=startInfo??CreateStartInfo(Path.Combine(AppContext.BaseDirectory,"Jiehe.MotionGuard.exe"));
        var process=Process.Start(info)??throw new IOException("无法启动独立运动守护进程。");
        var result=new GuardedMotionController(process,settings);
        try
        {
            using var owner=Process.GetCurrentProcess();
            process.StandardInput.WriteLine(JsonSerializer.Serialize(new MotionGuardConfiguration(owner.Id,owner.StartTime.ToUniversalTime().Ticks,settings,Path.GetFullPath(logDirectory))));
            process.StandardInput.Flush();result.ReadReply(0,TimeSpan.FromSeconds(25));return result;
        }
        catch {result.Abandon();throw;}
    }
    private MotionGuardReply ReadReply(long id,TimeSpan timeout)
    {
        string? line;
        try {line=process.StandardOutput.ReadLineAsync().WaitAsync(timeout).GetAwaiter().GetResult();}
        catch(Exception ex){broken=true;try{process.StandardInput.Close();}catch{ }throw new IOException("运动守护回复超时或管道故障；已关闭控制管道，守护进程将尝试顺序回原。",ex);}
        if(line is null){broken=true;throw new IOException("运动守护进程已结束；请查看当天错误日志。");}
        MotionGuardReply reply;
        try{reply=JsonSerializer.Deserialize<MotionGuardReply>(line)??throw new InvalidDataException("运动守护回复为空。");}
        catch(Exception ex)when(ex is JsonException or InvalidDataException)
        {broken=true;try{process.StandardInput.Close();}catch{ }throw new InvalidDataException("运动守护回复无效，控制管道已关闭并要求独立回原。",ex);}
        if(reply.Id!=id){broken=true;try{process.StandardInput.Close();}catch{ }throw new InvalidDataException("运动守护回复序号不匹配，控制管道已关闭。");}
        if(!reply.Ok)throw new IOException("运动守护执行失败："+reply.Error);
        return reply;
    }
    private MotionGuardReply Request(string operation,int number=0,bool enabled=false,TimeSpan? timeout=null)
    {
        lock(gate)
        {
            if(disposed)throw new ObjectDisposedException(nameof(GuardedMotionController));
            if(broken)throw new IOException("运动守护管道已中断，禁止继续写入。");
            long id=++next;
            try{process.StandardInput.WriteLine(JsonSerializer.Serialize(new MotionGuardRequest(id,operation,number,enabled)));process.StandardInput.Flush();}
            catch(Exception ex){broken=true;try{process.StandardInput.Close();}catch{ }throw new IOException("运动控制管道写入失败；已要求独立回原。",ex);}
            return ReadReply(id,timeout??TimeSpan.FromSeconds(10));
        }
    }
    public bool ReadInput(int number)=>Request("input",number).Value;
    public bool ReadOutput(int number)=>Request("output",number).Value;
    public MotionIoSnapshot ReadSnapshot()=>Request("snapshot").Snapshot??throw new InvalidDataException("运动守护未返回IO快照。");
    public void WriteOutput(int number,bool enabled)=>Request("write",number,enabled);
    public void BeginShutdown()=>Request("begin-shutdown");
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            try
            {
                if(broken)throw new IOException("控制管道已中断，独立回原结果须查看运动守护错误日志。");
                Request("close",timeout:TimeSpan.FromSeconds(settings.CylinderTimeoutSeconds*3+20));
                process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                if(process.ExitCode!=0)throw new IOException("运动守护异常退出，回原状态未确认。");
            }
            finally {disposed=true;Abandon();}
        }
    }
    private void Abandon()
    {
        // Never kill this child: it must retain the native connection long enough to home after UI death.
        try{process.StandardInput.Close();}catch{ }
        _=stderr;process.Dispose();
    }
}
