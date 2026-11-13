using Jiehe.Algocade.Core;
using Algocade.Workflow.Protocol;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed class StreamValidator(string runId, string endpoint)
{
    private bool ready, completed;
    private long sequence;
    public void Accept(DataEvent item)
    {
        if (completed) throw new InvalidDataException("completed 之后仍收到事件。");
        if (!ready)
        {
            if (item.Ready is not { AfterSequence: 0 }) throw new InvalidDataException("订阅缺少初始 ready=0。");
            ready = true;
            return;
        }
        if (item.Update is { } update)
        {
            if (update.RunId != runId || update.EndpointId != endpoint || update.Sequence != sequence + 1)
                throw new InvalidDataException($"订阅身份或序列不连续：{endpoint}，期望 {sequence + 1}，收到 {update.Sequence}。");
            sequence = update.Sequence;
        }
        else if (item.Completed is { } status)
        {
            if (status.RunId != runId || !WorkflowContract.IsTerminal(status.State))
                throw new InvalidDataException("订阅终态不合法。");
            completed = true;
        }
        else throw new InvalidDataException("重复 ready 或未知事件。");
    }
    public void End()
    {
        if (!completed) throw new InvalidDataException($"订阅提前结束，缺少 completed：{endpoint}。");
    }
}
