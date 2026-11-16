using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Archives;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Persistence;
using Jiehe.Algocade.Infrastructure.Plc;
using Jiehe.Algocade.Infrastructure.Svm;
using Jiehe.Algocade.Infrastructure.Logging;

namespace Jiehe.Algocade.Desktop.Composition;

public sealed class DashboardServices : IAsyncDisposable
{
    public SettingsStore SettingsStore { get; }
    public AppSettings Settings { get; set; }
    public IAcquisitionClient Acquisition { get; }
    public IAudioMonitor Audio { get; }
    public IPlcClient Plc { get; }
    public InspectionRepository Repository { get; }
    public StabilityMonitor Stability { get; } = new();
    public RuntimeLogService Log { get; }
    public InspectionCoordinator Coordinator { get; }
    public string? StartupWarning { get; }
    private readonly ISvmInference svm;
    private readonly ArchiveOrganizer organizer;
    private readonly Dictionary<string, Task<string?>> archiveJobs = [];
    public DashboardServices(string? settingsPath = null, IAcquisitionClient? acquisition = null,
        IAudioMonitor? audio = null, ISvmInference? inference = null, IPlcClient? plc = null)
    {
        SettingsStore = new(settingsPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JieheMotor", "Algocade", "settings.json"));
        try { Settings = SettingsStore.Load(); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or ArgumentException)
        { Settings = new(); StartupWarning = "参数文件无法使用，已保留原文件并使用默认值：" + ex.Message; }
        var liveRoot = Path.Combine(Settings.StorageRoot, "Algocade原始归档");
        Acquisition = acquisition ?? new RealtimeAlgocadeClient(() => new GrpcRuntimeTransport(Path.Combine(AppContext.BaseDirectory, "AlgocadeProject"), liveRoot, production: true));
        Audio = audio ?? new WindowsAudioMonitor(); Audio.Volume = Settings.Volume;
        Plc = plc ?? new ManualPlcClient();
        svm = inference ?? new SvmInferenceService(Settings.PythonExe, Path.Combine(AppContext.BaseDirectory, "SvmRuntime"));
        Repository = new InspectionRepository(Settings.StorageRoot);
        Log = new RuntimeLogService(Path.Combine(Settings.StorageRoot, "logs"));
        organizer = new ArchiveOrganizer(liveRoot, Path.Combine(Settings.StorageRoot, "已整理归档"));
        Coordinator = new(Acquisition, Audio, svm, Repository, stability: Stability.GetStatus);
        Acquisition.Continuous += Stability.Push;
        Plc.EventReceived += (value, ct) => Coordinator.HandlePlcAsync(value, Settings.Production, ct);
        if (Acquisition is RealtimeAlgocadeClient client) client.Disconnected += Coordinator.MarkDisconnected;
    }
    public Task<string?> OrganizeCommittedAsync()
    {
        if (Acquisition is not RealtimeAlgocadeClient { CommittedArchivePath.Length: > 0 } value) return Task.FromResult<string?>(null);
        var path = value.CommittedArchivePath;
        lock (archiveJobs)
        {
            if (!archiveJobs.TryGetValue(path, out var task))
            { task = Organize(path); archiveJobs[path] = task; }
            return task;
        }
    }
    private async Task<string?> Organize(string path) => await organizer.OrganizeAsync(path).ConfigureAwait(false);
    public async ValueTask DisposeAsync()
    {
        Audio.Select(null);
        List<Exception> failures = [];
        bool cleanRun = false;
        try { await Plc.DisconnectAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        try { await Acquisition.DisconnectAsync().ConfigureAwait(false); cleanRun = true; } catch (Exception ex) { failures.Add(ex); }
        Coordinator.MarkDisconnected("会话已关闭，未完成结果保留为未判定。");
        try { await Coordinator.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        try { await svm.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        try { await Audio.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        Acquisition.Continuous -= Stability.Push;
        await Stability.DisposeAsync().ConfigureAwait(false);
        await Repository.DisposeAsync().ConfigureAwait(false);
        if (cleanRun)
        {
            try { var path = await OrganizeCommittedAsync().ConfigureAwait(false); if (path is not null) Log.Write("关闭时完成归档整理：" + path); }
            catch (Exception ex) { Log.Write("归档整理失败，原始归档仍可查询：" + ex.Message); }
        }
        await Log.DisposeAsync().ConfigureAwait(false);
        if (failures.Count > 0) throw new AggregateException(failures);
    }
}
