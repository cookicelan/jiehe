using System.Text.Json;
using Avalonia.Controls;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Persistence;
using Jiehe.Algocade.Infrastructure.Svm;
using Jiehe.Algocade.Infrastructure.Algocade;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class SvmNormalizationTests
{
    [Fact] public void FourIndependentDivisorsAndModelSurviveSettingsRoundTrip()
    {
        using var temp = new Scratch(); var store = new BenchSettingsStore(Path.Combine(temp.Path, "settings.json"));
        Assert.Equal(new SvmSettings(), store.Load().Svm);
        var settings = new SvmSettings { ModelPath = Path.Combine(temp.Path, "自定义模型.joblib"),
            AForwardDivisor = .1, AReverseDivisor = .2, BForwardDivisor = .3, BReverseDivisor = .4 };
        store.Save(new() { StorageRoot = temp.Path, Svm = settings });
        Assert.Equal(settings, store.Load().Svm);
        // Existing settings files have no SVM section.
        File.WriteAllText(Path.Combine(temp.Path, "settings.json"), "{}");
        Assert.Equal(new SvmSettings(), store.Load().Svm);
    }

    [Theory][InlineData(0)][InlineData(-1)][InlineData(double.NaN)][InlineData(double.PositiveInfinity)]
    public void RejectsInvalidDivisorInEveryStationAndDirection(double value)
    {
        foreach (var settings in new[] {
            new SvmSettings { AForwardDivisor = value }, new SvmSettings { AReverseDivisor = value },
            new SvmSettings { BForwardDivisor = value }, new SvmSettings { BReverseDivisor = value } })
            Assert.Throws<ArgumentException>(() => new BenchSettings { Svm = settings }.Validate());
    }

    [Theory][InlineData("relative.joblib")][InlineData("C:\\model.txt")]
    public void RejectsInvalidModelPath(string path) => Assert.Throws<ArgumentException>(() => new SvmInputSettings { ModelPath = path }.Validate());

    [Fact] public void RejectsOverflowAfterDividing() => Assert.Throws<ArgumentException>(() => SvmInputSettings.Divide([1], double.Epsilon));

    [Fact] public async Task QueueUsesCorrectFourDivisorsPreservesOriginalsAndRecordsConfiguration()
    {
        using var temp = new Scratch(); var svm = new MemorySvm();
        var settings = new SvmSettings { AForwardDivisor = 2, AReverseDivisor = 4, BForwardDivisor = 5, BReverseDivisor = 8 };
        await using var queue = new StationAnalysisQueue(svm);
        foreach (var station in new[] { StationId.A, StationId.B })
        {
            var request = StationAnalysisTests.Request(temp, station.ToString(), station) with { SvmInput = settings.ForStation(station) };
            var done = new TaskCompletionSource<StationAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Completed(StationAnalysisResult result) => done.TrySetResult(result);
            queue.Completed += Completed;
            Assert.True(queue.TryEnqueue(request));
            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); queue.Completed -= Completed;
            Assert.Null(result.Svm.Error);
            Assert.True(svm.Inputs.TryDequeue(out var input));
            Assert.Equal(station == StationId.A ? .005 : .002, input.Forward[0], 12);
            Assert.Equal(station == StationId.A ? .005 : .0025, input.Reverse[0], 12);
            Assert.All(request.Forward.CalibratedSamples, x => Assert.Equal(.01, x));
            Assert.All(request.Reverse.CalibratedSamples, x => Assert.Equal(.02, x));
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(request.Reverse.Directory, "inspection.json")));
            Assert.Equal(request.SvmInput.ForwardDivisor, report.RootElement.GetProperty("SvmInput").GetProperty("ForwardDivisor").GetDouble());
            Assert.Equal(request.SvmInput.ReverseDivisor, report.RootElement.GetProperty("SvmInput").GetProperty("ReverseDivisor").GetDouble());
        }
    }

    [Fact] public async Task InvalidDivisorNeverCallsModelOrReturnsOk()
    {
        using var temp = new Scratch(); var svm = new MemorySvm(); await using var queue = new StationAnalysisQueue(svm);
        var done = new TaskCompletionSource<StationAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Completed += result => done.TrySetResult(result);
        queue.TryEnqueue(StationAnalysisTests.Request(temp) with { SvmInput = new() { ReverseDivisor = 0 } });
        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, svm.Calls); Assert.Equal("未判定", result.Verdict); Assert.NotNull(result.Svm.Error);
    }
}

[Collection("AvaloniaUI")]
public sealed class SvmNormalizationUiTests
{
    [Fact] public async Task FullAlternatingCycleNormalizesBothDirectionsInBothStations()
    {
        using var temp = new Scratch(); await UiSession.Shared.Dispatch(async () =>
        {
            string path = Path.Combine(temp.Path, "settings.json");
            new BenchSettingsStore(path).Save(new() { StorageRoot = temp.Path, AutoRounds = 1, IntervalSeconds = 0, ReverseWaitSeconds = 0,
                Motion = new() { Enabled = true, FixtureSettleSeconds = 0, CylinderTimeoutSeconds = .5 },
                Svm = new() { AForwardDivisor = 2, AReverseDivisor = 4, BForwardDivisor = 5, BReverseDivisor = 8 } });
            using var card = new SimulatedMotion(); var svm = new MemorySvm();
            await using var model = new MainWindowViewModel(path, (p,s) => new BenchClient(temp.Path, s.StorageRoot, p,
                transport: new FakeRuntime { Profile = p, AutoContinuous = true, ThreeSecondSvmSignal = true }, audio: new MemoryAudio()), _ => card, svm);
            await model.StartCollectionAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CoordinatorTests.Wait(() => svm.Calls == 2);
            var inputs = svm.Inputs.ToArray();
            Assert.Equal(.005, inputs[0].Forward[0], 12); Assert.Equal(.005, inputs[0].Reverse[0], 12);
            Assert.Equal(.004, inputs[1].Forward[0], 12); Assert.Equal(.005, inputs[1].Reverse[0], 12);
            Assert.Equal(4, model.Completed); return true;
        }, CancellationToken.None);
    }

    [Fact] public async Task SettingsExposeFourIndependentInputsAndPersistThem()
    {
        using var temp = new Scratch(); await UiSession.Shared.Dispatch(async () =>
        {
            string path = Path.Combine(temp.Path, "settings.json");
            new BenchSettingsStore(path).Save(new() { StorageRoot = temp.Path });
            await using var model = new MainWindowViewModel(path, svm: new MemorySvm());
            var window = new MainWindow(model); window.Show(); model.SettingsCommand.Execute(null);
            string[] names = ["AForwardDivisorInput", "AReverseDivisorInput", "BForwardDivisorInput", "BReverseDivisorInput"];
            decimal[] values = [.12m, .23m, .34m, .45m];
            for (int i = 0; i < names.Length; i++) window.FindControl<NumericUpDown>(names[i])!.Value = values[i];
            string modelPath = Path.Combine(temp.Path, "新模型.joblib");
            window.FindControl<TextBox>("SvmModelPathInput")!.Text = modelPath;
            model.SaveSettingsCommand.Execute(null);
            var saved = new BenchSettingsStore(path).Load().Svm;
            Assert.Equal(.12, saved.AForwardDivisor); Assert.Equal(.23, saved.AReverseDivisor);
            Assert.Equal(.34, saved.BForwardDivisor); Assert.Equal(.45, saved.BReverseDivisor); Assert.Equal(modelPath, saved.ModelPath);
            await model.DisposeAsync(); window.Close(); return true;
        }, CancellationToken.None);
    }
}
