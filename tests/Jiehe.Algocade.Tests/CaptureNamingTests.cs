using System.Text.Json;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class CaptureNamingTests
{
    [Fact] public void UserExampleKeepsLeadingZerosAndUsesOneCalendarTimestamp()
        =>Assert.Equal("OK_01060732001_600_A75_20260907_111250",new CaptureLabels().Stem(new DateTime(2026,9,7,11,12,50)));
    [Theory][InlineData("", "model")][InlineData("../motor", "model")][InlineData("A/75", "line")][InlineData("600*", "series")][InlineData("NG?", "quality")]
    public void InvalidLabelsCannotBecomePaths(string value,string field)
    {
        var labels=field switch {"model"=>new CaptureLabels{MotorModel=value},"series"=>new(){MotorSeries=value},"line"=>new(){ProductionLine=value},_=>new(){Quality=value}};
        Assert.Throws<ArgumentException>(labels.Validate);
    }
    [Theory][InlineData(MotorDirection.Forward,"正转")][InlineData(MotorDirection.Reverse,"反转")]
    public async Task FolderWaveformAndImagesUseManualLabelsEvenWhenInferenceDisagrees(MotorDirection direction,string suffix)
    {
        using var temp=new Scratch();string stem="NG_01060732001_600_A75_20260907_111250_"+suffix;
        using var archive=new CaptureArchive(temp.Path,"NG_01060732001_600_A75_20260907_111250",direction,"run-1");
        foreach(string endpoint in WorkflowContract.Endpoints)archive.Accept(Frames.Frame(endpoint,passed:true));
        var result=await archive.Completion;Assert.True(result.Passed);Assert.Equal(stem,Path.GetFileName(result.Directory));
        Assert.Equal(stem+".tdms",Path.GetFileName(result.DataFile));Assert.True(File.Exists(result.DataFile));
        Assert.StartsWith(stem+"_原图_",Path.GetFileName(result.OriginalImage));Assert.StartsWith(stem+"_推理图_",Path.GetFileName(result.OverlayImage));
        using var manifest=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.Directory,"capture.json")));
        Assert.Equal(Path.GetFileName(result.DataFile),manifest.RootElement.GetProperty("data_file").GetString());
        var frames=File.ReadAllLines(Path.Combine(result.Directory,"frames.jsonl")).Select(x=>JsonDocument.Parse(x)).ToArray();
        try {Assert.Contains(frames,x=>x.RootElement.GetProperty("file").GetString()==Path.GetFileName(result.DataFile));}
        finally {foreach(var frame in frames)frame.Dispose();}
    }
    [Fact] public async Task ConcurrentSameSecondNamesNeverOverwriteExistingData()
    {
        using var temp=new Scratch();string serial="OK_01060732001_600_A75_20260907_111250";
        string[] folders=await Task.WhenAll(Enumerable.Range(0,12).Select(_=>Task.Run(()=>
        {using var archive=new CaptureArchive(temp.Path,serial,MotorDirection.Forward,"run-1");return archive.DirectoryPath;})));
        Assert.Equal(12,folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(Path.Combine(temp.Path,serial+"_正转"),folders);Assert.Contains(Path.Combine(temp.Path,serial+"_正转_02"),folders);
        Assert.Empty(Directory.GetDirectories(temp.Path,".capture-*"));
        Assert.All(folders,p=>Assert.True(File.Exists(Path.Combine(p,"capture.json"))));
    }
    [Fact] public void ExistingSameNamedFileIsPreservedAndCollisionGetsShortSuffix()
    {
        using var temp=new Scratch();string serial="OK_01060732001_600_A75_20260907_111250";
        string existing=Path.Combine(temp.Path,serial+"_反转");File.WriteAllText(existing,"existing data");
        using var archive=new CaptureArchive(temp.Path,serial,MotorDirection.Reverse,"run-1");
        Assert.Equal(existing+"_02",archive.DirectoryPath);Assert.Equal("existing data",File.ReadAllText(existing));
    }
    [Fact] public void OldSettingsReceiveLabelsWithoutChangingMotionOrSaveRoot()
    {
        using var temp=new Scratch();string path=Path.Combine(temp.Path,"settings.json");
        File.WriteAllText(path,JsonSerializer.Serialize(new{StorageRoot=temp.Path,Motion=new{IpAddress="192.168.0.33",SpinupSeconds=2}}));
        var settings=new BenchSettingsStore(path).Load();Assert.Equal(new CaptureLabels(),settings.Labels);
        Assert.Equal(temp.Path,settings.StorageRoot);Assert.Equal("192.168.0.33",settings.Motion.IpAddress);Assert.Equal(2,settings.Motion.SpinupSeconds);
    }
}
