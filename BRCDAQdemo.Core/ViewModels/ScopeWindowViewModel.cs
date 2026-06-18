using BRCDAQdemo.Core.Lib;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using static BRCDAQdemo.Core.Lib.BRCSDK;

namespace BRCDAQdemo.Core.ViewModels
{
    public enum MotorDirection
    {
        Forward,
        Reverse
    }

    public sealed class AcquisitionBlock
    {
        public AcquisitionBlock(IList<ScopeWindowViewModel.ChannelProperty> channelProperties, Memory<double> points, double sampleRate, bool valuesAreScaled = false)
        {
            ChannelProperties = channelProperties;
            Points = points;
            SampleRate = sampleRate;
            ValuesAreScaled = valuesAreScaled;
        }

        public IList<ScopeWindowViewModel.ChannelProperty> ChannelProperties { get; }
        public Memory<double> Points { get; }
        public double SampleRate { get; }
        public bool ValuesAreScaled { get; }
    }

    public interface IRenderable
    {
        Task Render(AcquisitionBlock block);
    }

    public interface IAcquisitionFileWriter
    {
        Task WriteAsync(string filePath, MotorDirection direction, string motorName, double sampleRate, IReadOnlyList<ScopeWindowViewModel.ChannelProperty> channels, IReadOnlyList<double[]> channelData, CancellationToken cancellationToken);
    }

    public sealed class AcquisitionSettings
    {
        public string MotorName { get; set; } = "Motor001";
        public string FileLabelStatus { get; set; } = "OK";
        public string SaveFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData");
        public double SelectedSampleRate { get; set; }
        public int PointCount { get; set; } = 1024;
        public int AcquisitionSeconds { get; set; } = 5;
        public int StartDelaySeconds { get; set; }
        public int ReverseIntervalSeconds { get; set; } = 10;
        public string InferenceScriptFileName { get; set; } = ScopeWindowViewModel.BalancedBestScript;
        public double NgZeroMissThreshold { get; set; } = ScopeWindowViewModel.DefaultNgZeroMissThreshold;
        public double BalancedBestThreshold { get; set; } = ScopeWindowViewModel.DefaultBalancedBestThreshold;
        public List<ChannelSettings> Channels { get; set; } = new List<ChannelSettings>();
    }

    public sealed class ChannelSettings
    {
        public int Id { get; set; }
        public bool IsEnabled { get; set; }
        public bool ShowSignal { get; set; }
        public double SensitivityMvPerUnit { get; set; } = 100;
        public CouplingMode SelectedCoupling { get; set; } = CouplingMode.AC;
        public double SelectedCurrent { get; set; } = 4;
    }

    public partial class ScopeWindowViewModel : ObservableObject, IDisposable
    {
        public const string BalancedBestScript = "infer_tdms_ch1_pair_balanced_best.py";
        public const string NgZeroMissScript = "infer_tdms_ch1_pair_ng_zero_miss.py";
        public const string SixBandStrictScript = "infer_tdms_ch1_pair_six_band.py";
        public const string SixBandV5ModelKey = "six_band_threshold_v5";
        public const string Top8FeatureBoxplotScript = "plot_tdms_ch1_top8_feature_boxplots.py";
        public const string RtdetrPipelineScript = "tdms_ch1_stft_rtdetr_full_pipeline.py";
        public const double DefaultNgZeroMissThreshold = -0.02538463467964203;
        public const double DefaultBalancedBestThreshold = 0.5;

        private readonly string _settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.xml");
        private readonly string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", DateTime.Now.ToString("yyyyMMdd") + ".log");
        private BrcDevice _device;
        private CancellationTokenSource _startCts;
        private bool _disposed;
        private AcquisitionSettings _loadedSettings;
        private Process _inferenceProcess;
        private string _inferenceProcessPackageDir;
        private readonly SemaphoreSlim _inferenceLock = new SemaphoreSlim(1, 1);
        private Process _rtdetrProcess;
        private string _rtdetrProcessPackageDir;
        private readonly SemaphoreSlim _rtdetrLock = new SemaphoreSlim(1, 1);
        private string _currentCaptureTimestamp;

        public ScopeWindowViewModel()
        {
            _loadedSettings = LoadSettingsFromDisk();
            ApplyGeneralSettings(_loadedSettings);
        }

        public IRenderable Renderer { get; set; }
        public IAcquisitionFileWriter FileWriter { get; set; }

        public BrcDevice Device
        {
            get { return _device; }
            private set
            {
                if (_device == value)
                    return;

                _device = value;
                OnPropertyChanged(nameof(Device));
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(ConnectionText));
                OnPropertyChanged(nameof(IsConnected));
                OnPropertyChanged(nameof(StartButtonEnabled));
                OnPropertyChanged(nameof(DebugSettingsEnabled));
            }
        }

        public string Title => Device == null ? "电机采集程序" : "电机采集程序 - " + Device.ModuleInfo.ProductName;
        public bool IsConnected => Device != null;
        public string ConnectionText => Device == null ? "采集卡已断联" : "已连接：" + Device.ModuleInfo.ProductName + " / " + Device.ModuleInfo.DeviceId;
        public bool DebugSettingsEnabled => Device != null && !Started;
        public bool StartButtonEnabled => Device != null && !Started;
        public bool StopButtonEnabled => Started;
        public bool CanEditCapturedFiles => HasCapturedFiles && !Started && !InferenceBusy;
        public string ScanButtonText => Scanning ? "扫描中..." : "扫描/重连";

        [ObservableProperty]
        private ObservableCollection<ModuleInfo> moduleInfos = new ObservableCollection<ModuleInfo>();

