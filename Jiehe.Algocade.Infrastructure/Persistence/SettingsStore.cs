using System.Text.Json;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Persistence;

public sealed record AppSettings
{
    public ProductionSettings Production { get; init; } = new();
    public string StorageRoot { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JieheMotor", "Algocade", "results");
    public string PythonExe { get; init; } = Environment.GetEnvironmentVariable("BRC_DETR_PYTHON") ?? "python";
    public double Volume { get; init; } = .3;
    public void Validate()
    {
        if (Production is null) throw new ArgumentException("生产参数不能为空。");
        if (!Path.IsPathFullyQualified(StorageRoot) || string.IsNullOrWhiteSpace(PythonExe)) throw new ArgumentException("保存目录必须为绝对路径，Python 命令不能为空。");
        foreach (var value in new[] { Production.Line, Production.Series, Production.MotorModel })
            if (string.IsNullOrWhiteSpace(value) || value.Length > 40) throw new ArgumentException("产线、系列、型号不能为空，且最多40字。");
        if (!double.IsFinite(Production.ChangeoverSeconds) || Production.ChangeoverSeconds is < 0 or > 600) throw new ArgumentException("联调换向间隔须为0–600秒。");
        if (!double.IsFinite(Volume) || Volume is < 0 or > 1) throw new ArgumentException("音量须为0–100%。");
    }
}
public sealed class SettingsStore(string path)
{
    public AppSettings Load()
    {
        if (!File.Exists(path)) return new();
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? throw new InvalidDataException("参数文件为空。");
        settings.Validate(); return settings;
    }
    public void Save(AppSettings settings)
    {
        settings.Validate(); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var pending = path + ".tmp"; File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(settings, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(pending, path, true);
    }
}
