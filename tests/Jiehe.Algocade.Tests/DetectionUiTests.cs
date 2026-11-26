using Avalonia.Controls;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Desktop.Views;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class DetectionUiTests
{
    [Theory] [InlineData(StationId.A, MotorDirection.Forward)] [InlineData(StationId.A, MotorDirection.Reverse)]
    [InlineData(StationId.B, MotorDirection.Forward)] [InlineData(StationId.B, MotorDirection.Reverse)]
    public async Task ExistingDirectionPanelDisplaysHostOverlayAndFullReviewReason(StationId station, MotorDirection direction)
    {
        using var temp = new Scratch(); var p = DetectionArchiveTests.Profile(station);
        using var archive = new CaptureArchive(temp.Path, "SN", direction, "run-1", p);
        archive.Accept(DetectionArchiveTests.Boxes(p, "scope-1", DetectionReviewTests.Stutter(.1), DetectionReviewTests.Stutter(.6)));
        archive.Accept(Frames.Frame(p.Signal)); archive.Accept(DetectionArchiveTests.Original(p, "scope-1"));
        var result = await archive.Completion;
        await UiSession.Shared.Dispatch(() =>
        {
            using var model = new DirectionViewModel("目标检测"); model.Complete(result, null);
            var panel = new DirectionPanel { DataContext = model }; var window = new Window { Content = panel, Width = 700, Height = 400 };
            window.Show();
            try
            {
                Assert.Same(model.OverlayImage, panel.FindControl<Image>("Spectrogram")!.Source);
                Assert.Contains("NG", model.ImageStatus); Assert.Contains("融合后NG框2个", model.DetailTooltip); Assert.Contains(result.ScopeId, model.DetailTooltip);
                model.SelectedImage = 0; Assert.Same(model.OriginalImage, panel.FindControl<Image>("Spectrogram")!.Source);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }
}
