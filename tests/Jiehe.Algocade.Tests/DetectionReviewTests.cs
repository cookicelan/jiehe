using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionReviewTests
{
    // Synthetic thresholds exercise semantics, not customer calibration.
    internal static DetectionRules Rules => new(200, 50, 5000, 2);
    internal static DetectionBox Stutter(double x) => new(x, .1, x + .02, .9);
    private static DetectionReview Review(params DetectionBox[] boxes) => DetectionReviewer.Evaluate(boxes, BoxCoordinateSpace.Normalized, 600, 256, Rules, new());
    private static DetectionReview Pixels(DetectionRules rules, params DetectionBox[] boxes)
        => DetectionReviewer.Evaluate(boxes, BoxCoordinateSpace.Pixels, 600, 256, rules, new());

    [Fact] public void EmptyListCompletesAsOk()
    { var r = Review(); Assert.True(r.Passed); Assert.Equal(0,r.NgBoxCount); Assert.Empty(r.DisplayBoxes); }
    [Theory] [InlineData(11,5,10,1000,1000,"宽度")] [InlineData(5,11,1000,10,1000,"长度")]
    [InlineData(11,10,1000,1000,100,"面积")]
    public void AnyOneExceededDimensionRetainsAnNgBox(double width,double length,double widthLimit,double lengthLimit,double areaLimit,string reason)
    {
        var r=Pixels(new(widthLimit,lengthLimit,areaLimit,1),new DetectionBox(0,0,width,length));
        Assert.False(r.Passed);Assert.Equal(1,r.NgBoxCount);Assert.Single(r.DisplayBoxes);Assert.Contains(reason,Assert.Single(r.Candidates).Reason);
    }
    [Fact] public void AllDimensionsAtBoundaryAreNotExceededAndAreNotDrawn()
    {
        var r=Pixels(new(20,30,600,1),new DetectionBox(61,17,81,47));
        Assert.True(r.Passed);Assert.Empty(r.DisplayBoxes);Assert.Empty(r.MergedGroups);Assert.False(Assert.Single(r.Candidates).Accepted);
    }
    [Fact] public void FractionalPixelExceedanceIsNotRoundedAway()
    { Assert.False(Pixels(new(20,100,10000,1),new DetectionBox(0,0,20.0001,10)).Passed); }
    [Theory] [InlineData(1,false)] [InlineData(2,false)] [InlineData(3,true)]
    public void UserNgCountThresholdUsesMergedCountAndDoesNotSuppressNgDrawing(int threshold,bool passed)
    {
        var r=Pixels(new(200,50,5000,threshold),new(10,10,20,100),new(100,10,110,100));
        Assert.Equal(passed,r.Passed);Assert.Equal(2,r.NgBoxCount);Assert.Equal(2,r.DisplayBoxes.Length);
    }
    [Fact] public void SingleNgBoxStillDrawsWhenFinalResultIsOk()
    { var r=Review(Stutter(.1));Assert.True(r.Passed);Assert.Single(r.DisplayBoxes);Assert.Equal(1,r.NgBoxCount); }
    [Fact] public void LargeBlockNowFollowsPixelOrRuleInsteadOfOldTimeFrequencyExclusion()
    { var r=Review(new DetectionBox(.1,.1,.8,.9));Assert.True(Assert.Single(r.Candidates).Accepted);Assert.Single(r.DisplayBoxes); }
    [Theory] [InlineData(15,1)] [InlineData(15.001,2)] [InlineData(20,2)]
    public void FixedOverlapIncludesTwentyFivePercentButNotBelowOrEdgeTouch(double secondX,int count)
    {
        var r=Pixels(new(1,1000,10000,2),new(0,0,20,20),new(secondX,0,secondX+20,20));
        Assert.Equal(count,r.NgBoxCount);Assert.Equal(count,r.DisplayBoxes.Length);
    }
    [Fact] public void SmallContainedBoxMergesEvenThoughItsIouIsLessThanTwentyFivePercent()
    {
        var r=Pixels(new(1,1000,100000,2),new(0,0,100,100),new(20,20,25,25));
        Assert.Single(r.MergedGroups);Assert.Equal(new[]{0,1},r.MergedGroups[0].SourceBoxIndices);Assert.True(r.Passed);
    }
    [Fact] public void SameTimeButSeparateFrequencyBandsDoNotMerge()
    {
        var r=Pixels(new(1,1000,100000,2),new(10,0,20,20),new(10,30,20,50));
        Assert.Equal(2,r.NgBoxCount);Assert.False(r.Passed);
    }
    [Fact] public void RejectedBoxCannotBridgeNgBoxesOrAppearInOverlay()
    {
        var r=Pixels(new(1000,15,100000,2),new(0,0,20,20),new(15,5,35,15),new(30,0,50,20));
        Assert.False(r.Passed);Assert.Equal(2,r.NgBoxCount);Assert.False(r.Candidates[1].Accepted);
        Assert.Equal(new[]{0,2},r.MergedGroups.SelectMany(g=>g.SourceBoxIndices));Assert.Equal(2,r.DisplayBoxes.Length);
    }
    [Fact] public void SubthresholdBoxesDoNotGrowIntoAnNgBoxByMergingFirst()
    {
        var r=Pixels(new(20,20,400,1),new(0,0,20,20),new(15,0,35,20));
        Assert.All(r.Candidates,c=>Assert.False(c.Accepted));Assert.Empty(r.MergedGroups);Assert.Empty(r.DisplayBoxes);Assert.True(r.Passed);
    }
    [Fact] public void NgOverlapMergeIsTransitiveAndIndependentOfInputOrder()
    {
        DetectionBox[] boxes=[new(0,0,20,20),new(15,0,35,20),new(30,0,50,20)];
        var a=Pixels(new(1,1000,100000,2),boxes);var b=Pixels(new(1,1000,100000,2),boxes.Reverse().ToArray());
        Assert.Equal(new[]{0,1,2},Assert.Single(a.MergedGroups).SourceBoxIndices);Assert.Equal(a.DisplayBoxes,b.DisplayBoxes);
        Assert.Equal(50,a.DisplayBoxes[0].X2*600,8);
    }
    [Fact] public void EnlargedNgOuterRectanglesAreRecheckedForOverlap()
    {
        var r=Pixels(new(1,1000,100000,2),new(0,0,60,20),new(40,5,60,60),new(5,40,20,50));
        Assert.Single(r.MergedGroups);Assert.Equal(new[]{0,1,2},r.MergedGroups[0].SourceBoxIndices);
    }
    [Fact] public void PixelAndNormalizedCoordinatesHaveSamePixelDimensionsAndVerdict()
    {
        var r=Pixels(Rules,new DetectionBox(60,25.6,72,230.4));var normalized=Review(Stutter(.1));
        Assert.Equal(normalized.Passed,r.Passed);Assert.Equal(12,r.Candidates[0].WidthPixels,8);Assert.Equal(204.8,r.Candidates[0].LengthPixels,8);
        Assert.Equal(2457.6,r.Candidates[0].AreaPixels,8);Assert.Equal(normalized.DisplayBoxes[0].X2,r.DisplayBoxes[0].X2,10);
    }
    [Fact] public void PixelThresholdsDoNotDependOnLegacyPlotTimeOrPercentAxes()
    {
        var r=DetectionReviewer.Evaluate([new(1,10,5,100)],BoxCoordinateSpace.Pixels,600,256,Rules,new(10,.1,0,.9,1));
        Assert.Equal(1,r.NgBoxCount);Assert.Equal(90,r.Candidates[0].LengthPixels,8);
    }
    [Fact] public void NativeClippingMeasuresVisiblePixelBoxWhileRawInputStaysUnchanged()
    {
        DetectionBox box=new(10,-10,20,270);var r=DetectionReviewer.Evaluate([box],BoxCoordinateSpace.Pixels,600,256,Rules,new(),true);
        Assert.Equal(256,r.Candidates[0].LengthPixels);Assert.Equal(-10,box.Y1);Assert.Equal(270,box.Y2);
    }
    [Theory]
    [InlineData(double.NaN,.2,.3,.4)] [InlineData(.1,.2,double.PositiveInfinity,.4)]
    [InlineData(-.1,.2,.3,.4)] [InlineData(.1,.2,1.01,.4)] [InlineData(.3,.2,.1,.4)] [InlineData(.1,.2,.1,.4)]
    public void InvalidCoordinatesCannotBecomeOk(double x1,double y1,double x2,double y2)
        =>Assert.Throws<InvalidDataException>(()=>Review(new DetectionBox(x1,y1,x2,y2)));
    [Fact] public void InvalidRulesAndAxesAreRejected()
    {
        Assert.Throws<ArgumentException>(()=>Pixels(Rules with {NgBoxCount=0}));
        Assert.Throws<ArgumentException>(()=>DetectionReviewer.Evaluate([],BoxCoordinateSpace.Normalized,600,256,Rules,new(3,.5,0,1,1)));
    }
    [Fact] public void DisablingSecondaryPreservesOriginalModelVerdict()
    {
        var r=DetectionReviewer.Evaluate([new(1,1,2,2)],BoxCoordinateSpace.Pixels,600,256,null,new());
        Assert.False(r.Passed);Assert.False(r.SecondaryApplied);Assert.Null(r.NgBoxCount);Assert.Single(r.DisplayBoxes);
    }
}
