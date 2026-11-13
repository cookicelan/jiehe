namespace Jiehe.Algocade.Core.Motion;

/// <summary>Latched manual outputs. Every toggle reads the device and verifies the write.</summary>
public sealed class OutputJog(IMotionController card)
{
    private readonly SemaphoreSlim serial=new(1,1);
    private readonly object gate=new();
    private readonly HashSet<int> active=[];
    private bool faulted;
    public int[] ActiveOutputs { get {lock(gate)return active.Order().ToArray();} }
    public bool HasActive { get {lock(gate)return active.Count>0;} }
    public async Task ToggleAsync(int number)
    {
        CheckNumber(number);await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            bool enable=!await Task.Run(()=>card.ReadOutput(number)).ConfigureAwait(false);
            if(enable&&faulted)throw new InvalidOperationException("手动输出尚未确认关闭，请先全部关闭或重新连接。");
            lock(gate)active.Add(number); // Track uncertain writes before issuing them.
            try {await WriteCheckedAsync(number,enable).ConfigureAwait(false);if(!enable)Forget(number);}
            catch(Exception original)
            {
                if(!enable){faulted=true;throw;}
                try {await WriteCheckedAsync(number,false).ConfigureAwait(false);Forget(number);}
                catch(Exception cleanup){faulted=true;throw new AggregateException(original,cleanup);}
                throw;
            }
        }
        finally {serial.Release();}
    }
    public async Task ReleaseAsync(int? expectedOutput=null)
    {
        await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach(int number in new[]{1,4,2,5,3,6})
            {
                bool owned;lock(gate)owned=active.Contains(number);
                if(!owned||(expectedOutput.HasValue&&expectedOutput!=number))continue;
                try {await WriteCheckedAsync(number,false).ConfigureAwait(false);Forget(number);}
                catch {faulted=true;throw;}
            }
        }
        finally {serial.Release();}
    }
    public async Task TurnOffAsync(int number)
    {
        CheckNumber(number);await serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock(gate)active.Add(number);
            try {await WriteCheckedAsync(number,false).ConfigureAwait(false);Forget(number);}
            catch {faulted=true;throw;}
        }
        finally {serial.Release();}
    }
    private void Forget(int number){lock(gate){active.Remove(number);if(active.Count==0)faulted=false;}}
    private Task WriteCheckedAsync(int number,bool value)=>Task.Run(()=>
    {
        card.WriteOutput(number,value);
        if(card.ReadOutput(number)!=value)throw new IOException($"OUT{number}写入{(value?1:0)}后回读不一致，请核对运动卡及接线。");
    });
    private static void CheckNumber(int number){if(number is <1 or >6)throw new ArgumentOutOfRangeException(nameof(number));}
}
