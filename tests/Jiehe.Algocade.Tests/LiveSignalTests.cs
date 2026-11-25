using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.Controls;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class LiveSignalTests
{
    [Fact] public void CaptureStartsAtZeroAndRetainsFirstThreeSecondsWithoutRolling()
    {
        var preview=new LiveWaveformPreview();preview.Push(Enumerable.Repeat(9d,1000).ToArray(),1000,0,"live",false);
        preview.BeginCapture();Assert.Empty(preview.Snapshot());Assert.Equal(0,preview.Read().DurationSeconds);
        for(int block=0;block<4;block++)preview.Push(Enumerable.Repeat((double)block+1,1000).ToArray(),1000,1000+block*1000,"live",false);
        var values=preview.Read();Assert.Equal(3,values.DurationSeconds);Assert.Equal(1,values.Samples[0]);Assert.Equal(3,values.Samples[^1]);Assert.DoesNotContain(4d,values.Samples);
    }
    [Fact] public void SavedScopeOverridesProvisionalDataAndStaysVisibleDuringChangeover()
    {
        var preview=new LiveWaveformPreview();preview.BeginCapture();preview.Push([9d,8d],2,100,"live",false);
        double[] recorded=[.1,-.2,.3,-.4,.5,-.6];preview.PushCaptured(recorded,2,7000,"capture",true);preview.EndCapture();
        preview.Push(Enumerable.Repeat(10d,10).ToArray(),2,102,"live",false);
        Assert.Equal(recorded,preview.Snapshot());Assert.Equal(3,preview.Read().DurationSeconds);Assert.Equal(.1,recorded[0]);
    }
    [Fact] public void ReverseCaptureResetsForwardDataAndEmptyEndPreservesLastSamples()
    {
        var preview=new LiveWaveformPreview();preview.BeginCapture();preview.PushCaptured([1,2,3,4,5,6],2,0,"forward",true);preview.EndCapture();
        preview.BeginCapture();Assert.Empty(preview.Snapshot());
        preview.PushCaptured([-.1,-.2],2,200,"reverse",false);preview.PushCaptured([-.3,-.4,-.5,-.6],2,202,"reverse",false);
        preview.PushCaptured([],0,0,"",false);preview.EndCapture();
        Assert.Equal(new[]{-.1,-.2,-.3,-.4,-.5,-.6},preview.Snapshot());Assert.Equal(3,preview.Read().DurationSeconds);
    }
    [Fact] public void ReplacementCaptureSnapshotsDoNotAccumulateDuplicateTime()
    {
        var preview=new LiveWaveformPreview();preview.BeginCapture();preview.PushCaptured([1,2],2,100,"capture",true);
        Assert.Equal(1,preview.Read().DurationSeconds);
        preview.PushCaptured([1,2,3,4,5,6],2,100,"capture",true);preview.EndCapture();
        Assert.Equal(new[]{1d,2,3,4,5,6},preview.Snapshot());Assert.Equal(3,preview.Read().DurationSeconds);
    }
    [Theory][InlineData(1000)][InlineData(51200)][InlineData(192000)]
    public void TimeWindowUsesSourceSamplesBeforeDisplayReduction(double rate)
    {
        var preview=new LiveWaveformPreview();Assert.Equal(0,preview.Read().DurationSeconds);
        preview.Push(new double[(int)(rate*.2)],rate,0,"first",false);
        Assert.Equal(.2,preview.Read().DurationSeconds,8);
        preview.Push(new double[(int)(rate*4)],rate,(long)(rate*.2),"first",false);
        var full=preview.Read();Assert.Equal(3,full.DurationSeconds,8);Assert.InRange(full.Samples.Length,1,1024);
        preview.Push([.01,.02],rate,1000000,"first",false);
        Assert.Equal(2/rate,preview.Read().DurationSeconds,8);
        preview.Push(new double[100],1000,0,"second",false);
        Assert.Equal(.1,preview.Read().DurationSeconds,8);
    }
    [Fact] public void PreviewRetainsImpactBetweenUiRefreshesAndBoundsHistory()
    {
        var preview=new LiveWaveformPreview();
        for(int frame=0;frame<20;frame++){var data=new double[1024];if(frame==5)data[11]=.05;preview.Push(data,51200,frame*1024,"live",false);}
        var current=preview.Snapshot();Assert.Equal(1024,current.Length);Assert.Contains(.05,current);
        for(int frame=20;frame<175;frame++)preview.Push(new double[1024],51200,frame*1024,"live",false);
        Assert.DoesNotContain(.05,preview.Snapshot());Assert.All(preview.Snapshot(),v=>Assert.Equal(0,v));
    }
    [Theory][InlineData("generation")][InlineData("replace")][InlineData("gap")]
    public void PreviewDoesNotMixUnrelatedSignalGenerations(string reset)
    {
        var preview=new LiveWaveformPreview();preview.Push(Enumerable.Repeat(.5,1024).ToArray(),51200,0,"first",false);
        preview.Push([.001,-.001],51200,reset=="gap"?4096:1024,reset=="generation"?"second":"first",reset=="replace");
        Assert.Equal(new[]{.001,-.001},preview.Snapshot());
    }
    [Fact] public void SmallWaveformHasVisibleLabelledRangeWithoutChangingItsValues()
    {
        double[] values=[.0005,-.0008,.001];var original=values.ToArray();
        double range=LiveWaveformPreview.DisplayRange(values);Assert.InRange(range,.001,.005);Assert.Equal(original,values);
        Assert.Equal(.001,LiveWaveformPreview.DisplayRange(new double[100]));
    }
    [Fact] public void AudioGainAmplifiesOnlyPlaybackAndCanBeChangedWithoutNewData()
    {
        var input=Enumerable.Range(0,4096).Select(i=>.001*Math.Sin(2*Math.PI*1000*i/51200)).ToArray();var original=input.ToArray();
        var low=new AudioRingBuffer{Volume=1,Gain=1};var high=new AudioRingBuffer{Volume=1,Gain=100};low.Configure(51200);high.Configure(51200);low.Append(input);high.Append(input);
        var a=new float[1024];var b=new float[1024];low.Read(a,0,a.Length);high.Read(b,0,b.Length);
        double ratio=Math.Sqrt(b.Sum(x=>(double)x*x)/a.Sum(x=>(double)x*x));Assert.InRange(ratio,99.99,100.01);Assert.Equal(original,input);
        high.Volume=0;high.Gain=1000;high.Read(b,0,b.Length);Assert.All(b,v=>Assert.Equal(0,v));
    }
    [Fact] public void AmplifiedImpactsStayFiniteAndWithinSelectedVolume()
    {
        var audio=new AudioRingBuffer{Volume=.3,Gain=1000};audio.Configure(51200);audio.Append([5,-5,100,-100,double.NaN]);
        var values=new float[5];audio.Read(values,0,values.Length);Assert.All(values,v=>Assert.True(float.IsFinite(v)&&Math.Abs(v)<=.300001));
    }
    [Theory][InlineData(0)][InlineData(1001)][InlineData(double.NaN)]
    public void InvalidSavedGainIsRejected(double gain)=>Assert.Throws<ArgumentException>(()=>new BenchSettings{ListeningGain=gain}.Validate());
    [Fact] public void ExistingSettingsDefaultToUsableGainAndNewGainIsPersisted()
    {
        using var temp=new Scratch();string path=Path.Combine(temp.Path,"settings.json");File.WriteAllText(path,"{}");var store=new BenchSettingsStore(path);
        Assert.Equal(100,store.Load().ListeningGain);store.Save(new BenchSettings{StorageRoot=temp.Path,ListeningGain=250});Assert.Equal(250,store.Load().ListeningGain);
    }
}

