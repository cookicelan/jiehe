using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionSettingsTests
{
    [Fact] public void ExistingSettingsEnableVisibleTrialRulesAndPersistChanges()
    {
        using var temp=new Scratch(); string path=Path.Combine(temp.Path,"settings.json"); File.WriteAllText(path,"{}");
        var store=new BenchSettingsStore(path); var settings=store.Load();
        Assert.True(settings.Detection.Enabled); var rules=settings.Detection.ToRules()!;
        Assert.Contains("未标定",rules.CalibrationId); Assert.Equal(.3,rules.MaxDurationSeconds); Assert.Equal(.5,rules.MinFrequencySpan); Assert.Equal(.1,rules.MaxArea);
        store.Save(settings with {StorageRoot=temp.Path,Detection=settings.Detection with{EventGapSeconds=.12,MaxAreaPercent=8}});
        Assert.Equal(.12,store.Load().Detection.ToRules()!.EventGapSeconds); Assert.Equal(.08,store.Load().Detection.ToRules()!.MaxArea);
    }
    [Theory] [InlineData("single",true,1)] [InlineData("block",true,0)] [InlineData("multiple",false,2)] [InlineData("duplicates",true,1)]
    public void DefaultUserRulesActuallyApplyAgreedEventPolicy(string sample,bool passed,int count)
    {
        DetectionBox[] boxes=sample switch {
            "single"=>[new(.1,0,.12,1)], "block"=>[new(.1,0,.6,1)],
            "multiple"=>[new(.1,0,.12,1),new(.6,0,.62,1)], _=>[new(.1,0,.12,.6),new(.1,.4,.12,1)]};
        var result=DetectionReviewer.Evaluate(boxes,BoxCoordinateSpace.Normalized,599,256,new DetectionSettings().ToRules(),new());
        Assert.True(result.SecondaryApplied); Assert.Equal(passed,result.Passed); Assert.Equal(count,result.EventCount);
    }
    [Theory] [InlineData("duration")] [InlineData("frequency")] [InlineData("area")] [InlineData("gap")] [InlineData("nan")]
    public void InvalidUiParametersAreRejected(string kind)
    {
        var value=new DetectionSettings(); value=kind switch {
            "duration"=>value with{MaxDurationSeconds=0}, "frequency"=>value with{MinFrequencyPercent=101},
            "area"=>value with{MinAreaPercent=11}, "gap"=>value with{EventGapSeconds=4}, _=>value with{MaxAreaPercent=double.NaN}};
        Assert.Throws<ArgumentException>(()=>value.Validate());
    }
    [Fact] public void ExplicitOffIsPreservedRatherThanSilentlyReenabled()
    {
        using var temp=new Scratch();var store=new BenchSettingsStore(Path.Combine(temp.Path,"settings.json"));
        store.Save(new(){StorageRoot=temp.Path,Detection=new(){Enabled=false}}); Assert.Null(store.Load().Detection.ToRules());
    }
}
