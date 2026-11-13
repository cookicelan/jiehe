using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Algocade;

/// <summary>Static identities from the author's left/right exports, never inferred from display labels.</summary>
public sealed record WorkflowProfile(StationId Station, string Workflow, string Hash, string Continuous,
    string Signal, string Original, string Overlay, string Prediction)
{
    public static WorkflowProfile Left { get; } = new(StationId.A, "捷和电机_左工位.workflow",
        "efe220a9dbd7c8bd92e9130ef57bf682154d9beb1d23d6790d7e12ba0fc817bb",
        "d87a68ad-8fc8-407d-93ac-795aa5910878", WorkflowContract.Signal, WorkflowContract.Original,
        WorkflowContract.Overlay, WorkflowContract.Passed);
    public static WorkflowProfile Right { get; } = new(StationId.B, "捷和电机_右工位.workflow",
        "d243cc92387bec999ad635760f3b42995d059d9fbefdac29ba476cf25ebf51c2",
        "cd409bd1-2c5e-4b0b-ba97-dc1bf7263e98", WorkflowContract.SignalB, WorkflowContract.OriginalB,
        WorkflowContract.OverlayB, WorkflowContract.PassedB);
    public static WorkflowProfile For(StationId station) => station == StationId.A ? Left : Right;
    public string Title => Station == StationId.A ? "左工位 / CH1" : "右工位 / CH2";
    public string[] CaptureEndpoints => [Signal, Original, Overlay, Prediction];
    public string[] ObservationIds => [Continuous, .. CaptureEndpoints];
}
