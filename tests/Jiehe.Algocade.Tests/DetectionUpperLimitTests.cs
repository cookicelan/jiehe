using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using SkiaSharp;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionUpperLimitTests
{
    private static DetectionReview Review(DetectionRules rules,params DetectionBox[] boxes)
        =>DetectionReviewer.Evaluate(boxes,BoxCoordinateSpace.Pixels,600,256,rules,new());
    [Theory] [InlineData(11,5,10,100,10000,"宽度")] [InlineData(5,11,100,10,10000,"长度")]
    [InlineData(11,10,100,100,100,"面积")]
    public void AnyRawDimensionAboveUpperBypassesCount(double width,double length,double maxWidth,double maxLength,double maxArea,string reason)
    {
        var r=Review(new(1,1,1,3){MaxWidthPixels=maxWidth,MaxLengthPixels=maxLength,MaxAreaPixels=maxArea},new DetectionBox(0,0,width,length));
        Assert.Equal(1,r.NgBoxCount);Assert.Equal(1,r.UpperLimitNgCount);Assert.False(r.Passed);
        Assert.Contains(reason,Assert.Single(r.Candidates).UpperExceeded[0]);Assert.Contains("直接判",r.Reason);
    }
    [Fact] public void ExactUpperBoundaryDoesNotBypassCount()
    {
        var r=Review(new(1,1,1,2){MaxWidthPixels=20,MaxLengthPixels=30,MaxAreaPixels=600},new DetectionBox(61,17,81,47));
        Assert.True(r.Passed);Assert.Equal(0,r.UpperLimitNgCount);Assert.Empty(r.Candidates[0].UpperExceeded);
    }
    [Fact] public void MergedRectangleAboveUpperIsNotTreatedAsAnOversizedOriginalBox()
    {
        var r=Review(new(1,1000,100000,2){MaxWidthPixels=20},new(0,0,20,20),new(15,0,35,20));
        Assert.Single(r.MergedGroups);Assert.True(r.Passed);Assert.Equal(0,r.UpperLimitNgCount);
    }
    [Fact] public void OversizedOriginalStillCausesNgAfterMergingToOneBox()
    {
        var r=Review(new(1,1000,100000,3){MaxWidthPixels=20},new(0,0,30,20),new(15,0,35,20));
        Assert.Single(r.MergedGroups);Assert.False(r.Passed);Assert.Equal(1,r.UpperLimitNgCount);
    }
    [Fact] public void NoUpperLimitPreservesPreviousDecision()
    {var r=Review(new(1,1,1,2),new DetectionBox(0,0,599,255));Assert.True(r.Passed);Assert.Equal(0,r.UpperLimitNgCount);}
    [Theory] [InlineData(9,20,1000)] [InlineData(20,9,1000)] [InlineData(20,20,99)] [InlineData(double.NaN,20,1000)]
    public void UpperBelowLowerOrNonfiniteIsRejected(double width,double length,double area)
        =>Assert.Throws<ArgumentException>(()=>new DetectionRules(10,10,100,2){MaxWidthPixels=width,MaxLengthPixels=length,MaxAreaPixels=area}.Validate());
    [Theory] [InlineData(0,true)] [InlineData(1,true)] [InlineData(2,false)] [InlineData(3,false)]
    public void SavedOverlayHasThisDirectionsVerdictEvenForSingleNgBox(int scenario,bool passed)
    {
        using var temp=new Scratch();string original=Path.Combine(temp.Path,"original.png"),overlay=Path.Combine(temp.Path,"overlay.png");
        using(var source=new SKBitmap(600,256)){using var canvas=new SKCanvas(source);canvas.Clear(SKColors.White);using var bytes=source.Encode(SKEncodedImageFormat.Png,100);using var file=File.Create(original);bytes.SaveTo(file);}
        var rules=new DetectionRules(1,1,1,2);if(scenario==3)rules=rules with{MaxWidthPixels=20};
        DetectionBox[] boxes=scenario==0?[]:scenario==2?[new(10,80,40,180),new(100,80,130,180)]:[new(10,80,40,180)];
        var review=Review(rules,boxes);Assert.Equal(passed,review.Passed);
        DetectionOverlayRenderer.Write(original,overlay,review);
        using var bitmap=SKBitmap.Decode(overlay);Assert.Equal(passed?SKColors.ForestGreen:SKColors.Red,bitmap.GetPixel(590,10));
        using var unchanged=SKBitmap.Decode(original);Assert.Equal(SKColors.White,unchanged.GetPixel(590,10));
        string? artifacts=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(!string.IsNullOrEmpty(artifacts))File.Copy(overlay,Path.Combine(artifacts,$"verdict-scenario-{scenario}.png"),true);
    }
}
