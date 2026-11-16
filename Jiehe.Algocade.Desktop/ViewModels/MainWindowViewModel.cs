using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop.Composition;
using Jiehe.Algocade.Infrastructure.Persistence;
using Jiehe.Algocade.Infrastructure.Plc;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    public DashboardServices Services { get; }
    public StationViewModel A { get; } = new(StationId.A);
    public StationViewModel B { get; } = new(StationId.B);
    public ObservableCollection<string> Logs { get; } = [];
    public ObservableCollection<string> Records { get; } = [];
    private readonly ConcurrentQueue<string> pendingLogs = new();
    private CancellationTokenSource? manual;
    private Task? manualTask;
    private readonly Task initialRecords;
    private readonly List<Task> archiveTasks = [];
    private bool connected, busy, settingsVisible, recordsVisible, manualVisible, closed;
    private string connection = "未连接", card = "未连接", audio = "音频设备待命", listening = "当前静音", notification = "PLC 尚未接入；手动联调不控制电机或机械动作。";
    private int total, ok, ng;
    private double volume;
    public string ProductionLine { get; set; }
    public string Series { get; set; }
    public string MotorModel { get; set; }
    public string StorageRoot { get; set; }
    public string PythonExe { get; set; }
    public bool FullAnalysis { get; set; }
    public decimal ChangeoverSeconds { get; set; }
    public bool IsHome => !SettingsVisible && !RecordsVisible;
    public bool SettingsVisible { get => settingsVisible; private set { if (Set(ref settingsVisible, value)) Changed(nameof(IsHome)); } }
    public bool RecordsVisible { get => recordsVisible; private set { if (Set(ref recordsVisible, value)) Changed(nameof(IsHome)); } }
    public bool ManualVisible { get => manualVisible; private set => Set(ref manualVisible, value); }
    public string Connection { get => connection; private set => Set(ref connection, value); }
    public string CardStatus { get => card; private set => Set(ref card, value); }
    public string AudioStatus { get => audio; private set => Set(ref audio, value); }
    public string Listening { get => listening; private set => Set(ref listening, value); }
    public string Notification { get => notification; private set => Set(ref notification, value); }
    public int Total { get => total; private set => Set(ref total, value); }
    public int Ok { get => ok; private set => Set(ref ok, value); }
    public int Ng { get => ng; private set => Set(ref ng, value); }
    public string Today => DateTime.Now.ToString("yyyy-MM-dd");
    public string PlcStatus => "PLC：" + Services.Plc.Status;
    public double Volume { get => volume; set { if (Set(ref volume, value)) Services.Audio.Volume = value / 100; } }
    public AsyncCommand ConnectCommand { get; }
    public AsyncCommand DisconnectCommand { get; }
    public AsyncCommand ManualACommand { get; }
    public AsyncCommand ManualBCommand { get; }
    public AsyncCommand SaveSettingsCommand { get; }
    public DelegateCommand HomeCommand { get; }
    public DelegateCommand SettingsCommand { get; }
    public AsyncCommand RecordsCommand { get; }
    public DelegateCommand ManualCommand { get; }
    public DelegateCommand OpenFolderCommand { get; }
    public MainWindowViewModel(DashboardServices services)
    {
        Services = services;
        var settings = services.Settings;
        ProductionLine = settings.Production.Line; Series = settings.Production.Series; MotorModel = settings.Production.MotorModel;
        StorageRoot = settings.StorageRoot; PythonExe = settings.PythonExe; FullAnalysis = settings.Production.FullAnalysis;
        ChangeoverSeconds = (decimal)settings.Production.ChangeoverSeconds; volume = settings.Volume * 100;
        ConnectCommand = new(ConnectAsync, Error, () => !connected && !busy && !closed);
        DisconnectCommand = new(DisconnectAsync, Error, () => connected || busy);
        ManualACommand = new(() => RunManualAsync(StationId.A), Error, () => connected && !busy && !closed);
        ManualBCommand = new(() => RunManualAsync(StationId.B), Error, () => connected && !busy && !closed);
        SaveSettingsCommand = new(SaveSettingsAsync, Error, () => !connected && !busy);
        HomeCommand = new(() => { SettingsVisible = RecordsVisible = false; });
        SettingsCommand = new(() => { RecordsVisible = false; SettingsVisible = true; });
        RecordsCommand = new(LoadRecordsAsync, Error);
        ManualCommand = new(() => ManualVisible = !ManualVisible);
        OpenFolderCommand = new(OpenFolder);
        services.Acquisition.Message += Log; services.Coordinator.Message += Log; services.Repository.Error += Log;
        if (services.StartupWarning is not null) { Notification = services.StartupWarning; Log(services.StartupWarning); }
        Log("PLC 接口已预留，当前无真实 PLC 连接。启动采集需手动确认。仅采集听音模式仍显示 Algocade 返回的图片结果。");
        initialRecords = InitializeRecordsAsync();
    }
    private async Task InitializeRecordsAsync() { try { await Services.Repository.ReadAsync().ConfigureAwait(false); } catch (Exception ex) { Log(ex.Message); } }
    public void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        pendingLogs.Enqueue(line); Services.Log.Write(line);
        while (pendingLogs.Count > 512) pendingLogs.TryDequeue(out _);
    }
    public void Error(Exception ex) { Notification = ex.GetBaseException().Message; Log("ERROR " + ex); }
    private void RefreshCommands()
    { ConnectCommand.Refresh(); DisconnectCommand.Refresh(); ManualACommand.Refresh(); ManualBCommand.Refresh(); SaveSettingsCommand.Refresh(); }
    public async Task ConnectAsync()
    {
        busy = true; Connection = "连接中…"; RefreshCommands();
        try { await Services.Acquisition.ConnectAsync(); connected = true; Connection = "运行中"; Notification = "采集已连接。PLC 未接入，请在手动联调中准备外部电机时序。"; }
        catch { Connection = "连接失败"; throw; }
        finally { busy = false; RefreshCommands(); }
    }
    public async Task DisconnectAsync()
    {
        manual?.Cancel(); Services.Audio.Select(null); busy = true; RefreshCommands();
        try
        {
            if (manualTask is { IsCompleted: false }) { try { await manualTask; } catch (Exception ex) { Log("联调结束：" + ex.Message); } }
            await Services.Acquisition.DisconnectAsync();
            Services.Coordinator.MarkDisconnected("采集会话已断开。");
            Connection = "已断开";
            // Native archive is committed now. Slow organizing runs independently of the next connection.
            archiveTasks.Add(OrganizeAsync());
        }
        finally { connected = false; busy = false; RefreshCommands(); }
    }
    private async Task OrganizeAsync()
    {
        try { var path = await Services.OrganizeCommittedAsync(); if (path is not null) Log("归档校验完成：" + path); }
        catch (Exception ex) { Log("归档整理未完成，原始文件保留：" + ex.Message); }
    }
    public Task RunManualAsync(StationId station)
    {
        if (manualTask is { IsCompleted: false } || busy || !connected) throw new InvalidOperationException("当前不能开始新的联调。");
        return manualTask = RunManualCoreAsync(station);
    }
    private async Task RunManualCoreAsync(StationId station)
    {
        if (Services.Plc is not ManualPlcClient plc) throw new InvalidOperationException("真实 PLC 模式不能使用手动事件入口。");
        busy = true; manual = new CancellationTokenSource(); RefreshCommands();
        var token = manual.Token; var key = Guid.NewGuid().ToString("N");
        Notification = $"手动联调 {station}：不会控制机械、电机通断或换向；请确保外部时序已准备好。";
        try
        {
            await plc.PublishAsync(station, PlcEventKind.ProductArrived, key, token);
            await plc.PublishAsync(station, PlcEventKind.ForwardStarted, key, token);
            var cycle = Services.Coordinator.GetCurrent(station)!;
            await cycle.Forward.WaveformReady.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            await plc.PublishAsync(station, PlcEventKind.Changeover, key, token);
            await Task.Delay(TimeSpan.FromSeconds(Services.Settings.Production.ChangeoverSeconds), token);
            await plc.PublishAsync(station, PlcEventKind.ReverseStarted, key, token);
            await cycle.Reverse.WaveformReady.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            await plc.PublishAsync(station, PlcEventKind.TestEnded, key, token);
            Notification = $"{station} 工位采集结束，后台结果独立更新；可联调另一个工位。";
        }
        catch
        {
            Services.Audio.Select(null); Services.Coordinator.MarkDisconnected("手动联调中止，当前数据不作完整判定。");
            await Services.Acquisition.DisconnectAsync(); connected = false; Connection = "联调已中止";
            throw;
        }
        finally { manual.Dispose(); manual = null; busy = false; RefreshCommands(); }
    }
    private Task SaveSettingsAsync()
    {
        var updated = new AppSettings { Production = new ProductionSettings(ProductionLine.Trim(), Series.Trim(), MotorModel.Trim(), FullAnalysis, (double)ChangeoverSeconds),
            StorageRoot = StorageRoot.Trim(), PythonExe = PythonExe.Trim(), Volume = Volume / 100 };
        Services.SettingsStore.Save(updated);
        Services.Settings = Services.Settings with { Production = updated.Production, Volume = updated.Volume };
        Notification = "设置已保存；保存目录和 Python 路径更改后请重启软件生效。"; Log(Notification);
        return Task.CompletedTask;
    }
    private async Task LoadRecordsAsync()
    {
        SettingsVisible = false; RecordsVisible = true;
        var records = await Services.Repository.ReadAsync();
        Records.Clear();
        foreach (var row in records.Take(300)) Records.Add($"{row.Started:yyyy-MM-dd HH:mm:ss}  {row.Station}  {row.Settings.Line} / {row.Settings.Series} / {row.Settings.MotorModel}  {row.Verdict}  {row.Id[..8]}");
    }
    private void OpenFolder()
    {
        try { Directory.CreateDirectory(Services.Settings.StorageRoot); Process.Start(new ProcessStartInfo(Services.Settings.StorageRoot) { UseShellExecute = true }); }
        catch (Exception ex) { Error(ex); }
    }
    public void Refresh()
    {
        Changed(nameof(PlcStatus));
        while (pendingLogs.TryDequeue(out var line)) { Logs.Insert(0, line); if (Logs.Count > 150) Logs.RemoveAt(Logs.Count - 1); }
        var selected = Services.Audio.SelectedStation;
        Listening = Services.Audio.Error is not null ? "听音异常，请检查音频设备" : selected is null ? "当前静音" : $"正在听音：{selected} 工位 / CH{(selected == StationId.A ? 1 : 2)}";
        AudioStatus = Services.Audio.Error is { } error ? "异常：" + error : selected is null ? "音频设备待命" : "正在播放";
        var latestA = Services.Coordinator.Latest(StationId.A); var latestB = Services.Coordinator.Latest(StationId.B);
        CardStatus = !Services.Acquisition.IsReady ? "未连接" : latestA is null || latestB is null ? "已连接 · 待双通道数据"
            : DateTimeOffset.Now - latestA.Value.Time > TimeSpan.FromSeconds(2) || DateTimeOffset.Now - latestB.Value.Time > TimeSpan.FromSeconds(2)
                ? "数据超时" : "在线 · CH1/CH2 数据正常";
        if (connected && !Services.Acquisition.IsReady) { connected = false; Connection = "会话已结束"; RefreshCommands(); }
        A.Refresh(Services.Coordinator, Services.Stability, selected); B.Refresh(Services.Coordinator, Services.Stability, selected);
        var today = Services.Repository.Snapshot().Where(x => x.Started.LocalDateTime.Date == DateTime.Now.Date).ToArray();
        Ok = today.Count(x => x.Verdict == "OK"); Ng = today.Count(x => x.Verdict == "NG"); Total = Ok + Ng;
    }
    public async ValueTask DisposeAsync()
    {
        if (closed) return; closed = true; manual?.Cancel(); Services.Audio.Select(null);
        if (manualTask is { IsCompleted: false }) { try { await manualTask; } catch (Exception ex) { Log("联调已中止：" + ex.Message); } }
        await initialRecords;
        await Task.WhenAll(archiveTasks);
        await Services.DisposeAsync(); A.Dispose(); B.Dispose();
    }
}
