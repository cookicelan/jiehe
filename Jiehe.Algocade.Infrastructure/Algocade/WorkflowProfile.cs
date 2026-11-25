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
    public static WorkflowProfile CurrentDetectionExport(StationId station)
    {
        string endpoint = station == StationId.A ? "57a09e30-3ffe-4da3-bd31-c37a9399b6b9" : "e4bf5cd9-a9e7-4537-850b-e0881df3d12a";
        return For(station) with
        {
            Hash = station == StationId.A ? "64ee46c3e5c54e1b4905671b1215e1fa8619e3b6764c07bfa07512a1d5097f7f"
                : "17170fe095c7a27599227e0b1e58c43e71e492433010537993d093797778877f",
            BoxOutput = new(endpoint, "/algocade.workflow.v1.WorkflowRuntime/Observe_Recording_" + endpoint.Replace("-", ""),
                BoxCoordinateSpace.Pixels, null, new()) { PayloadFormat = DetectionBoxContract.NativeFormat }
        };
    }
    public string Channel => Station == StationId.A ? "CH0" : "CH1";
    public string Title => Station == StationId.A ? "左工位 / CH0" : "右工位 / CH1";
    public DetectionBoxContract? BoxOutput { get; init; }
    public string[] CaptureEndpoints => BoxOutput is { } boxes ? [Signal, Original, boxes.EndpointId] : [Signal, Original, Overlay, Prediction];
    public string[] ObservationIds => [Continuous, .. CaptureEndpoints];
}
