using Jiehe.Algocade.Core.Services;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class StabilityWithoutCeilingTests
{
    [Theory][InlineData(.4)][InlineData(2)][InlineData(-10)][InlineData(50)]
    public void StableLevelHasNoAmplitudeCeiling(double amplitude)
        =>Assert.True(StabilityMonitor.Evaluate(Enumerable.Repeat(amplitude,300).ToArray(),100,1000));
    [Fact] public void HighRmsZeroCenteredRotationCanBeStable()
    {
        var signal=Enumerable.Range(0,300).Select(i=>i%2==0?2d:-2d).ToArray();
        Assert.True(StabilityMonitor.Evaluate(signal,100,1000));
    }
    [Theory][InlineData(.3,true)][InlineData(-.3,true)][InlineData(.301,false)][InlineData(-.301,false)]
    public void AdjacentMedianDifferenceAllowsUpToPointThreeG(double step,bool expected)
    {
        var signal=Enumerable.Range(0,3).SelectMany(i=>Enumerable.Repeat(2+i*step,100)).ToArray();
        Assert.Equal(expected,StabilityMonitor.Evaluate(signal,100,1000));
    }
    [Theory][InlineData(double.NaN)][InlineData(double.PositiveInfinity)][InlineData(double.NegativeInfinity)]
    public void NonFiniteMeasurementsCannotPass(double invalid)
    {
        var signal=Enumerable.Repeat(2d,300).ToArray();signal[50]=invalid;
        Assert.False(StabilityMonitor.Evaluate(signal,100,1000));
    }
}
