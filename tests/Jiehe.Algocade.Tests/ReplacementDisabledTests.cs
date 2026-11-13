using System.Text.Json;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class ReplacementDisabledTests
{
    [Fact] public void NewSettingsAllowRepeatedTestsWithoutRemovingMotor()
    {
        using var temp=new Scratch();
        Assert.True(new BenchSettingsStore(Path.Combine(temp.Path,"settings.json")).Load().Motion.RepeatSameMotor);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public void ExistingSettingsDisableReplacementWaitWithoutChangingOtherValuesOrRewritingFile(bool oldRepeat)
    {
        using var temp=new Scratch();string path=Path.Combine(temp.Path,"settings.json");
        var original=new BenchSettings {StorageRoot=temp.Path,Motion=new(){RepeatSameMotor=oldRepeat,IpAddress="192.168.0.33",MotorPresentHigh=false,SpinupSeconds=2}};
        File.WriteAllText(path,JsonSerializer.Serialize(original));byte[] before=File.ReadAllBytes(path);
        var loaded=new BenchSettingsStore(path).Load();
        Assert.True(loaded.Motion.RepeatSameMotor);
        Assert.Equal(original.Motion with {RepeatSameMotor=true},loaded.Motion);
        Assert.Equal(before,File.ReadAllBytes(path));
    }

    [Theory][InlineData(StationId.A)][InlineData(StationId.B)]
    public async Task RepeatedVisitsKeepPresenceHighAndStillMoveAndHomeInOrder(StationId station)
    {
        using var card=new SimulatedMotion();var replacement=new MotorReplacementGate();var map=StationIoMap.For(station);
        replacement.Begin(station,false);
        for(int i=0;i<3;i++)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var visit=new FixtureVisit(card,station,new MotionSettings {CylinderTimeoutSeconds=.2},replacement,_=>{});
            await visit.EnterAsync(timeout.Token);await visit.BeginReturnHome();visit.ThrowIfFailed();
            Assert.True(card.ReadInput(map.MotorPresent));
        }
        var oneVisit=new[]{(map.SlideValve,true),(map.PressValve,true),(map.SensorValve,true),(map.SensorValve,false),(map.PressValve,false),(map.SlideValve,false)};
        Assert.Equal(Enumerable.Range(0,3).SelectMany(_=>oneVisit),card.Writes.ToArray());
    }
}
