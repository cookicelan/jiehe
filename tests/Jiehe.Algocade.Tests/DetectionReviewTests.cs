using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionReviewTests
{
    // Synthetic thresholds exercise semantics; these are NOT customer-calibrated production values.
    internal static DetectionRules Rules => new("synthetic-tests-only", .01, .3, .4, 1, .0001, .12, .05);
    internal static DetectionBox Stutter(double x) => new(x, .1, x + .02, .9);
    private static DetectionReview Review(params DetectionBox[] boxes) => DetectionReviewer.Evaluate(boxes, BoxCoordinateSpace.Normalized, 600, 256, Rules, new());

    [Fact] public void EmptyListCompletesAsOk() { var r = Review(); Assert.True(r.Passed); Assert.Empty(r.Events); }
    [Fact] public void SingleStutterIsOk() { var r = Review(Stutter(.1)); Assert.True(r.Passed); Assert.Single(r.Events); Assert.Contains("1次", r.Reason); }
    [Fact] public void BlockOnlyIsOk() { var r = Review(new DetectionBox(.1, .1, .8, .9)); Assert.True(r.Passed); Assert.Empty(r.Events); Assert.False(r.Candidates[0].Accepted); }
    [Fact] public void IndependentStuttersAreNg() { var r = Review(Stutter(.1), Stutter(.5)); Assert.False(r.Passed); Assert.Equal(2, r.EventCount); }
    [Fact] public void MultipleFrequencyBoxesAtOneTimeCountOnce()
    {
        var r = Review(new(.1, .05, .12, .45), new(.1, .55, .12, .95));
        Assert.True(r.Passed); Assert.Single(r.Events); Assert.Equal(2, r.Events[0].BoxIndices.Length); Assert.Equal(2, r.DisplayBoxes.Length);
    }
    [Fact] public void WideBlockCannotBridgeIndependentEvents()
    {
        var r = Review(Stutter(.1), new(.09, .05, .9, .95), Stutter(.7));
        Assert.False(r.Passed); Assert.Equal(2, r.EventCount); Assert.Single(r.DisplayBoxes);
    }
    [Theory] [InlineData(.05, 1)] [InlineData(.0501, 2)]
    public void EventGapIncludesItsBoundary(double seconds, int count)
    {
        var r = Review(Stutter(.1), Stutter(.12 + seconds / 3)); Assert.Equal(count, r.EventCount);
    }
    [Fact] public void EventMergeIsTransitiveAndIndependentOfInputOrder()
    {
        var r = Review(Stutter(.16), Stutter(.1), Stutter(.13)); Assert.Single(r.Events); Assert.Equal(3, r.Events[0].BoxIndices.Length);
    }
    [Fact] public void DisplayOverlapIsTransitive()
    {
        var boxes = DetectionReviewer.MergeOverlapping([new(.1,.1,.3,.4), new(.25,.3,.45,.6), new(.4,.5,.6,.8)]);
        var b = Assert.Single(boxes); Assert.Equal(new DetectionBox(.1,.1,.6,.8), b);
    }
    [Fact] public void OuterRectangleCannotCreateAnArtificialConnection()
    {
        var boxes = DetectionReviewer.MergeOverlapping([new(0,0,.6,.2), new(.4,.1,.6,.6), new(.05,.4,.2,.5)]);
        Assert.Equal(2, boxes.Length);
    }
    [Fact] public void PixelAndNormalizedCoordinatesProduceSameDecision()
    {
        var pixel = DetectionReviewer.Evaluate([new(60,25.6,72,230.4)], BoxCoordinateSpace.Pixels, 600, 256, Rules, new());
        Assert.True(pixel.Passed); Assert.Single(pixel.Events); Assert.Equal(.06, pixel.Candidates[0].EndSeconds - pixel.Candidates[0].StartSeconds, 8);
    }
    [Fact] public void MarginsAreNotCountedAsEvents()
    {
        var r = DetectionReviewer.Evaluate([new(.01,.1,.02,.9)], BoxCoordinateSpace.Normalized, 600, 256, Rules,
            new(3, .1, 0, .9, 1)); Assert.Empty(r.Events);
    }
    [Fact] public void FrequencySpanAndAreaBothFilterCandidates()
    {
        Assert.Empty(Review(new DetectionBox(.1,.1,.12,.2)).Events);
        var r = DetectionReviewer.Evaluate([Stutter(.1)], BoxCoordinateSpace.Normalized, 600, 256, Rules with { MinArea = .03 }, new());
        Assert.Empty(r.Events); Assert.Contains("面积", r.Candidates[0].Reason);
    }
    [Theory]
    [InlineData(double.NaN, .2, .3, .4)] [InlineData(.1, .2, double.PositiveInfinity, .4)]
    [InlineData(-.1, .2, .3, .4)] [InlineData(.1, .2, 1.01, .4)] [InlineData(.3, .2, .1, .4)] [InlineData(.1, .2, .1, .4)]
    public void InvalidCoordinatesCannotBecomeOk(double x1, double y1, double x2, double y2)
        => Assert.Throws<InvalidDataException>(() => Review(new DetectionBox(x1, y1, x2, y2)));
    [Fact] public void InvalidRulesAndAxesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => DetectionReviewer.Evaluate([], BoxCoordinateSpace.Normalized, 600, 256, Rules with { CalibrationId = "" }, new()));
        Assert.Throws<ArgumentException>(() => DetectionReviewer.Evaluate([], BoxCoordinateSpace.Normalized, 600, 256, Rules, new(3, .5, 0, 1, 1)));
    }
}
