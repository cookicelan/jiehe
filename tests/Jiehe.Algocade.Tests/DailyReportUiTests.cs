using System.Text.Json;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Jiehe.Algocade.Infrastructure.Logging;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class DailyReportUiTests
{
    [Fact] public async Task FullAlternatingFlowWritesBothStationsAndTheirSvmAndDetrResultsIntoOneDailyWorkbook()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,ReverseWaitSeconds=0,
                Labels=new(){Quality="OK",MotorModel="01060732001",MotorSeries="600",ProductionLine="A75"},
                Motion=new(){Enabled=true,CylinderTimeoutSeconds=.5,FixtureSettleSeconds=0}});
            using var card=new SimulatedMotion();var svm=new MemorySvm{Hook=_=>Task.FromResult(new SvmResult(false,1.25,"高置信NG"))};
            await using var model=new MainWindowViewModel(path,(p,s)=>new BenchClient(temp.Path,s.StorageRoot,p,
                transport:new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true,FixedPrediction=true},audio:new MemoryAudio()),_=>card,svm);
            await model.StartCollectionAsync();await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.SvmText=="综合指标分类：高置信NG"&&model.B.SvmText=="综合指标分类：高置信NG";});
            await model.DisposeAsync();Assert.Equal(4,model.Completed);Assert.Equal(2,svm.Calls);
            string workbook=Assert.Single(Directory.GetFiles(Path.Combine(temp.Path,"采集"),"推理结果.xlsx",SearchOption.AllDirectories));
            var rows=DailyInspectionReportTests.Cells(workbook);Assert.Equal(3,rows.Count);
            Assert.Equal(new[]{"A工位","B工位"},rows.Skip(1).Select(x=>x["F"]));
            Assert.DoesNotContain(rows[0].Values,x=>x.Contains("路径"));
            string day=Path.GetFileName(Path.GetDirectoryName(workbook))!;
            var records=File.ReadLines(Path.Combine(temp.Path,"logs",day,"判断记录.jsonl")).Where(x=>!string.IsNullOrWhiteSpace(x))
                .Select(x=>JsonSerializer.Deserialize<DailyInspectionReport.Row>(x)!).ToDictionary(x=>x.CycleId);
            foreach(var row in rows.Skip(1))
            {
                Assert.Equal("OK",row["B"]);Assert.Equal("01060732001",row["C"]);Assert.Equal("1.25",row["I"]);Assert.Equal("高置信NG",row["H"]);
                Assert.Equal("OK",row["J"]);Assert.Equal("NG",row["G"]);
                var record=records[row["P"]];Assert.True(Directory.Exists(record.ForwardDirectory));Assert.True(Directory.Exists(record.ReverseDirectory));
                Assert.Equal(Path.GetDirectoryName(workbook),Path.GetDirectoryName(Path.GetDirectoryName(record.ForwardDirectory)));
                using var inspection=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(record.ReverseDirectory,"inspection.json")));
                Assert.Equal(row["P"],inspection.RootElement.GetProperty("CycleId").GetString());
                Assert.Equal("01060732001",inspection.RootElement.GetProperty("Report").GetProperty("Labels").GetProperty("MotorModel").GetString());
            }
            Assert.False(Directory.Exists(Path.Combine(temp.Path,"循环测试")));Assert.False(Directory.Exists(Path.Combine(temp.Path,"诊断")));
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task StopBeforeReverseStillAddsIncompleteMotorToDailyReport()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,ReverseWaitSeconds=30});
            await using var model=new MainWindowViewModel(path,(p,s)=>new BenchClient(temp.Path,s.StorageRoot,p,
                transport:new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true,FixedPrediction=true},audio:new MemoryAudio()),svm:new MemorySvm());
            Task run=model.RunAlternatingAsync();await CoordinatorTests.Wait(()=>model.A.Forward.Image is not null);model.StopCommand.Execute(null);await run;await model.DisposeAsync();
            string workbook=Assert.Single(Directory.GetFiles(Path.Combine(temp.Path,"采集"),"推理结果.xlsx",SearchOption.AllDirectories));
            var row=Assert.Single(DailyInspectionReportTests.Cells(workbook).Skip(1));Assert.Equal("A工位",row["F"]);Assert.Equal("未判定",row["G"]);Assert.Equal("未完成",row["L"]);Assert.Equal("",row["I"]);return true;
        },CancellationToken.None);
    }
}
