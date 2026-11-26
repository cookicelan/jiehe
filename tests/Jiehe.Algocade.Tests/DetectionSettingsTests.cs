using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionSettingsTests
{
    [Fact] public void OldSecondsAndPercentagesAreNotMisreadAsPixelThresholds()
    {
        using var temp=new Scratch();string path=Path.Combine(temp.Path,"settings.json");
        File.WriteAllText(path,"{\"Detection\":{\"Enabled\":true,\"ParameterVersion\":\"old\",\"MaxDurationSeconds\":0.3,\"MinFrequencyPercent\":50,\"MaxAreaPercent\":10,\"EventGapSeconds\":0.05}}");
        var store=new BenchSettingsStore(path);var settings=store.Load();
        Assert.True(settings.Detection.Enabled);Assert.Equal(60,settings.Detection.WidthPixels);Assert.Equal(128,settings.Detection.LengthPixels);
        store.Save(settings with {StorageRoot=temp.Path,Detection=settings.Detection with{WidthPixels=25,LengthPixels=100,AreaPixels=1200,NgBoxCount=3}});
        var saved=store.Load().Detection;Assert.Equal(new DetectionRules(25,100,1200,3),saved.ToRules());
        string text=File.ReadAllText(path);Assert.DoesNotContain("EventGapSeconds",text);Assert.DoesNotContain("ParameterVersion",text);
    }
    [Fact] public void UpperLimitsRoundTripAndOldConfigurationKeepsThemDisabled()
    {
        using var temp=new Scratch();var store=new BenchSettingsStore(Path.Combine(temp.Path,"settings.json"));
        Assert.Null(store.Load().Detection.MaxWidthPixels);
        var settings=new BenchSettings{StorageRoot=temp.Path,Detection=new(){MaxWidthPixels=100,MaxLengthPixels=200,MaxAreaPixels=20000}};
        store.Save(settings);Assert.Equal(settings.Detection,store.Load().Detection);
        Assert.Equal(100,store.Load().Detection.ToRules()!.MaxWidthPixels);
    }
    [Theory][InlineData(-1,10,100,2)][InlineData(10,-1,100,2)][InlineData(10,10,-1,2)][InlineData(10,10,100,0)][InlineData(double.NaN,10,100,2)]
    public void InvalidPixelSettingsAreRejected(double width,double length,double area,int count)
        => Assert.Throws<ArgumentException>(()=>new DetectionSettings{WidthPixels=width,LengthPixels=length,AreaPixels=area,NgBoxCount=count}.Validate());
    [Fact] public void ExplicitOffIsPreserved()
    {
        using var temp=new Scratch();var store=new BenchSettingsStore(Path.Combine(temp.Path,"settings.json"));
        store.Save(new(){StorageRoot=temp.Path,Detection=new(){Enabled=false}});Assert.Null(store.Load().Detection.ToRules());
    }
}
