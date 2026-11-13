namespace Jiehe.Algocade.Core.Services;

public sealed record LiveWaveformSnapshot(double[] Samples,double DurationSeconds);

/// <summary>Bounded display-only history; min/max reduction retains short impacts between UI refreshes.</summary>
public sealed class LiveWaveformPreview
{
    public const double WindowSeconds=3;
    private readonly object gate=new();
    private double[] ring=[];
    private int head,count;
    private double rate;
    private long next;
    private string generation="";
    private bool capturing,capturedSignal,ended;
    public void BeginCapture()
    {
        lock(gate){Reset();capturing=true;capturedSignal=ended=false;}
    }
    public void EndCapture(){lock(gate){if(capturing)ended=true;}}
    private void Reset(){head=count=0;rate=0;next=0;generation="";}
    public void Push(double[] values,double sampleRate,long index,string currentGeneration,bool replace)
    {
        ValidateRate(sampleRate);
        if(values.Length==0)return;
        lock(gate)
        {
            if(capturing&&(capturedSignal||ended))return;
            PushCore(values,sampleRate,index,currentGeneration,replace,rolling:!capturing);
        }
    }
    // The saved Scope is authoritative; continuous data only supplies provisional live progress.
    public void PushCaptured(double[] values,double sampleRate,long index,string currentGeneration,bool replace)
    {
        if(values.Length==0)return;
        ValidateRate(sampleRate);
        lock(gate)
        {
            if(!capturing||ended)return;
            if(!capturedSignal){Reset();capturedSignal=true;}
            PushCore(values,sampleRate,index,currentGeneration,replace,rolling:false);
        }
    }
    private static void ValidateRate(double value)
    {if(!double.IsFinite(value)||value<=0||value>192000)throw new ArgumentOutOfRangeException(nameof(value));}
    private void PushCore(double[] values,double sampleRate,long index,string currentGeneration,bool replace,bool rolling)
    {
        int capacity=Math.Max(1,(int)Math.Round(sampleRate*WindowSeconds));
        if(ring.Length!=capacity){ring=new double[capacity];head=count=0;}
        if(rate!=sampleRate||generation!=currentGeneration||next!=index||replace)head=count=0;
        rate=sampleRate;generation=currentGeneration;next=index+values.Length;
        foreach(double value in values)
        {
            if(count==ring.Length)
            {
                if(!rolling)break;
                head=(head+1)%ring.Length;count--;
            }
            ring[(head+count++)%ring.Length]=value;
        }
    }
    public double[] Snapshot(int maximum=1024)=>Read(maximum).Samples;
    public LiveWaveformSnapshot Read(int maximum=1024)
    {
        if(maximum<2)throw new ArgumentOutOfRangeException(nameof(maximum));
        lock(gate)
        {
            double seconds=rate>0?count/rate:0;
            if(count<=maximum)return new(Enumerable.Range(0,count).Select(i=>ring[(head+i)%ring.Length]).ToArray(),seconds);
            int buckets=maximum/2;var result=new double[buckets*2];
            for(int b=0;b<buckets;b++)
            {
                int start=b*count/buckets,end=(b+1)*count/buckets,minIndex=start,maxIndex=start;
                double min=double.PositiveInfinity,max=double.NegativeInfinity;
                for(int i=start;i<end;i++){double value=ring[(head+i)%ring.Length];if(value<min){min=value;minIndex=i;}if(value>max){max=value;maxIndex=i;}}
                result[b*2]=minIndex<=maxIndex?min:max;result[b*2+1]=minIndex<=maxIndex?max:min;
            }
            return new(result,seconds);
        }
    }
    public static double DisplayRange(IEnumerable<double> values)
    {
        double peak=values.Where(double.IsFinite).Select(Math.Abs).DefaultIfEmpty().Max();
        if(peak==0)return .001;
        double extent=peak*1.15;if(!double.IsFinite(extent))extent=peak;
        double step=Math.Pow(10,Math.Floor(Math.Log10(extent))),factor=extent/step;
        double range=(factor<=1?1:factor<=2?2:factor<=5?5:10)*step;
        return Math.Max(.0001,double.IsFinite(range)?range:peak);
    }
}
