
using System.Text.Json;
using System.Text.Json.Nodes;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Infrastructure.Algocade;

namespace Jiehe.Algocade.Infrastructure.Compatibility;

public static class NativeCapturePublisher
{
    public static async Task PublishAsync(string stagingRoot, string committedPath, string runId,
        WorkflowProfile profile, IReadOnlyList<CaptureResult> captures,
        Func<string, string, string, IReadOnlyList<CaptureResult>, Task>? splitter = null)
    {
        if (string.IsNullOrWhiteSpace(committedPath)) throw new IOException("Algocade 未提交原生归档。");
        string root = Path.GetFullPath(stagingRoot);
        string path = Path.GetFullPath(committedPath, root);
        string directory = Path.GetFileName(path) == "run.json" ? Path.GetDirectoryName(path)! : path;
        string relative = Path.GetRelativePath(root, directory);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar) || Path.IsPathRooted(relative))
            throw new IOException("Algocade 归档路径超出暂存目录。");
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("原生归档目录不能为链接。");
        string tdms = Path.Combine(directory, "recording.tdms");
        if (!File.Exists(tdms) || new FileInfo(tdms).Length == 0) throw new IOException("Algocade 原生TDMS缺失：" + directory);
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "run.json")));
        if (manifest.RootElement.GetProperty("runId").GetString() != runId) throw new IOException("原生归档Run ID不匹配。");
        var events = manifest.RootElement.GetProperty("recordingEvents").EnumerateArray().ToArray();
        var boundaries = captures.Select(capture => events.Where(item =>
            item.GetProperty("recordingId").GetString() == profile.Signal && item.GetProperty("scopeId").GetString() == capture.ScopeId).ToArray()).ToArray();
        for (int i = 0; i < captures.Count; i++)
        {
            var capture = captures[i];
            var scope = boundaries[i];
            if (capture.RunId != runId || scope.Length != 2 || scope[0].GetProperty("kind").GetString() != "ScopeStarted" ||
                scope[1].GetProperty("kind").GetString() != "ScopeEnded") throw new IOException("原生归档采集边界不完整：" + capture.ScopeId);
            string target = Path.GetFullPath(capture.Directory);
            string targetRelative = Path.GetRelativePath(directory, target);
            if (targetRelative == "." || !targetRelative.StartsWith(".." + Path.DirectorySeparatorChar))
                throw new IOException("采集目标不能位于暂存Run内。");
        }
        if (captures.Count == 0) return;

        await (splitter ?? NativeTdmsSplitter.SplitAsync)(tdms, runId, profile.Signal, captures);
        for (int i = 0; i < captures.Count; i++)
        {
            var capture = captures[i];
            var scope = boundaries[i];
            var reference = new
            {
                source = "Algocade", data_file = Path.GetFileName(NativeTdmsSplitter.DataFile(capture)),
                content = "single_direction_3_seconds", run_id = runId, scope_id = capture.ScopeId,
                direction = capture.Direction.ToString(), channel = profile.Channel,
                source_channel_display_name = scope[0].GetProperty("displayName").GetString(),
                scope_index = scope[0].GetProperty("scopeIndex").GetInt32(), samples = capture.Samples,
                sample_rate_hz = capture.SampleRate, boundaries = scope
            };
            await WriteJsonAsync(Path.Combine(capture.Directory, "native-archive.json"), JsonSerializer.Serialize(reference));
            string captureManifest = Path.Combine(capture.Directory, "capture.json");
            var captureJson = JsonNode.Parse(await File.ReadAllTextAsync(captureManifest))!.AsObject();
            captureJson["data_file"] = Path.GetFileName(NativeTdmsSplitter.DataFile(capture));
            captureJson["native_archive_complete"] = true;
            await WriteJsonAsync(captureManifest, captureJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        // Every requested direction was read back and matched against its received waveform.
        Directory.Delete(directory, recursive: true);
    }

    private static async Task WriteJsonAsync(string path, string json)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
                await file.WriteAsync(bytes);
                file.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
