using Jiehe.Algocade.Infrastructure.Logging;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DailyLogTests
{
    private sealed class Clock:TimeProvider
    {
        public DateTimeOffset Now=new(2026,10,29,23,59,59,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Now;
        public override TimeZoneInfo LocalTimeZone=>TimeZoneInfo.Utc;
    }
    [Fact] public async Task NormalAndErrorAreSeparateAndRestartOnlyAppends()
    {
        using var temp=new Scratch();var clock=new Clock();string normal=Path.Combine(temp.Path,"20261029","20261029.log"),error=Path.Combine(temp.Path,"20261029","20261029_error.log");
        Directory.CreateDirectory(Path.GetDirectoryName(normal)!);
        byte[] previous=System.Text.Encoding.UTF8.GetBytes("既有记录\r\n");File.WriteAllBytes(normal,previous);
        await using(var log=new SessionFileLog(temp.Path,clock))
        {Assert.Equal(normal,log.FilePath);Assert.Equal(error,log.ErrorFilePath);log.Write("正常测试完成");log.WriteError("异常及完整堆栈\n第二行");}
        await using(var log=new SessionFileLog(temp.Path,clock)){log.Write("重启后新增");}
        byte[] content=File.ReadAllBytes(normal);Assert.Equal(previous,content[..previous.Length]);
        string text=File.ReadAllText(normal);Assert.Contains("正常测试完成",text);Assert.Contains("重启后新增",text);Assert.DoesNotContain("异常及完整堆栈",text);
        string errors=File.ReadAllText(error);Assert.Contains("异常及完整堆栈\n第二行",errors);Assert.DoesNotContain("正常测试完成",errors);
        Assert.Empty(Directory.GetFiles(temp.Path));Assert.Equal(2,Directory.GetFiles(Path.Combine(temp.Path,"20261029")).Length);
    }
    [Fact] public async Task MidnightUsesEnqueueDateAndNeverEditsYesterday()
    {
        using var temp=new Scratch();var clock=new Clock();await using(var log=new SessionFileLog(temp.Path,clock))
        {log.Write("昨天");clock.Now=clock.Now.AddSeconds(2);log.Write("今天");log.WriteError("今天异常");Assert.EndsWith("20261030.log",log.FilePath);}
        Assert.Equal("昨天"+Environment.NewLine,File.ReadAllText(Path.Combine(temp.Path,"20261029","20261029.log")));
        Assert.Equal("今天"+Environment.NewLine,File.ReadAllText(Path.Combine(temp.Path,"20261030","20261030.log")));
        Assert.Contains("今天异常",File.ReadAllText(Path.Combine(temp.Path,"20261030","20261030_error.log")));
    }
    [Fact] public async Task ExistingRootLogIsPreservedAndNewEntriesUseDailyFolder()
    {
        using var temp=new Scratch();var clock=new Clock();string old=Path.Combine(temp.Path,"20261029.log");
        File.WriteAllText(old,"旧版记录");
        await using(var log=new SessionFileLog(temp.Path,clock)){log.Write("新版记录");}
        Assert.Equal("旧版记录",File.ReadAllText(old));
        Assert.Contains("新版记录",File.ReadAllText(Path.Combine(temp.Path,"20261029","20261029.log")));
    }
    [Fact] public async Task MultipleWritersCannotOverwriteOrInterleaveLines()
    {
        using var temp=new Scratch();var clock=new Clock();var logA=new SessionFileLog(temp.Path,clock);var logB=new SessionFileLog(temp.Path,clock);
        for(int i=0;i<100;i++){logA.Write("A-"+i);logB.Write("B-"+i);}
        await Task.WhenAll(logA.DisposeAsync().AsTask(),logB.DisposeAsync().AsTask());
        var lines=File.ReadAllLines(logA.FilePath);Assert.Equal(200,lines.Length);Assert.Equal(200,lines.Distinct().Count());
        Assert.Null(logA.Error);Assert.Null(logB.Error);
    }
}
