using Jiehe.Algocade.Core.Models;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class RuntimeResourceTests
{
    [Theory] [InlineData(StationId.A)] [InlineData(StationId.B)]
    public async Task RenamedModelDoesNotRequireLegacyFilenameBeforeLaunchingAlgocade(StationId station)
    {
        using var temp=new Scratch();var profile=WorkflowProfile.CurrentDetectionExport(station);
        File.WriteAllText(Path.Combine(temp.Path,profile.Workflow),"{\"nodes\":[{\"config\":{\"modelPath\":\"新模型.raw-rgb.onnx\"}}]}");
        File.WriteAllText(Path.Combine(temp.Path,"捷和电机.bnproj"),"{}");
        // This tests launch validation only; no model inference and no hardware access.
        File.WriteAllBytes(Path.Combine(temp.Path,"新模型.raw-rgb.onnx"),[1,2,3]);
        string missingExecutable=Path.Combine(temp.Path,"intentionally-missing-runtime.exe");
        await using var runtime=new RuntimeProcess();
        var error=await Assert.ThrowsAsync<FileNotFoundException>(()=>runtime.StartAsync(temp.Path,CancellationToken.None,executable:missingExecutable,profile:profile));
        Assert.Equal(missingExecutable,error.FileName);Assert.Contains("可执行文件配置无效",error.Message);
        Assert.False(File.Exists(Path.Combine(temp.Path,"model.raw-rgb.onnx")));Assert.Null(runtime.Address);
    }
    [Theory] [InlineData("捷和电机.bnproj")] [InlineData("捷和电机_左工位.workflow")]
    public async Task MissingProjectOrWorkflowStillFailsBeforeLaunch(string missing)
    {
        using var temp=new Scratch();var profile=WorkflowProfile.CurrentDetectionExport(StationId.A);
        foreach(string name in new[]{"捷和电机.bnproj",profile.Workflow})if(name!=missing)File.WriteAllText(Path.Combine(temp.Path,name),"{}");
        await using var runtime=new RuntimeProcess();
        var error=await Assert.ThrowsAsync<FileNotFoundException>(()=>runtime.StartAsync(temp.Path,CancellationToken.None,profile:profile));
        Assert.Equal(missing,error.FileName);
    }
}