        [ObservableProperty]
        private ModuleInfo selectedModule;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ScanButtonText))]
        private bool scanning;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DebugSettingsEnabled))]
        private bool connecting;

        [ObservableProperty]
        private ObservableCollection<ChannelProperty> channelProperties = new ObservableCollection<ChannelProperty>();

        [ObservableProperty]
        private ObservableCollection<string> logs = new ObservableCollection<string>();

        [ObservableProperty]
        private string motorName = "Motor001";

        [ObservableProperty]
        private string fileLabelStatus = "OK";

        [ObservableProperty]
        private string saveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData");

        [ObservableProperty]
        private double selectedSampleRate;

        [ObservableProperty]
        private int pointCount = 1024;

        [ObservableProperty]
        private int acquisitionSeconds = 5;

        [ObservableProperty]
        private int startDelaySeconds;

        [ObservableProperty]
        private int reverseIntervalSeconds = 10;

        [ObservableProperty]
        private double ngZeroMissThreshold = DefaultNgZeroMissThreshold;

        [ObservableProperty]
        private double balancedBestThreshold = DefaultBalancedBestThreshold;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(StartButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(StopButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(DebugSettingsEnabled))]
        [NotifyPropertyChangedFor(nameof(CanEditCapturedFiles))]
        private bool started;

        [ObservableProperty]
        private string statusMessage = "正在等待采集卡连接";

        [ObservableProperty]
        private bool forwardLampOn;

        [ObservableProperty]
        private bool reverseLampOn;

        [ObservableProperty]
        private string ngZeroMissInferenceResultText = "--";

        [ObservableProperty]
        private string ngZeroMissInferenceScoreText = "--";

        [ObservableProperty]
        private string ngZeroMissInferenceThresholdText = "--";

        [ObservableProperty]
        private string balancedBestInferenceResultText = "--";

        [ObservableProperty]
        private string balancedBestInferenceScoreText = "--";

        [ObservableProperty]
        private string balancedBestInferenceThresholdText = "--";

        [ObservableProperty]
        private string top8FeatureImagePath = string.Empty;

        [ObservableProperty]
        private string rtdetrInferenceResultText = "--";

        [ObservableProperty]
        private string rtdetrForwardResultText = "--";

        [ObservableProperty]
        private string rtdetrReverseResultText = "--";

        [ObservableProperty]
        private string rtdetrForwardImagePath = string.Empty;

        [ObservableProperty]
        private string rtdetrReverseImagePath = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditCapturedFiles))]
        private bool inferenceBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditCapturedFiles))]
        private bool hasCapturedFiles;

        [ObservableProperty]
        private string lastForwardFilePath = string.Empty;

        [ObservableProperty]
        private string lastReverseFilePath = string.Empty;

        [ObservableProperty]
        private string forwardFileNote = string.Empty;

        [ObservableProperty]
        private string reverseFileNote = string.Empty;

        [ObservableProperty]
        private string selectedInferenceScript = BalancedBestScript;

        private sealed class InferenceRunResult
        {
            public string ScriptFileName { get; set; }
            public string ResultText { get; set; } = "--";
            public string ScoreText { get; set; } = "--";
            public string ThresholdText { get; set; } = "--";
            public bool Success { get; set; }
            public string Error { get; set; } = string.Empty;
        }

        private sealed class RtdetrRunResult
        {
            public MotorDirection Direction { get; set; }
            public string ResultText { get; set; } = "--";
            public string ImagePath { get; set; } = string.Empty;
            public bool Success { get; set; }
            public string Error { get; set; } = string.Empty;
        }

        public partial class ChannelProperty : ObservableObject
        {
            public int Id { get; set; }

            [ObservableProperty]
            private bool isEnabled;

            [ObservableProperty]
            private bool showSignal;

            [ObservableProperty]
            private double sensitivityMvPerUnit = 100;

            [ObservableProperty]
            private CouplingMode selectedCoupling = CouplingMode.AC;

            partial void OnSelectedCouplingChanged(CouplingMode value)
            {
                if (value == CouplingMode.DC)
                    SelectedCurrent = 0;
                else if (SelectedCurrent <= 0)
                    SelectedCurrent = 4;
            }

            [ObservableProperty]
            private double selectedCurrent = 4;

            partial void OnSelectedCurrentChanged(double value)
            {
                if (value > 0)
                    SelectedCoupling = CouplingMode.AC;
            }
        }

        public async Task<bool> AutoScanAndConnectAsync()
        {
            if (_disposed)
                return false;

            return await ScanAndConnectAsync(true);
        }

        public async Task PreloadInferenceServiceAsync()
        {
            if (_disposed)
                return;

            try
            {
                string packageDir = ResolveRtdetrPackageDirectory();
                await _rtdetrLock.WaitAsync();
                try
                {
                    await EnsureRtdetrProcessAsync(packageDir, CancellationToken.None);
                }
                finally
                {
                    _rtdetrLock.Release();
                }
            }
            catch (Exception ex)
            {
                AddLog("RT-DETR模型预热失败：" + ex.Message);
            }
        }

        [RelayCommand]
        private async Task ScanAndConnectAsync()
        {
            await ScanAndConnectAsync(false);
        }

        [RelayCommand]
        private async Task<bool> ConnectSelectedModuleAsync()
        {
            if (_disposed)
                return false;

            if (SelectedModule == null)
            {
                AddLog("请先选择采集卡。");
                return false;
            }

            Connecting = true;
            StatusMessage = "正在连接采集卡";
            AddLog("正在连接采集卡：" + SelectedModule.DeviceId);

            try
            {
                BrcDevice device = await Task.Run(() => BRCSDK.Connect(SelectedModule));
                if (_disposed)
                {
                    device.Dispose();
                    return false;
                }

                DisconnectCurrentDevice();
                Device = device;
                InitializeDeviceChannels(device);
                StatusMessage = "采集卡已连接";
                AddLog("采集卡连接成功：" + device.ModuleInfo.ProductName);
                return true;
            }
            catch (Exception ex)
            {
                if (_disposed)
                    return false;

                DisconnectCurrentDevice();
                StatusMessage = "采集卡已断联";
                AddLog("连接失败：" + ex.Message);
                return false;
            }
            finally
            {
                if (!_disposed)
                {
                    Connecting = false;
                    OnPropertyChanged(nameof(DebugSettingsEnabled));
                }
            }
        }

        [RelayCommand]
        private void SaveSettings()
        {
            SaveSettingsToDisk(CreateSettingsSnapshot());
            AddLog("设置已保存：" + _settingsPath);
        }

        [RelayCommand]
        private async Task StartAsync()
        {
            if (Device == null || Renderer == null || FileWriter == null)
            {
                StatusMessage = "采集卡已断联";
                AddLog("无法开始采集：采集卡未连接。");
                return;
            }

            var activeChannels = ChannelProperties.Where(c => c.IsEnabled).ToList();
            if (activeChannels.Count == 0)
            {
                AddLog("请至少启用一个采集通道。");
                return;
            }

            Directory.CreateDirectory(SaveFolder);
            SaveSettingsToDisk(CreateSettingsSnapshot());
            ResetInferenceResult();
            ResetCapturedFileEditor();
            _currentCaptureTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _startCts = new CancellationTokenSource();
            Started = true;
            ForwardLampOn = false;
            ReverseLampOn = false;

            try
            {
                ConfigureDevice();
                if (StartDelaySeconds > 0)
                    await CountDownAsync(StartDelaySeconds, "等待采集开始", _startCts.Token);

                string forwardTdms = await CaptureDirectionAsync(MotorDirection.Forward, _startCts.Token);

                ForwardLampOn = false;
                if (ReverseIntervalSeconds > 0)
                    await CountDownAsync(ReverseIntervalSeconds, "等待切换反转", _startCts.Token);

                string reverseTdms = await CaptureDirectionAsync(MotorDirection.Reverse, _startCts.Token);

                LastForwardFilePath = forwardTdms;
                LastReverseFilePath = reverseTdms;
                HasCapturedFiles = true;

                await AnalyzeCapturedPairAsync(forwardTdms, reverseTdms, _startCts.Token);

                StatusMessage = "采集完成";
                AddLog("正转和反转采集完成。");
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "采集已停止";
                AddLog("采集已手动停止。");
            }
            catch (Exception ex)
            {
                StatusMessage = "采集异常";
                AddLog("采集异常：" + ex.Message);
            }
            finally
            {
                SafeStopDevice();
                ForwardLampOn = false;
                ReverseLampOn = false;
                Started = false;
                _currentCaptureTimestamp = null;
            }
        }

        [RelayCommand]
        private void Stop()
        {
            _startCts?.Cancel();
            SafeStopDevice();
        }

        [RelayCommand]
        private void ApplyForwardFileNote()
        {
            LastForwardFilePath = RenameCapturedFile(LastForwardFilePath, ForwardFileNote, "正转");
            ForwardFileNote = string.Empty;
        }

        [RelayCommand]
        private void ApplyReverseFileNote()
        {
            LastReverseFilePath = RenameCapturedFile(LastReverseFilePath, ReverseFileNote, "反转");
            ReverseFileNote = string.Empty;
        }

        private string RenameCapturedFile(string filePath, string note, string directionText)
        {
            if (Started || InferenceBusy)
            {
                AddLog("采集或推理进行中，暂不能修改" + directionText + "文件名。");
                return filePath;
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                AddLog("未找到可修改的" + directionText + "文件。");
                return filePath;
            }

            string safeNote = SanitizeFileName(note?.Trim() ?? string.Empty);
            if (string.IsNullOrWhiteSpace(safeNote))
            {
                AddLog("请先填写" + directionText + "备注。");
                return filePath;
            }

            string directory = Path.GetDirectoryName(filePath) ?? SaveFolder;
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            string extension = Path.GetExtension(filePath);
            string newPath = GetAvailableFilePath(directory, fileName + "_" + safeNote, extension);

            try
            {
                File.Move(filePath, newPath);
                AddLog(directionText + "文件已重命名：" + newPath);
                return newPath;
            }
            catch (Exception ex)
            {
                AddLog(directionText + "文件重命名失败：" + ex.Message);
                return filePath;
            }
        }

        private void ResetCapturedFileEditor()
        {
            HasCapturedFiles = false;
            LastForwardFilePath = string.Empty;
            LastReverseFilePath = string.Empty;
            ForwardFileNote = string.Empty;
            ReverseFileNote = string.Empty;
        }

        private async Task<bool> ScanAndConnectAsync(bool autoSelectFirst)
        {
            if (_disposed)
                return false;

            if (Scanning || Connecting)
                return Device != null;

            Scanning = true;
            StatusMessage = "正在扫描采集卡";
            AddLog("开始扫描采集卡。");

            List<ModuleInfo> modules;
            try
            {
                modules = await Task.Run(() => BRCSDK.ScanModules());
            }
            catch (Exception ex)
            {
                if (_disposed)
                    return false;

                Scanning = false;
                StatusMessage = "采集卡已断联";
                AddLog("扫描失败：" + ex.Message);
                return false;
            }

            if (_disposed)
                return false;

            ModuleInfos = new ObservableCollection<ModuleInfo>(modules);
            Scanning = false;

            if (ModuleInfos.Count == 0)
            {
                DisconnectCurrentDevice();
                StatusMessage = "采集卡已断联";
                AddLog("未扫描到采集卡。");
                return false;
            }

            SelectedModule = autoSelectFirst || SelectedModule == null ? ModuleInfos.First() : SelectedModule;
            return await ConnectSelectedModuleAsync();
        }

        private void InitializeDeviceChannels(BrcDevice device)
        {
            if (_loadedSettings.SelectedSampleRate > 0 && device.ModuleInfo.SampleRateOptions.Contains(_loadedSettings.SelectedSampleRate))
                SelectedSampleRate = _loadedSettings.SelectedSampleRate;
            else
                SelectedSampleRate = device.ModuleInfo.SampleRateOptions.FirstOrDefault();

            PointCount = Math.Max(1, _loadedSettings.PointCount);

            ChannelProperties.Clear();
            for (int i = 0; i < device.ModuleInfo.ChannelCount; i++)
            {
                int channelId = i + 1;
                ChannelSettings saved = _loadedSettings.Channels.FirstOrDefault(c => c.Id == channelId);
                ChannelProperties.Add(new ChannelProperty
                {
                    Id = channelId,
                    IsEnabled = saved == null ? channelId == 1 : saved.IsEnabled,
                    ShowSignal = saved == null ? channelId == 1 : saved.ShowSignal,
                    SensitivityMvPerUnit = saved == null ? 100 : saved.SensitivityMvPerUnit,
                    SelectedCoupling = SelectDefaultCoupling(device, saved),
                    SelectedCurrent = SelectDefaultCurrent(device, saved)
                });
            }
        }

        private void ConfigureDevice()
        {
            AddLog("正在配置采集卡。");
            Device.SetModulePropertyClockSource(SourceType.ONBOARD);
            Device.SetModulePropertyTrigerSource(SourceType.ONBOARD);
            Device.SetModulePropertySampleRate(SelectedSampleRate);
            SelectedSampleRate = Device.GetModulePropertySampleRate();

            for (int i = 0; i < ChannelProperties.Count; i++)
            {
                var channel = ChannelProperties[i];
                Device.SetChannelPropertyEnabled(i, channel.IsEnabled);

                if (channel.SelectedCoupling == CouplingMode.AC)
                {
                    Device.SetChannelPropertyCouplingMode(i, channel.SelectedCoupling);
                    Device.SetChannelPropertyCurrent(i, channel.SelectedCurrent);
                }
                else
                {
                    Device.SetChannelPropertyCurrent(i, channel.SelectedCurrent);
                    Device.SetChannelPropertyCouplingMode(i, channel.SelectedCoupling);
                }
            }
        }

        private async Task<string> CaptureDirectionAsync(MotorDirection direction, CancellationToken cancellationToken)
        {
            string directionText = direction == MotorDirection.Forward ? "正转" : "反转";
            ForwardLampOn = direction == MotorDirection.Forward;
            ReverseLampOn = direction == MotorDirection.Reverse;
            StatusMessage = directionText + "采集中";
            AddLog(directionText + "采集开始。");

            var activeChannels = ChannelProperties.Where(c => c.IsEnabled).ToList();
            var channelBuffers = activeChannels.Select(_ => new List<double>()).ToList();
            int allChannelCount = Device.ModuleInfo.ChannelCount;
            int targetPointCountPerChannel = Math.Max(1, (int)Math.Round(SelectedSampleRate * Math.Max(1, AcquisitionSeconds)));
            int readPointCountPerChannel = Math.Max(1, PointCount);
            var renderTimer = Stopwatch.StartNew();
            TimeSpan renderInterval = TimeSpan.FromMilliseconds(500);

            Device.Start();

            try
            {
                while (channelBuffers.Count == 0 || channelBuffers[0].Count < targetPointCountPerChannel)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int collectedPointCount = channelBuffers.Count == 0 ? 0 : channelBuffers[0].Count;
                    int remainingPointCount = targetPointCountPerChannel - collectedPointCount;
                    int currentReadPointCountPerChannel = Math.Min(readPointCountPerChannel, remainingPointCount);
                    int totalPointCount = currentReadPointCountPerChannel * allChannelCount;
                    var points = ArrayPool<double>.Shared.Rent(totalPointCount);
                    try
                    {
                        var buffer = points.AsMemory().Slice(0, totalPointCount);
                        await Task.Run(() => Device.GetChannelsData(buffer, TimeSpan.FromSeconds(2)), cancellationToken);
                        AppendEnabledChannels(buffer, allChannelCount, activeChannels, channelBuffers);

                        if (renderTimer.Elapsed >= renderInterval)
                        {
                            var previewArrays = channelBuffers.Select(b => b.ToArray()).ToList();
                            await Renderer.Render(new AcquisitionBlock(activeChannels, BuildRenderBuffer(previewArrays), SelectedSampleRate, true));
                            renderTimer.Restart();
                        }

                        int savedPointCount = channelBuffers.Count == 0 ? 0 : channelBuffers[0].Count;
                        int remaining = Math.Max(0, targetPointCountPerChannel - savedPointCount);
                        StatusMessage = directionText + "采集中，已采 " + savedPointCount + " / " + targetPointCountPerChannel + " 点，剩余约 " + (remaining / Math.Max(1, SelectedSampleRate)).ToString("0.0") + " 秒";
                    }
                    finally
                    {
                        ArrayPool<double>.Shared.Return(points);
                    }
                }
            }
            finally
            {
                SafeStopDevice();
            }

            string filePath = BuildFilePath(direction);
            var arrays = channelBuffers.Select(b => b.ToArray()).ToList();
            await FileWriter.WriteAsync(filePath, direction, MotorName, SelectedSampleRate, activeChannels, arrays, cancellationToken);
            await Renderer.Render(new AcquisitionBlock(activeChannels, BuildRenderBuffer(arrays), SelectedSampleRate, true));
            AddLog(directionText + "数据已保存：" + filePath);
            return filePath;
        }

        private async Task AnalyzeCapturedPairAsync(string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            InferenceBusy = true;
            SetAllInferenceResultsBusy();

            try
            {
                StatusMessage = "特征提取中";
                AddLog("开始分析数据，正转：" + forwardTdms);
                AddLog("开始分析数据，反转：" + reverseTdms);

                string sixBandPackageDir = ResolveSixBandPackageDirectory();
                EnsureInferenceScriptExists(sixBandPackageDir, SixBandStrictScript);
                string sixBandV5PackageDir = ResolveSixBandV5PackageDirectory();
                EnsureInferenceScriptExists(sixBandV5PackageDir, SixBandStrictScript);

                StatusMessage = "模型推理中";
                InferenceRunResult[] results = await Task.WhenAll(
                    RunSixBandInferenceAsync(sixBandPackageDir, SixBandStrictScript, "六段阈值V4模型脚本", forwardTdms, reverseTdms, cancellationToken),
                    RunSixBandInferenceAsync(sixBandV5PackageDir, SixBandV5ModelKey, "六段阈值模型V5版本脚本", forwardTdms, reverseTdms, cancellationToken));

                InferenceRunResult ngZeroMiss = results.First(r => string.Equals(r.ScriptFileName, SixBandStrictScript, StringComparison.OrdinalIgnoreCase));
                InferenceRunResult balancedBest = results.First(r => string.Equals(r.ScriptFileName, SixBandV5ModelKey, StringComparison.OrdinalIgnoreCase));
                ApplyInferenceResult(ngZeroMiss);
                ApplyInferenceResult(balancedBest);

                try
                {
                    string plotPackageDir = ResolveInferencePackageDirectory();
                    await GenerateTop8FeatureImageAsync(plotPackageDir, forwardTdms, reverseTdms, cancellationToken);
                }
                catch (Exception ex)
                {
                    AddLog("箱线图生成失败：" + ex.Message);
                }

                await RunRtdetrInferenceAsync(forwardTdms, reverseTdms, cancellationToken);
                SaveInferenceWorkbook(forwardTdms, reverseTdms);

                bool allSuccess = ngZeroMiss.Success && balancedBest.Success && !string.Equals(RtdetrInferenceResultText, "分析失败", StringComparison.OrdinalIgnoreCase);
                StatusMessage = allSuccess ? "模型推理完成" : "模型推理完成，部分失败";
                AddLog("六段阈值V4模型推理完成：" + NgZeroMissInferenceResultText + "，分数 " + NgZeroMissInferenceScoreText + "，分段 " + NgZeroMissInferenceThresholdText);
                AddLog("六段阈值模型V5版本推理完成：" + BalancedBestInferenceResultText + "，分数 " + BalancedBestInferenceScoreText + "，分段 " + BalancedBestInferenceThresholdText);
                AddLog("RT-DETR时频图推理完成：" + RtdetrInferenceResultText + "，正转 " + RtdetrForwardResultText + "，反转 " + RtdetrReverseResultText);
                if (!ngZeroMiss.Success)
                    AddLog("六段阈值V4模型推理失败：" + ngZeroMiss.Error);
                if (!balancedBest.Success)
                    AddLog("六段阈值模型V5版本推理失败：" + balancedBest.Error);
            }
            catch (Exception ex)
            {
                SetAllInferenceResultsFailed();
                StatusMessage = "模型推理失败";
                AddLog("模型推理失败：" + ex.Message);
            }
            finally
            {
                InferenceBusy = false;
            }
        }

        private void SaveInferenceWorkbook(string forwardTdms, string reverseTdms)
        {
            try
            {
                string resultWorkbookPath = Path.Combine(SaveFolder, "推理结果.xlsx");
                XlsxResultWriter.AppendResult(
                    resultWorkbookPath,
                    BuildPairDataName(forwardTdms, reverseTdms),
                    FormatSixBandResultForWorkbook(NgZeroMissInferenceThresholdText, NgZeroMissInferenceResultText),
                    NgZeroMissInferenceScoreText,
                    FormatSixBandResultForWorkbook(BalancedBestInferenceThresholdText, BalancedBestInferenceResultText),
                    BalancedBestInferenceScoreText,
                    RtdetrInferenceResultText,
                    RtdetrForwardResultText,
                    RtdetrReverseResultText);
                AddLog("推理结果已保存：" + resultWorkbookPath);
            }
            catch (Exception ex)
            {
                AddLog("推理结果表格保存失败：" + ex.Message);
            }
        }

        private static string FormatSixBandResultForWorkbook(string bandText, string fallbackResult)
        {
            string value = string.IsNullOrWhiteSpace(bandText) || bandText == "--" || bandText == "六段阈值"
                ? fallbackResult
                : bandText;

            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            Match match = Regex.Match(value.Trim(), @"^\d+\s*[_\-：:]\s*(.+)$");
            return match.Success ? match.Groups[1].Value.Trim() : value.Trim();
        }

        private async Task GenerateTop8FeatureImageAsync(string packageDir, string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            try
            {
                EnsureInferenceScriptExists(packageDir, Top8FeatureBoxplotScript);
                StatusMessage = "生成Top8特征图中";
                AddLog("开始生成Top8特征箱线图。");

                string scriptPath = Path.Combine(packageDir, Top8FeatureBoxplotScript);
                string arguments = "-u " + Quote(scriptPath)
                    + " " + Quote(forwardTdms)
                    + " " + Quote(reverseTdms)
                    + " --output-dir " + Quote(SaveFolder)
                    + " --default-sample-rate " + SelectedSampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture);

                DateTime startedAtUtc = DateTime.UtcNow.AddSeconds(-1);
                string output = await RunPythonProcessAsync(packageDir, arguments, cancellationToken);
                string imagePath = FindLatestTop8FeatureImage(SaveFolder, startedAtUtc);
                if (string.IsNullOrWhiteSpace(imagePath))
                    imagePath = ParseSavedBoxplotPath(output);

                if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
                    throw new InvalidOperationException("脚本已执行，但没有找到生成的箱线图PNG。");

                Top8FeatureImagePath = imagePath;
                AddLog("Top8特征箱线图已保存：" + imagePath);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AddLog("Top8特征箱线图生成失败：" + ex.Message);
            }
        }

        private async Task RunRtdetrInferenceAsync(string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            RtdetrInferenceResultText = "分析中";
            RtdetrForwardResultText = "分析中";
            RtdetrReverseResultText = "分析中";
            RtdetrForwardImagePath = string.Empty;
            RtdetrReverseImagePath = string.Empty;

            try
            {
                string packageDir = ResolveRtdetrPackageDirectory();
                EnsureInferenceScriptExists(packageDir, RtdetrPipelineScript);

                StatusMessage = "RT-DETR时频图推理中";
                AddLog("开始RT-DETR时频图推理，正转：" + forwardTdms);
                RtdetrRunResult forward = await RunRtdetrOneAsync(packageDir, forwardTdms, MotorDirection.Forward, cancellationToken);

                AddLog("开始RT-DETR时频图推理，反转：" + reverseTdms);
                RtdetrRunResult reverse = await RunRtdetrOneAsync(packageDir, reverseTdms, MotorDirection.Reverse, cancellationToken);

                RtdetrForwardResultText = forward.ResultText;
                RtdetrReverseResultText = reverse.ResultText;
                RtdetrForwardImagePath = forward.ImagePath;
                RtdetrReverseImagePath = reverse.ImagePath;

                if (!forward.Success || !reverse.Success)
                {
                    RtdetrInferenceResultText = "分析失败";
                    if (!forward.Success)
                        AddLog("RT-DETR正转推理失败：" + forward.Error);
                    if (!reverse.Success)
                        AddLog("RT-DETR反转推理失败：" + reverse.Error);
                    return;
                }

                RtdetrInferenceResultText =
                    string.Equals(forward.ResultText, "NG", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(reverse.ResultText, "NG", StringComparison.OrdinalIgnoreCase)
                        ? "NG"
                        : "OK";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RtdetrInferenceResultText = "分析失败";
                RtdetrForwardResultText = "--";
                RtdetrReverseResultText = "--";
                AddLog("RT-DETR时频图推理失败：" + ex.Message);
            }
        }

        private async Task<RtdetrRunResult> RunRtdetrOneAsync(string packageDir, string tdmsPath, MotorDirection direction, CancellationToken cancellationToken)
        {
            var result = new RtdetrRunResult { Direction = direction };

            try
            {
                string outputDir = Path.Combine(SaveFolder, "RTDETR时频图");
                string output = await RunRtdetrServiceAsync(packageDir, tdmsPath, outputDir, cancellationToken);
                string error = ParseJsonString(output, "error");
                if (!string.IsNullOrWhiteSpace(error))
                    throw new InvalidOperationException(error);

                result.ResultText = ParseJsonString(output, "result");
                if (string.IsNullOrWhiteSpace(result.ResultText))
                    result.ResultText = "未知";

                result.ImagePath = ParseJsonString(output, "bbox_png");
                if (string.IsNullOrWhiteSpace(result.ImagePath) || !File.Exists(result.ImagePath))
                    result.ImagePath = FindLatestRtdetrImage(outputDir, tdmsPath);

                if (string.IsNullOrWhiteSpace(result.ImagePath) || !File.Exists(result.ImagePath))
                    throw new InvalidOperationException("脚本已执行，但没有找到生成的时频图PNG。");

                result.Success = !string.Equals(result.ResultText, "未知", StringComparison.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.ResultText = "分析失败";
                result.Error = ex.Message;
            }

            return result;
        }

        private async Task<string> RunPythonProcessAsync(string workingDirectory, string arguments, CancellationToken cancellationToken, string logPrefix = "Top8特征图脚本")
        {
            var psi = new ProcessStartInfo
            {
                FileName = "python",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            using (var process = new Process { StartInfo = psi })
            using (cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch
                {
                }
            }))
            {
                var outputBuilder = new StringBuilder();
                process.Start();
                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                await Task.Run(() => process.WaitForExit(), cancellationToken);
                string stdout = await stdoutTask;
                string stderr = await stderrTask;

                AppendPythonOutputLog(stdout, outputBuilder, logPrefix);
                AppendPythonOutputLog(stderr, outputBuilder, logPrefix);

                if (process.ExitCode != 0)
                    throw new InvalidOperationException("Python脚本执行失败，退出码 " + process.ExitCode + "。" + Environment.NewLine + outputBuilder);

                return outputBuilder.ToString();
            }
        }

        private void AppendPythonOutputLog(string output, StringBuilder outputBuilder, string logPrefix)
        {
            if (string.IsNullOrWhiteSpace(output))
                return;

            outputBuilder.AppendLine(output);
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                AddLog(logPrefix + "：" + line);
        }

        private static string FindLatestTop8FeatureImage(string folder, DateTime minWriteTimeUtc)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return string.Empty;

            return Directory.GetFiles(folder, "*_top8特征箱线图定位.png")
                .Where(path => File.GetLastWriteTimeUtc(path) >= minWriteTimeUtc)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? string.Empty;
        }

        private static string ParseSavedBoxplotPath(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            Match match = Regex.Match(output, @"已保存箱线图:\s*(.+?)(?:\r?\n|$)");
            return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
        }

        private static string ParseKeyValue(string output, string key)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            Match match = Regex.Match(output, @"(?im)^" + Regex.Escape(key) + @"=(.+?)\s*$");
            return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
        }

        private static string ParseLabeledText(string output, string label)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            Match match = Regex.Match(output, @"(?im)^" + Regex.Escape(label) + @"\s*[:：]\s*(.+?)\s*$");
            return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
        }

        private static string FindLatestRtdetrImage(string outputDir, string tdmsPath)
        {
            if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
                return string.Empty;

            string stem = Path.GetFileNameWithoutExtension(tdmsPath) ?? string.Empty;
            string caseDir = Path.Combine(outputDir, SanitizeFileName(stem));
            if (!Directory.Exists(caseDir))
                caseDir = outputDir;

            return Directory.GetFiles(caseDir, "*_bbox.png", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? string.Empty;
        }

        private async Task<InferenceRunResult> RunInferenceScriptAsync(string packageDir, string scriptFileName, string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            var runResult = new InferenceRunResult { ScriptFileName = scriptFileName };

            try
            {
                string output = await RunPythonInferenceAsync(packageDir, scriptFileName, forwardTdms, reverseTdms, cancellationToken);
                string error = ParseJsonString(output, "error");
                if (!string.IsNullOrWhiteSpace(error))
                    throw new InvalidOperationException(error);

                string result = ParseJsonString(output, "result");
                string score = ParseJsonNumber(output, "score");
                double thresholdValue = GetScriptThreshold(scriptFileName);

                runResult.ScoreText = string.IsNullOrWhiteSpace(score) ? "--" : score;
                runResult.ThresholdText = thresholdValue.ToString("G17", CultureInfo.InvariantCulture);
                runResult.ResultText = ApplyScoreThreshold(score, thresholdValue, result);
                runResult.Success = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                runResult.ResultText = "分析失败";
                runResult.Error = ex.Message;
            }

            return runResult;
        }

        private async Task<InferenceRunResult> RunSixBandInferenceAsync(string packageDir, string modelKey, string logPrefix, string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            var runResult = new InferenceRunResult { ScriptFileName = modelKey };

            try
            {
                string scriptPath = Path.Combine(packageDir, SixBandStrictScript);
                string arguments = "-u " + Quote(scriptPath)
                    + " " + Quote(forwardTdms)
                    + " " + Quote(reverseTdms)
                    + " --default-sample-rate " + SelectedSampleRate.ToString(CultureInfo.InvariantCulture);

                string output = await RunPythonProcessAsync(packageDir, arguments, cancellationToken, logPrefix);
                string result = ParseJsonString(output, "六段目标标签");
                string score = ParseJsonNumber(output, "SVM分数");
                string band = ParseJsonString(output, "六段分类结果");
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseJsonString(output, "目标标签");
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseJsonString(output, "二分类标签");
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseJsonString(output, "二分类预测标签");
                if (string.IsNullOrWhiteSpace(band))
                    band = ParseLabeledText(output, "六段分类结果");
                if (string.IsNullOrWhiteSpace(band))
                    band = ParseLabeledText(output, "六段分类");
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseLabeledText(output, "六段目标标签");
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseLabeledText(output, "目标标签");
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseLabeledText(output, "二分类标签");
                if (string.IsNullOrWhiteSpace(score))
                    score = ParseLabeledText(output, "SVM分数");
                result = ExtractOkNgText(result);
                if (string.IsNullOrWhiteSpace(result))
                    result = InferSixBandTargetFromBand(band);

                runResult.ResultText = string.IsNullOrWhiteSpace(result) ? "未知" : result;
                runResult.ScoreText = string.IsNullOrWhiteSpace(score) ? "--" : score;
                runResult.ThresholdText = string.IsNullOrWhiteSpace(band) ? "六段阈值" : band;
                runResult.Success = !string.Equals(runResult.ResultText, "未知", StringComparison.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                runResult.ResultText = "分析失败";
                runResult.Error = ex.Message;
            }

            return runResult;
        }

        private static string InferSixBandTargetFromBand(string band)
        {
            if (string.IsNullOrWhiteSpace(band))
                return string.Empty;

            if (band.IndexOf("NG", StringComparison.OrdinalIgnoreCase) >= 0)
                return "NG";

            if (band.IndexOf("OK", StringComparison.OrdinalIgnoreCase) >= 0)
                return "OK";

            return string.Empty;
        }

        private static string ExtractOkNgText(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            Match match = Regex.Match(value, @"\b(OK|NG)\b", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.ToUpperInvariant() : value.Trim();
        }


        private async Task<string> RunPythonInferenceAsync(string packageDir, string scriptFileName, string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            await _inferenceLock.WaitAsync(cancellationToken);
            try
            {
                Process process = await EnsureInferenceProcessAsync(packageDir, cancellationToken);
                string request = "{"
                    + "\"script\":\"" + JsonEscape(scriptFileName) + "\","
                    + "\"forward_tdms\":\"" + JsonEscape(forwardTdms) + "\","
                    + "\"reverse_tdms\":\"" + JsonEscape(reverseTdms) + "\","
                    + "\"default_sample_rate\":" + SelectedSampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "}";

                await process.StandardInput.WriteLineAsync(request);
                await process.StandardInput.FlushAsync();

                string response = await ReadInferenceResponseAsync(process, cancellationToken);
                if (string.IsNullOrWhiteSpace(response))
                {
                    ResetInferenceProcess();
                    throw new InvalidOperationException("推理服务未返回结果。");
                }

                return response;
            }
            finally
            {
                _inferenceLock.Release();
            }
        }

        private async Task<string> RunRtdetrServiceAsync(string packageDir, string tdmsPath, string outputDir, CancellationToken cancellationToken)
        {
            await _rtdetrLock.WaitAsync(cancellationToken);
            try
            {
                Process process = await EnsureRtdetrProcessAsync(packageDir, cancellationToken);
                string request = "{"
                    + "\"tdms_path\":\"" + JsonEscape(tdmsPath) + "\","
                    + "\"output_dir\":\"" + JsonEscape(outputDir) + "\","
                    + "\"device\":\"cpu\""
                    + "}";

                await process.StandardInput.WriteLineAsync(request);
                await process.StandardInput.FlushAsync();

                string response = await ReadInferenceResponseAsync(process, cancellationToken);
                if (string.IsNullOrWhiteSpace(response))
                {
                    ResetRtdetrProcess();
                    throw new InvalidOperationException("RT-DETR推理服务未返回结果。");
                }

                return response;
            }
            finally
            {
                _rtdetrLock.Release();
            }
        }

        private static void EnsureInferenceScriptExists(string packageDir, string scriptFileName)
        {
            string scriptPath = Path.Combine(packageDir, scriptFileName);
            if (!File.Exists(scriptPath))
                throw new FileNotFoundException("未找到推理脚本", scriptPath);
        }

        private async Task<string> ReadInferenceResponseAsync(Process process, CancellationToken cancellationToken)
        {
            while (true)
            {
                string line = await Task.Run(() => process.StandardOutput.ReadLine(), cancellationToken);
                if (line == null)
                    return string.Empty;

                string trimmed = line.Trim();
                if (trimmed.StartsWith("{") && (trimmed.IndexOf("\"result\"", StringComparison.OrdinalIgnoreCase) >= 0 || trimmed.IndexOf("\"error\"", StringComparison.OrdinalIgnoreCase) >= 0))
                    return trimmed;

                if (!string.IsNullOrWhiteSpace(trimmed))
                    AddLog("推理服务输出：" + trimmed);
            }
        }

        private async Task<Process> EnsureInferenceProcessAsync(string packageDir, CancellationToken cancellationToken)
        {
            if (_inferenceProcess != null && !_inferenceProcess.HasExited && string.Equals(_inferenceProcessPackageDir, packageDir, StringComparison.OrdinalIgnoreCase))
                return _inferenceProcess;

            ResetInferenceProcess();

            string servicePath = Path.Combine(packageDir, "infer_service.py");
            if (!File.Exists(servicePath))
                throw new FileNotFoundException("未找到推理服务脚本", servicePath);

            var psi = new ProcessStartInfo
            {
                FileName = "python",
                Arguments = "-u " + Quote(servicePath),
                WorkingDirectory = packageDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            var process = new Process { StartInfo = psi };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    AddLog("推理服务：" + e.Data);
            };

            process.Start();
            process.BeginErrorReadLine();

            string ready = await Task.Run(() => process.StandardOutput.ReadLine(), cancellationToken);
            if (string.IsNullOrWhiteSpace(ready) || ready.IndexOf("\"ready\"", StringComparison.OrdinalIgnoreCase) < 0)
            {
                process.Kill();
                throw new InvalidOperationException("推理服务启动失败：" + ready);
            }

            _inferenceProcess = process;
            _inferenceProcessPackageDir = packageDir;
            AddLog("推理服务已启动，模型已预加载。");
            return process;
        }

        private async Task<Process> EnsureRtdetrProcessAsync(string packageDir, CancellationToken cancellationToken)
        {
            if (_rtdetrProcess != null && !_rtdetrProcess.HasExited && string.Equals(_rtdetrProcessPackageDir, packageDir, StringComparison.OrdinalIgnoreCase))
                return _rtdetrProcess;

            ResetRtdetrProcess();

            string servicePath = Path.Combine(packageDir, "rtdetr_infer_service.py");
            if (!File.Exists(servicePath))
                throw new FileNotFoundException("未找到RT-DETR推理服务脚本", servicePath);

            string modelPath = Path.Combine(packageDir, "models", "best.pt");
            if (!File.Exists(modelPath))
                throw new FileNotFoundException("未找到RT-DETR模型文件", modelPath);

            var psi = new ProcessStartInfo
            {
                FileName = "python",
                Arguments = "-u " + Quote(servicePath) + " --model " + Quote(modelPath) + " --device cpu",
                WorkingDirectory = packageDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            var process = new Process { StartInfo = psi };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    AddLog("RT-DETR推理服务：" + e.Data);
            };

            process.Start();
            process.BeginErrorReadLine();

            string ready = await Task.Run(() => process.StandardOutput.ReadLine(), cancellationToken);
            if (string.IsNullOrWhiteSpace(ready) || ready.IndexOf("\"ready\"", StringComparison.OrdinalIgnoreCase) < 0)
            {
                process.Kill();
                throw new InvalidOperationException("RT-DETR推理服务启动失败：" + ready);
            }

            _rtdetrProcess = process;
            _rtdetrProcessPackageDir = packageDir;
            AddLog("RT-DETR推理服务已启动，模型已预加载：" + modelPath);
            return process;
        }

        private void ResetInferenceProcess()
        {
            try
            {
                if (_inferenceProcess != null && !_inferenceProcess.HasExited)
                {
                    try
                    {
                        _inferenceProcess.StandardInput.WriteLine("{\"command\":\"quit\"}");
                        _inferenceProcess.StandardInput.Flush();
                    }
                    catch
                    {
                    }

                    if (!_inferenceProcess.WaitForExit(500))
                        _inferenceProcess.Kill();
                }
            }
            catch
            {
            }
            finally
            {
                _inferenceProcess?.Dispose();
                _inferenceProcess = null;
                _inferenceProcessPackageDir = null;
            }
        }

        private void ResetRtdetrProcess()
        {
            try
            {
                if (_rtdetrProcess != null && !_rtdetrProcess.HasExited)
                {
                    try
                    {
                        _rtdetrProcess.StandardInput.WriteLine("{\"command\":\"quit\"}");
                        _rtdetrProcess.StandardInput.Flush();
                    }
                    catch
                    {
                    }

                    if (!_rtdetrProcess.WaitForExit(500))
                        _rtdetrProcess.Kill();
                }
            }
            catch
            {
            }
            finally
            {
                _rtdetrProcess?.Dispose();
                _rtdetrProcess = null;
                _rtdetrProcessPackageDir = null;
            }
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static string JsonEscape(string value)
        {
            if (value == null)
                return string.Empty;

            var builder = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (c < 32 || c > 126)
                            builder.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            builder.Append(c);
                        break;
                }
            }

            return builder.ToString();
        }

        private string ResolveInferencePackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { "63_TDMS_ch1_OK_NG_便携推理包" },
                Top8FeatureBoxplotScript,
                "未找到箱线图推理包目录，请确认 63_TDMS_ch1_OK_NG_便携推理包 或 InferencePackage 在程序目录附近。",
                "InferencePackage");
        }

        private string ResolveRtdetrPackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { "76_TDMS_ch1_STFT_RTDETR_全流程推理打包" },
                RtdetrPipelineScript,
                "未找到RT-DETR推理包目录，请确认 76_TDMS_ch1_STFT_RTDETR_全流程推理打包 或 RtdetrInferencePackage 在程序目录附近。",
                "RtdetrInferencePackage");
        }

        private string ResolveSixBandPackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { "84_TDMS_ch1_正反转六段阈值_便携推理包_V4", "84_TDMS_ch1_正反转六段阈值_便携推理包" },
                SixBandStrictScript,
                "未找到六段阈值V4模型推理包目录，请确认 84_TDMS_ch1_正反转六段阈值_便携推理包_V4、84_TDMS_ch1_正反转六段阈值_便携推理包 或 SixBandInferencePackage 在程序目录附近。",
                "SixBandInferencePackage");
        }

        private string ResolveSixBandV5PackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { "84_TDMS_ch1_正反转六段阈值_便携推理包_V5" },
                SixBandStrictScript,
                "未找到六段阈值模型V5版本推理包目录，请确认 84_TDMS_ch1_正反转六段阈值_便携推理包_V5 在指定路径或程序目录附近。");
        }

        private static string ResolveInferencePackageDirectory(string[] packageDirectoryNames, string requiredFileName, string errorMessage, params string[] aliasDirectoryNames)
        {
            var candidates = new List<string>();
            foreach (string root in GetInferenceSearchRoots())
            {
                foreach (string aliasDirectoryName in aliasDirectoryNames)
                {
                    candidates.Add(Path.Combine(root, aliasDirectoryName));
                    candidates.Add(Path.Combine(root, "train", aliasDirectoryName));
                }

                foreach (string packageDirectoryName in packageDirectoryNames)
                {
                    candidates.Add(Path.Combine(root, packageDirectoryName));
                    candidates.Add(Path.Combine(root, "train", packageDirectoryName));
                }
            }

            string found = candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, requiredFileName)));
            if (found == null)
                throw new DirectoryNotFoundException(errorMessage);

            return found;
        }

        private static IEnumerable<string> GetInferenceSearchRoots()
        {
            var starts = new[]
            {
                AppDomain.CurrentDomain.BaseDirectory,
                AppContext.BaseDirectory,
                Environment.CurrentDirectory
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string start in starts)
            {
                string dir = start;
                for (int i = 0; i < 12 && !string.IsNullOrWhiteSpace(dir); i++)
                {
                    string fullPath = Path.GetFullPath(dir);
                    if (seen.Add(fullPath))
                        yield return fullPath;

                    dir = Directory.GetParent(fullPath)?.FullName;
                }
            }
        }

        private static string ParseInferenceResult(string output)
        {
            foreach (Match match in Regex.Matches(output, @"(?im)^[^\r\n:：]*[:：]\s*(OK|NG)\s*$"))
                return match.Groups[1].Value;

            Match fallback = Regex.Match(output, @"\b(OK|NG)\b");
            return fallback.Success ? fallback.Groups[1].Value : string.Empty;
        }

        private static string ParseFirstNumberAfter(string output, string marker)
        {
            Match match = Regex.Match(output, marker + @".*?([-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            return match.Success ? match.Groups[1].Value : string.Empty;
        }

        private static string ParseThreshold(string output)
        {
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.IndexOf("SVM", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                if (line.Contains("阈") || line.Contains("threshold") || line.Contains("闃"))
                {
                    Match match = Regex.Match(line, @"([-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)");
                    if (match.Success)
                        return match.Groups[1].Value;
                }
            }

            return string.Empty;
        }

        private static string ParseJsonString(string json, string propertyName)
        {
            Match match = Regex.Match(json, "\"" + Regex.Escape(propertyName) + "\"\\s*:\\s*\"((?:\\\\.|[^\"])*)\"");
            return match.Success ? JsonUnescape(match.Groups[1].Value) : string.Empty;
        }

        private static string ParseJsonNumber(string json, string propertyName)
        {
            Match match = Regex.Match(json, "\"" + Regex.Escape(propertyName) + "\"\\s*:\\s*([-+]?\\d+(?:\\.\\d+)?(?:[eE][-+]?\\d+)?)");
            return match.Success ? match.Groups[1].Value : string.Empty;
        }

        private static string JsonUnescape(string value)
        {
            return value
                .Replace("\\\"", "\"")
                .Replace("\\\\", "\\")
                .Replace("\\n", "\n")
                .Replace("\\r", "\r")
                .Replace("\\t", "\t");
        }

        private double GetScriptThreshold(string scriptFileName)
        {
            return string.Equals(scriptFileName, NgZeroMissScript, StringComparison.OrdinalIgnoreCase)
                ? NgZeroMissThreshold
                : BalancedBestThreshold;
        }

        private static string ApplyScoreThreshold(string scoreText, double threshold, string fallbackResult)
        {
            if (double.TryParse(scoreText, NumberStyles.Float, CultureInfo.InvariantCulture, out double score))
                return score > threshold ? "NG" : "OK";

            return string.IsNullOrWhiteSpace(fallbackResult) ? "未知" : fallbackResult;
        }

        private void ApplyInferenceResult(InferenceRunResult result)
        {
            if (string.Equals(result.ScriptFileName, NgZeroMissScript, StringComparison.OrdinalIgnoreCase)
                || string.Equals(result.ScriptFileName, SixBandStrictScript, StringComparison.OrdinalIgnoreCase))
            {
                NgZeroMissInferenceResultText = result.ResultText;
                NgZeroMissInferenceScoreText = result.ScoreText;
                NgZeroMissInferenceThresholdText = result.ThresholdText;
                return;
            }

            BalancedBestInferenceResultText = result.ResultText;
            BalancedBestInferenceScoreText = result.ScoreText;
            BalancedBestInferenceThresholdText = result.ThresholdText;
        }

        private void SetAllInferenceResultsBusy()
        {
            NgZeroMissInferenceResultText = "分析中";
            NgZeroMissInferenceScoreText = "--";
            NgZeroMissInferenceThresholdText = "--";
            BalancedBestInferenceResultText = "分析中";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            RtdetrInferenceResultText = "分析中";
            RtdetrForwardResultText = "--";
            RtdetrReverseResultText = "--";
            RtdetrForwardImagePath = string.Empty;
            RtdetrReverseImagePath = string.Empty;
        }

        private void SetAllInferenceResultsFailed()
        {
            NgZeroMissInferenceResultText = "分析失败";
            NgZeroMissInferenceScoreText = "--";
            NgZeroMissInferenceThresholdText = "--";
            BalancedBestInferenceResultText = "分析失败";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            RtdetrInferenceResultText = "分析失败";
            RtdetrForwardResultText = "--";
            RtdetrReverseResultText = "--";
            RtdetrForwardImagePath = string.Empty;
            RtdetrReverseImagePath = string.Empty;
        }

        private void ResetInferenceResult()
        {
            NgZeroMissInferenceResultText = "--";
            NgZeroMissInferenceScoreText = "--";
            NgZeroMissInferenceThresholdText = "--";
            BalancedBestInferenceResultText = "--";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            Top8FeatureImagePath = string.Empty;
            RtdetrInferenceResultText = "--";
            RtdetrForwardResultText = "--";
            RtdetrReverseResultText = "--";
            RtdetrForwardImagePath = string.Empty;
            RtdetrReverseImagePath = string.Empty;
            InferenceBusy = false;
        }

        private static Memory<double> BuildRenderBuffer(IReadOnlyList<double[]> channelData)
        {
            if (channelData.Count == 0)
                return Memory<double>.Empty;

            int pointCountPerChannel = channelData[0].Length;
            var points = new double[pointCountPerChannel * channelData.Count];
            for (int i = 0; i < channelData.Count; i++)
                Array.Copy(channelData[i], 0, points, i * pointCountPerChannel, Math.Min(pointCountPerChannel, channelData[i].Length));

            return points;
        }

        private static void AppendEnabledChannels(Memory<double> points, int allChannelCount, IList<ChannelProperty> activeChannels, IList<List<double>> channelBuffers)
        {
            int pointCountPerChannel = points.Length / allChannelCount;
            for (int i = 0; i < activeChannels.Count; i++)
            {
                int channelIndex = activeChannels[i].Id - 1;
                double sensitivity = activeChannels[i].SensitivityMvPerUnit <= 0 ? 1 : activeChannels[i].SensitivityMvPerUnit;
                var source = points.Slice(channelIndex * pointCountPerChannel, pointCountPerChannel).Span;
                for (int j = 0; j < source.Length; j++)
                    channelBuffers[i].Add(source[j] / sensitivity);
            }
        }

        private async Task CountDownAsync(int seconds, string prefix, CancellationToken cancellationToken)
        {
            for (int i = seconds; i > 0; i--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                StatusMessage = prefix + "，倒计时 " + i + " 秒";
                AddLog(StatusMessage);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }

        private string BuildFilePath(MotorDirection direction)
        {
            string suffix = direction == MotorDirection.Forward ? "正转" : "反转";
            string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(MotorName) ? "Motor" : MotorName.Trim());
            string timestamp = string.IsNullOrWhiteSpace(_currentCaptureTimestamp) ? DateTime.Now.ToString("yyyyMMdd_HHmmss") : _currentCaptureTimestamp;
            return Path.Combine(SaveFolder, safeName + "_" + suffix + "_" + timestamp + ".tdms");
        }

        private string BuildPairDataName(string forwardTdms, string reverseTdms)
        {
            string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(MotorName) ? "Motor" : MotorName.Trim());
            string forwardTimestamp = ExtractFileTimestamp(forwardTdms);
            string reverseTimestamp = ExtractFileTimestamp(reverseTdms);

            if (!string.IsNullOrWhiteSpace(forwardTimestamp) && !string.IsNullOrWhiteSpace(reverseTimestamp))
            {
                if (string.Equals(forwardTimestamp, reverseTimestamp, StringComparison.OrdinalIgnoreCase))
                    return safeName + "_" + forwardTimestamp;

                return safeName + "_" + forwardTimestamp + "_" + reverseTimestamp;
            }

            string forwardName = Path.GetFileNameWithoutExtension(forwardTdms);
            string reverseName = Path.GetFileNameWithoutExtension(reverseTdms);
            return forwardName + " + " + reverseName;
        }

        private static string ExtractFileTimestamp(string filePath)
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            Match match = Regex.Match(fileName ?? string.Empty, @"(\d{8}_\d{6})$");
            return match.Success ? match.Groups[1].Value : string.Empty;
        }

        private static string SanitizeFileName(string fileName)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '_');
            return fileName;
        }

        private static string GetAvailableFilePath(string directory, string fileNameWithoutExtension, string extension)
        {
            string candidate = Path.Combine(directory, fileNameWithoutExtension + extension);
            int index = 2;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(directory, fileNameWithoutExtension + "_" + index.ToString(CultureInfo.InvariantCulture) + extension);
                index++;
            }

            return candidate;
        }

        private void ApplyGeneralSettings(AcquisitionSettings settings)
        {
            MotorName = string.IsNullOrWhiteSpace(settings.MotorName) ? "Motor001" : settings.MotorName;
            FileLabelStatus = string.Equals(settings.FileLabelStatus, "NG", StringComparison.OrdinalIgnoreCase) ? "NG" : "OK";
            SaveFolder = string.IsNullOrWhiteSpace(settings.SaveFolder) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData") : settings.SaveFolder;
            SelectedSampleRate = settings.SelectedSampleRate;
            PointCount = Math.Max(1, settings.PointCount);
            AcquisitionSeconds = Math.Max(1, settings.AcquisitionSeconds);
            StartDelaySeconds = Math.Max(0, settings.StartDelaySeconds);
            ReverseIntervalSeconds = Math.Max(0, settings.ReverseIntervalSeconds);
            SelectedInferenceScript = string.Equals(settings.InferenceScriptFileName, NgZeroMissScript, StringComparison.OrdinalIgnoreCase) ? NgZeroMissScript : BalancedBestScript;
            NgZeroMissThreshold = double.IsNaN(settings.NgZeroMissThreshold) || double.IsInfinity(settings.NgZeroMissThreshold) ? DefaultNgZeroMissThreshold : settings.NgZeroMissThreshold;
            BalancedBestThreshold = double.IsNaN(settings.BalancedBestThreshold) || double.IsInfinity(settings.BalancedBestThreshold) ? DefaultBalancedBestThreshold : settings.BalancedBestThreshold;
        }

        private AcquisitionSettings CreateSettingsSnapshot()
        {
            return new AcquisitionSettings
            {
                MotorName = MotorName,
                FileLabelStatus = FileLabelStatus,
                SaveFolder = SaveFolder,
                SelectedSampleRate = SelectedSampleRate,
                PointCount = PointCount,
                AcquisitionSeconds = AcquisitionSeconds,
                StartDelaySeconds = StartDelaySeconds,
                ReverseIntervalSeconds = ReverseIntervalSeconds,
                InferenceScriptFileName = SelectedInferenceScript,
                NgZeroMissThreshold = NgZeroMissThreshold,
                BalancedBestThreshold = BalancedBestThreshold,
                Channels = ChannelProperties.Select(c => new ChannelSettings
                {
                    Id = c.Id,
                    IsEnabled = c.IsEnabled,
                    ShowSignal = c.ShowSignal,
                    SensitivityMvPerUnit = c.SensitivityMvPerUnit,
                    SelectedCoupling = c.SelectedCoupling,
                    SelectedCurrent = c.SelectedCurrent
                }).ToList()
            };
        }

        private AcquisitionSettings LoadSettingsFromDisk()
        {
            try
            {
                if (!File.Exists(_settingsPath))
                    return new AcquisitionSettings();

                using (var stream = File.OpenRead(_settingsPath))
                    return (AcquisitionSettings)new XmlSerializer(typeof(AcquisitionSettings)).Deserialize(stream);
            }
            catch
            {
                return new AcquisitionSettings();
            }
        }

        private void SaveSettingsToDisk(AcquisitionSettings settings)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath));
            using (var stream = File.Create(_settingsPath))
                new XmlSerializer(typeof(AcquisitionSettings)).Serialize(stream, settings);

            _loadedSettings = settings;
        }

        private static CouplingMode SelectDefaultCoupling(BrcDevice device, ChannelSettings saved)
        {
            if (saved != null && device.ModuleInfo.CouplingOptions.Contains(saved.SelectedCoupling))
                return saved.SelectedCoupling;

            if (device.ModuleInfo.CouplingOptions.Contains(CouplingMode.AC))
                return CouplingMode.AC;

            return device.ModuleInfo.CouplingOptions.FirstOrDefault();
        }

        private static double SelectDefaultCurrent(BrcDevice device, ChannelSettings saved)
        {
            if (saved != null && device.ModuleInfo.CurrentOptions.Contains(saved.SelectedCurrent))
                return saved.SelectedCurrent;

            double fourMilliamp = device.ModuleInfo.CurrentOptions.FirstOrDefault(c => Math.Abs(c - 4) < 0.001);
            if (fourMilliamp > 0)
                return fourMilliamp;

            double firstPositive = device.ModuleInfo.CurrentOptions.FirstOrDefault(c => c > 0);
            return firstPositive > 0 ? firstPositive : device.ModuleInfo.CurrentOptions.FirstOrDefault();
        }

        private void DisconnectCurrentDevice()
        {
            if (Device == null)
                return;

            try
            {
                Device.Dispose();
            }
            catch (Exception ex)
            {
                AddLog("断开采集卡时出现异常：" + ex.Message);
            }
            finally
            {
                Device = null;
                ChannelProperties.Clear();
            }
        }

        private void SafeStopDevice()
        {
            try
            {
                Device?.Stop();
            }
            catch (Exception ex)
            {
                if (!IsIgnorableStopException(ex))
                    AddLog("停止采集卡时出现异常：" + ex.Message);
            }
        }

        private static bool IsIgnorableStopException(Exception ex)
        {
            string text = ex.ToString();
            return text.IndexOf("disposed", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("WinUsb_FreeSafeHandle", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("SafeHandle", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("task was canceled", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void AddLog(string message)
        {
            if (_disposed)
                return;

            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            Logs.Add(line);
            if (Logs.Count > 1000)
                Logs.RemoveAt(0);

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logPath));
                File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _startCts?.Cancel();
            ResetInferenceProcess();
            ResetRtdetrProcess();
            _inferenceLock.Dispose();
            _rtdetrLock.Dispose();
            SafeStopDevice();
            DisconnectCurrentDevice();
            GC.SuppressFinalize(this);
        }
    }
}