[Collection("AvaloniaUI")]
public sealed class LiveSignalUiTests
{
    private static int[] BlueColumns(Window window,WaveformControl plot,string path)
    {
        using(var frame=window.CaptureRenderedFrame()){Assert.NotNull(frame);frame.Save(path);}
        using var bitmap=SkiaSharp.SKBitmap.Decode(path);Assert.NotNull(bitmap);
        var origin=plot.TranslatePoint(new Point(0,0),window)!.Value;double scale=bitmap.Width/window.ClientSize.Width;
        var columns=new List<int>();
        for(int x=0;x<(int)(plot.Bounds.Width*scale);x++)
            for(int y=1;y<(int)(plot.Bounds.Height*scale)-1;y++)
            {
                var pixel=bitmap.GetPixel((int)(origin.X*scale)+x,(int)(origin.Y*scale)+y);
                if(pixel.Blue>220&&pixel.Red<80&&pixel.Green is >100 and <190){columns.Add((int)(x/scale));break;}
            }
        return columns.ToArray();
    }
    [Theory][InlineData(0)][InlineData(1)]
    public async Task RealTimePreviewAndListeningUseSameSmallSignalWithoutAffectingCapture(int selected)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new BenchSettings{StorageRoot=temp.Path,Station=selected,IntervalSeconds=0,ListeningGain=250});
            var fake=new FakeRuntime{OmitSignal=true};var audio=new MemoryAudio();BenchClient? client=null;await using var model=new MainWindowViewModel(path,(p,s)=>{fake.Profile=p;return client=new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);});
            var window=new MainWindow(model);window.Show();await model.ConnectAsync();var profile=fake.Profile!;
            Assert.Null(audio.SelectedStation);Assert.Empty(model.A.Waveform);Assert.Empty(model.B.Waveform);
            Task capture=model.RunCapturesAsync();await CoordinatorTests.Wait(()=>fake.Triggers==1);
            for(int part=0;part<20;part++)
            {
                var data=new DataUpdate{RunId="run-1",EndpointId=profile.Continuous,Sequence=part+1,GenerationId="live",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
                    Scope=new Scope{Id="run-live",Kind="run",Starts=part==0},Signal=new SignalBatch{SampleRateHz=51200,StartSampleIndex=part*1024,Measurement=new Measurement{Unit="g"},Source="BRC-6804",Channel=selected==0?"AI0":"AI1"}};
                data.Signal.Samples.Add(Enumerable.Range(0,1024).Select(i=>.001*Math.Sin(i*.1)));if(part==5)data.Signal.Samples[10]=.03;fake.Publish(data);
            }
            await CoordinatorTests.Wait(()=>audio.Heard.Count==20&&client!.Preview().DurationSeconds>=.4);model.Refresh();var station=selected==0?model.A:model.B;
            Assert.Contains(.03,station.Waveform);Assert.InRange(station.WaveformRange,.03,.1);Assert.Contains("g",station.WaveformScaleText);Assert.Equal(250,audio.Gain);Assert.Equal((StationId)selected,audio.SelectedStation);
            Assert.Contains(selected==0?"CH0":"CH1",model.CardStatus);Assert.Contains("0.03g",model.CardStatus);Assert.Equal(.03,audio.Heard[5].Samples[10]);
            Assert.Equal(.4,station.WaveformSeconds,8);Assert.Equal("0 s",station.WaveformStartText);Assert.Equal("1.5 s",station.WaveformMiddleText);
            var panel=window.FindControl<Jiehe.Algocade.Desktop.Views.StationPanel>(selected==0?"StationA":"StationB")!;
            Assert.Equal("0 s",panel.FindControl<TextBlock>("TimeAxisStart")!.Text);
            Assert.Equal("1.5 s",panel.FindControl<TextBlock>("TimeAxisMiddle")!.Text);Assert.Equal("3 s",panel.FindControl<TextBlock>("TimeAxisEnd")!.Text);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            var plot=panel.FindControl<WaveformControl>("StationWaveform")!;
            var partial=BlueColumns(window,plot,Path.Combine(temp.Path,"partial.png"));Assert.NotEmpty(partial);
            Assert.True(partial.Max()<=plot.Bounds.Width/6+3,$"0.4秒曲线不应铺满3秒坐标：末端{partial.Max()}，图宽{plot.Bounds.Width}");
            model.ListeningGain=50;Assert.Equal(50,audio.Gain);fake.Publish(Frames.Frame(profile.Signal));await capture;Assert.Equal(1,fake.Triggers);Assert.Equal(1,model.Completed);
            model.Refresh();Assert.Equal(3,station.WaveformSeconds);Assert.Equal(new[]{1d,-2,3,-4,5,-6},station.Waveform);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            var full=BlueColumns(window,plot,Path.Combine(temp.Path,"full.png"));Assert.NotEmpty(full);Assert.True(full.Max()>plot.Bounds.Width*5/6);
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(!string.IsNullOrEmpty(output)){using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);frame.Save(Path.Combine(output,$"small-signal-{selected}.png"));}
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
