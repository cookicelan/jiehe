using Jiehe.Algocade.Core.Models;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class ExportedBoxTransportTests
{
    [Theory]
    [InlineData(StationId.A, "57a09e30-3ffe-4da3-bd31-c37a9399b6b9")]
    [InlineData(StationId.B, "e4bf5cd9-a9e7-4537-850b-e0881df3d12a")]
    public void ExplicitExportSubscriptionsReplaceLegacyPassedAndOverlay(StationId station, string boxes)
    {
        var p = WorkflowProfile.For(station);
        var methods = new[] { p.Signal, p.Original, p.Continuous, boxes }.ToDictionary(id => id,
            id => "/algocade.workflow.v1.WorkflowRuntime/Observe_Recording_" + id.Replace("-", ""));
        var transport = new GrpcRuntimeTransport("unused-project", profile: p, observationMethods: methods);
        Assert.Equal(4, transport.ObservationIds.Count);
        Assert.Contains(boxes, transport.ObservationIds);
        Assert.DoesNotContain(p.Prediction, transport.ObservationIds);
        Assert.DoesNotContain(p.Overlay, transport.ObservationIds);
    }
}
