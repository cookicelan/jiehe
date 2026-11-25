using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Logging;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DailyInspectionReportTests
{
    private static readonly DateTimeOffset Started=new(2026,11,2,23,59,59,TimeSpan.FromHours(8));
    internal static StationAnalysisResult Result(Scratch temp,string id="one",StationId station=StationId.A,DateTimeOffset? started=null)
    {
        var context=new StationReportContext(temp.Path,started??Started,new(),"OK_01060732001_600_A75_20261102_235959");
        var request=StationAnalysisTests.Request(temp,id,station) with{Report=context};
        return new(request,new(false,1.234567890123,"高置信NG"),12);
    }
    internal static string Workbook(Scratch temp,string day="20261102")=>Path.Combine(temp.Path,"采集",day,"推理结果.xlsx");
    internal static List<Dictionary<string,string>> Cells(string path)
    {
        using var zip=ZipFile.OpenRead(path);using var file=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var xml=XDocument.Load(file);XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Assert.Equal("frozen",xml.Descendants(ns+"pane").Single().Attribute("state")!.Value);
        Assert.NotNull(xml.Root!.Element(ns+"autoFilter"));
        return xml.Descendants(ns+"row").Select(row=>row.Elements(ns+"c").ToDictionary(c=>c.Attribute("r")!.Value.TrimEnd("0123456789".ToCharArray()),c=>c.Element(ns+"v")?.Value??c.Element(ns+"is")?.Value??"")).ToList();
    }
    [Fact] public async Task ReferenceColumnsKeepManualTagAndNumericScoreSeparateFromModelVerdicts()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(Result(temp));await report.FlushAsync();var cells=Cells(Workbook(temp));
        Assert.Equal(2,cells.Count);
        Assert.Equal(new[]{"数据名字","原始标签","电机型号","产线","电机系列","工位","总判定"},new[]{"A","B","C","D","E","F","G"}.Select(column=>cells[0][column]));
        Assert.Equal(16,cells[0].Count);Assert.DoesNotContain(cells[0].Values,x=>x.Contains("路径"));
        Assert.Equal("综合指标分类分数",cells[0]["I"]);Assert.Equal("目标检测判定",cells[0]["J"]);
        Assert.Equal("OK",cells[1]["B"]);Assert.Equal("01060732001",cells[1]["C"]);Assert.Equal("高置信NG",cells[1]["H"]);
        Assert.Equal("1.234567890123",cells[1]["I"]);Assert.Equal("OK",cells[1]["J"]);Assert.Equal("NG",cells[1]["G"]);Assert.Equal("A工位",cells[1]["F"]);Assert.Equal("NG",cells[1]["N"]);
        using var zip=ZipFile.OpenRead(Workbook(temp));using var stream=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var xml=XDocument.Load(stream);XNamespace ns=xml.Root!.Name.Namespace;
        Assert.Null(xml.Descendants(ns+"c").Single(x=>x.Attribute("r")!.Value=="I2").Attribute("t"));
        Assert.Equal("A1:P2",xml.Root!.Element(ns+"autoFilter")!.Attribute("ref")!.Value);
        Assert.Equal("inlineStr",xml.Descendants(ns+"c").Single(x=>x.Attribute("r")!.Value=="C2").Attribute("t")!.Value);
        Assert.Empty(errors);
        string? artifacts=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(!string.IsNullOrEmpty(artifacts))File.Copy(Workbook(temp),Path.Combine(artifacts,"daily-inference-example.xlsx"),true);
    }
    [Theory][InlineData(true,false,true,"NG","OK")][InlineData(true,true,true,"OK","OK")][InlineData(false,true,false,"NG","NG")]
    public async Task DetrAndSvmAreCombinedIndependently(bool forward,bool reverse,bool svm,string final,string svmVerdict)
    {
        using var temp=new Scratch();await using var report=new DailyInspectionReport(_=>{});var original=Result(temp);
        report.Record(original with{Request=original.Request with{Forward=original.Request.Forward with{Passed=forward},Reverse=original.Request.Reverse with{Passed=reverse}},Svm=new(svm,-.5,"倾向OK")});
        await report.FlushAsync();var row=Cells(Workbook(temp))[1];Assert.Equal(final,row["G"]);Assert.Equal(svmVerdict,row["N"]);Assert.Equal(forward&&reverse?"OK":"NG",row["J"]);
    }
    [Fact] public async Task SameDayRestartKeepsBothStationsDeduplicatesCyclesAndDoesNotMixNextDay()
    {
        using var temp=new Scratch();var one=Result(temp);
        await using(var report=new DailyInspectionReport(_=>{})){report.Record(one);await report.FlushAsync();}
        await using(var report=new DailyInspectionReport(_=>{}))
        {
            report.Recover(temp.Path);report.Record(one);report.Record(Result(temp,"two",StationId.B));report.Record(Result(temp,"next",started:Started.AddSeconds(2)));await report.FlushAsync();
        }
        var rows=Cells(Workbook(temp));Assert.Equal(3,rows.Count);Assert.Equal(new[]{"A工位","B工位"},rows.Skip(1).Select(x=>x["F"]));
        Assert.Equal(2,Cells(Workbook(temp,"20261103")).Count);
    }
    [Fact] public async Task LockedExcelNeverLosesJournalAndRetriesAfterClose()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(Result(temp));await report.FlushAsync();byte[] before=File.ReadAllBytes(Workbook(temp));
        using(var locked=new FileStream(Workbook(temp),FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            report.Record(Result(temp,"two",StationId.B));await report.FlushAsync();
            Assert.Single(errors);Assert.Contains("占用",errors.Single());
            Assert.Equal(2,File.ReadLines(Path.Combine(temp.Path,"logs","20261102","判断记录.jsonl")).Count(x=>!string.IsNullOrWhiteSpace(x)));
            Assert.Equal(before,File.ReadAllBytes(Workbook(temp)));
        }
        await report.FlushAsync();Assert.Equal(3,Cells(Workbook(temp)).Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Workbook(temp))!,"*.tmp"));
    }
    [Fact] public async Task RecoveryRebuildsWorkbookAndPreservesDamagedJournalLine()
    {
        using var temp=new Scratch();await using(var report=new DailyInspectionReport(_=>{})){report.Record(Result(temp));await report.FlushAsync();}
        string journal=Path.Combine(temp.Path,"logs","20261102","判断记录.jsonl");File.AppendAllText(journal,"{partial");File.Delete(Workbook(temp));
        var errors=new ConcurrentQueue<string>();await using(var report=new DailyInspectionReport(errors.Enqueue))
        {report.Recover(temp.Path);report.Record(Result(temp,"two",StationId.B));await report.FlushAsync();}
        Assert.Contains(errors,x=>x.Contains("损坏"));Assert.Contains("{partial",File.ReadAllText(journal));Assert.Equal(3,Cells(Workbook(temp)).Count);
    }
    [Fact] public async Task TwoWritersDoNotOverwriteEachOthersRows()
    {
        using var temp=new Scratch();var errors=new ConcurrentQueue<string>();await using var first=new DailyInspectionReport(errors.Enqueue);await using var second=new DailyInspectionReport(errors.Enqueue);
        for(int i=0;i<12;i++){first.Record(Result(temp,"a"+i));second.Record(Result(temp,"b"+i,StationId.B));}
        await Task.WhenAll(first.FlushAsync(),second.FlushAsync());Assert.Equal(25,Cells(Workbook(temp)).Count);Assert.Empty(errors);
    }
    [Fact] public async Task ModelErrorAndCancelledAnalysisStayUnjudgedWithEmptyScore()
    {
        using var temp=new Scratch();await using var report=new DailyInspectionReport(_=>{});
        report.Record(Result(temp) with{Svm=new(null,Error:"软件关闭，综合指标分类尚未完成。"),Cancelled=true});await report.FlushAsync();var row=Cells(Workbook(temp))[1];
        Assert.Equal("未判定",row["G"]);Assert.Equal("未判定",row["N"]);Assert.Equal("",row["I"]);Assert.Contains("尚未完成",row["O"]);
    }
    [Fact] public async Task IncompletePairRecordsAvailableDirectionAndCannotBecomeOk()
    {
        using var temp=new Scratch();var result=Result(temp);await using var report=new DailyInspectionReport(_=>{});
        report.RecordIncomplete("incomplete",StationId.A,result.Request.Report!,[result.Request.Forward],"用户停止，反转未采集");await report.FlushAsync();
        var row=Cells(Workbook(temp))[1];Assert.Equal("OK",row["K"]);Assert.Equal("未完成",row["L"]);Assert.Equal("未判定",row["G"]);Assert.Equal("",row["I"]);Assert.Contains("用户停止",row["O"]);
    }
    [Fact] public async Task InvalidSaveLocationIsReportedWithoutCreatingFakeSuccessfulWorkbook()
    {
        using var temp=new Scratch();File.WriteAllText(Path.Combine(temp.Path,"logs"),"blocked");var errors=new ConcurrentQueue<string>();await using var report=new DailyInspectionReport(errors.Enqueue);
        report.Record(Result(temp));await report.FlushAsync();Assert.Contains(errors,x=>x.Contains("保存/恢复失败"));Assert.False(File.Exists(Workbook(temp)));
    }
    [Theory][InlineData(StationId.A)][InlineData(StationId.B)]
    public async Task PairUsesPinnedArchiveDateAndDiagnosticFoldersMoveUnderLogs(StationId station)
    {
        using var temp=new Scratch();var profile=WorkflowProfile.For(station);var fake=new FakeRuntime{Profile=profile};
        await using var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:new MemoryAudio()){ArchiveDate=new(2026,11,2)};
        await client.ConnectAsync(CancellationToken.None);
        var forward=await client.CaptureAsync("one",MotorDirection.Forward,CancellationToken.None);var reverse=await client.CaptureAsync("one",MotorDirection.Reverse,CancellationToken.None);
        Assert.Equal(Path.Combine(temp.Path,"采集","20261102",station+"工位"),Path.GetDirectoryName(forward.Directory));Assert.Equal(Path.GetDirectoryName(forward.Directory),Path.GetDirectoryName(reverse.Directory));
        Assert.StartsWith(Path.Combine(temp.Path,"logs"),client.DiagnosticDirectory);Assert.False(Directory.Exists(Path.Combine(temp.Path,"诊断")));
        var cycle=new AlternatingBenchReport(temp.Path);await cycle.FinishAsync();Assert.StartsWith(Path.Combine(temp.Path,"logs"),cycle.DirectoryPath);Assert.False(Directory.Exists(Path.Combine(temp.Path,"循环测试")));
    }
    [Fact] public async Task TextLabelsStartingWithEqualsAreNotExcelFormulas()
    {
        using var temp=new Scratch();var result=Result(temp);await using var report=new DailyInspectionReport(_=>{});
        report.Record(result with{Request=result.Request with{Report=result.Request.Report! with{Labels=new(){MotorModel="=1+1",Quality="NG"}}}});await report.FlushAsync();
        Assert.Equal("=1+1",Cells(Workbook(temp))[1]["C"]);
        using var zip=ZipFile.OpenRead(Workbook(temp));using var file=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();var xml=XDocument.Load(file);Assert.Empty(xml.Descendants(xml.Root!.Name.Namespace+"f"));
    }
}
