using BRCDAQdemo.Core.Lib;
using BRCDAQdemo.Core.Motion;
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
        public AcquisitionBlock(IList<ScopeWindowViewModel.ChannelProperty> channelProperties, Memory<double> points, double sampleRate, bool valuesAreScaled = false, MotorDirection direction = MotorDirection.Forward)
        {
            ChannelProperties = channelProperties;
            Points = points;
            SampleRate = sampleRate;
            ValuesAreScaled = valuesAreScaled;
            Direction = direction;
        }

        public IList<ScopeWindowViewModel.ChannelProperty> ChannelProperties { get; }
        public Memory<double> Points { get; }
        public double SampleRate { get; }
        public bool ValuesAreScaled { get; }
        public MotorDirection Direction { get; }
    }

    public interface IRenderable
    {
        Task Render(AcquisitionBlock block);
    }

    public interface IDirectionalWaveformRenderer : IRenderable
    {
        Task ClearWaveformsAsync();
    }

    public interface IAcquisitionFileWriter
    {
        Task WriteAsync(string filePath, MotorDirection direction, string motorName, double sampleRate, IReadOnlyList<ScopeWindowViewModel.ChannelProperty> channels, IReadOnlyList<double[]> channelData, CancellationToken cancellationToken);
    }

    public sealed class AcquisitionSettings
    {
        public string MotorName { get; set; } = "Motor001";
        public string MotorModel { get; set; } = "Motor001";
        public string MotorSeries { get; set; } = "默认系列";
        public string ProductionLine { get; set; } = "默认产线";
        public List<string> MotorModelOptions { get; set; } = new List<string> { "Motor001" };
        public List<string> MotorSeriesOptions { get; set; } = new List<string> { "默认系列" };
        public List<string> ProductionLineOptions { get; set; } = new List<string> { "默认产线" };
        public string FileLabelStatus { get; set; } = "OK";
        public string FileLabelConfidence { get; set; } = "高置信";
        public string SaveFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData");
        public double SelectedSampleRate { get; set; } = 51200;
        public int PointCount { get; set; } = 1024;
        public int AcquisitionSeconds { get; set; } = 3;
        public int StartDelaySeconds { get; set; }
        public int MotorSpinupDelaySeconds { get; set; } = 5;
        public int ReverseIntervalSeconds { get; set; } = 10;
        public string MotionControllerIp { get; set; } = "192.168.0.11";
        public int FixtureSettleSeconds { get; set; } = 1;
        public int CylinderTimeoutSeconds { get; set; } = 5;
        public bool LimitInputActiveWhenOne { get; set; } = true;
        public bool MotorPresentWhenOne { get; set; } = true;
        public string TrainingDataFolder { get; set; } = string.Empty;
        public string TrainingOutputRoot { get; set; } = string.Empty;
        public string ActiveCustomModelPath { get; set; } = string.Empty;
        public string HistoricalInferenceModelPath { get; set; } = string.Empty;
        public string HistoricalInferenceDataFolder { get; set; } = string.Empty;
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
        public const string SixBandDefaultModelKey = "six_band_time_domain_v5";
        public const string SixBandTimeDomainPackageDirectoryName = "AnomalyModel";
        public const string CustomTrainedModelKey = "custom_trained_model";
        public const string TrainingPackageDirectoryName = "TDMS_ch1_非自归一化_训练推理全流程源码包_20260723";
        public const string TrainingScriptFileName = "train_tdms_ch1_pair_svm.py";
        public const string TrainingExecutableFileName = "train_tdms_ch1_pair_svm.exe";
        public const string VerifyModelExecutableFileName = "verify_tdms_ch1_model.exe";
        public const string Top8FeatureBoxplotScript = "plot_tdms_ch1_top8_feature_boxplots.py";
        public const string Top8FeatureBoxplotExecutable = "plot_tdms_ch1_top8_feature_boxplots.exe";
        public const string NormalizedSpectrogramPackageDirectoryName = "87_TDMS_ch1_001OK矩阵归一化时频图";
        public const string SixBandExecutableFileName = "infer_tdms_ch1_pair_six_band.exe";
        public const string SixBandServiceExecutableFileName = "six_band_infer_service.exe";
        public const string SixBandServiceScriptFileName = "six_band_infer_service.py";
        public const string NormalizedSpectrogramServiceScriptFileName = "normalized_spectrogram_service.py";
        public const string NormalizedSpectrogramServiceExecutableFileName = "normalized_spectrogram_service.exe";
        public const double DefaultNgZeroMissThreshold = -0.02538463467964203;
        public const double DefaultBalancedBestThreshold = 0.5;
        private const double PreModelMinimumCaptureSeconds = 0.5;
        private const double PreModelDcMeanLimitG = 0.5;
        private const double PreModelAcRmsMinimumG = 0.002;
        private const double PreModelAcP95MinimumG = 0.006;
        private const double PreModelAcPeakMinimumG = 0.02;
        private const double SensorStabilityWindowSeconds = 0.2;
        private const double SensorStabilityRequiredSeconds = 1.0;
        private const double SensorStabilityDcLimitG = 0.3;
        private const double SensorStabilityDriftLimitG = 0.1;
        private const int SensorStabilityTimeoutSeconds = 12;
        private const int NormalizedSpectrogramDurationSeconds = 3;

        private static readonly Encoding ToolProcessEncoding = CreateToolProcessEncoding();

        private readonly string _settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.xml");
        private readonly string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", DateTime.Now.ToString("yyyyMMdd") + ".log");
        private BrcDevice _device;
        private CancellationTokenSource _startCts;
        private bool _disposed;
        private AcquisitionSettings _loadedSettings;
        private Process _inferenceProcess;
        private string _inferenceProcessPackageDir;
        private readonly SemaphoreSlim _inferenceLock = new SemaphoreSlim(1, 1);
        private Process _sixBandProcess;
        private string _sixBandProcessPackageDir;
        private readonly SemaphoreSlim _sixBandLock = new SemaphoreSlim(1, 1);
        private Process _normalizedSpectrogramProcess;
        private string _normalizedSpectrogramProcessPackageDir;
        private readonly SemaphoreSlim _normalizedSpectrogramLock = new SemaphoreSlim(1, 1);
        private string _currentCaptureTimestamp;
        private string _currentCaptureFolder;
        private string _lastInferenceWorkbookPath = string.Empty;
        private string _lastInferenceDataName = string.Empty;
        private string _transientRuleFullDetailText = string.Empty;
        private string _preModelRuleFullDetailText = string.Empty;
        private IMotionController _motionController;
        private CancellationTokenSource _motionPollingCts;
        private CancellationTokenSource _trainingCts;
        private CancellationTokenSource _historicalInferenceCts;
        private Process _trainingProcess;
        private readonly TdmsAudioPlaybackService _audioPlayback = new TdmsAudioPlaybackService();
        private readonly SynchronizationContext _logSynchronizationContext;
        private bool _settingsInitialized;

        public ScopeWindowViewModel()
        {
            AcquisitionDiagnostics.Event("viewmodel.created");
            _logSynchronizationContext = SynchronizationContext.Current;
            _loadedSettings = LoadSettingsFromDisk();
            ApplyGeneralSettings(_loadedSettings);
            _settingsInitialized = true;
        }

        public IRenderable Renderer { get; set; }
        public IAcquisitionFileWriter FileWriter { get; set; }
        public ITransientRuleImageWriter TransientRuleImageWriter { get; set; }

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

        public string Title => (Device == null ? "电机采集程序" : "电机采集程序 - " + Device.ModuleInfo.ProductName)
            + " [V65 低负载波形·实时听音]"
            + (!ImpactDetectionPolicy.Enabled ? " [突变异音已停用·对照版]" : "")
            + (AcquisitionDiagnostics.Enabled ? " [采集诊断已启用]" : "");
        public bool IsConnected => Device != null;
        public string ConnectionText => Device == null ? "采集卡已断联" : "已连接：" + Device.ModuleInfo.ProductName + " / " + Device.ModuleInfo.DeviceId;
        public bool DebugSettingsEnabled => Device != null && !Started;
        public bool StartButtonEnabled => Device != null && !Started && !TrainingBusy;
        public bool StopButtonEnabled => Started;
        public string MotionConnectionText => MotionConnected ? "运动控制卡已连接：" + MotionControllerIp : "运动控制卡未连接";
        public bool ManualMotionEnabled => MotionConnected && LiveMotionEnabled && !Started;
        public bool CanEditCapturedFiles => HasCapturedFiles && !Started && !InferenceBusy;
        public bool CanStartTraining => !TrainingBusy && !Started && !InferenceBusy;
        public bool CanCancelTraining => TrainingBusy;
        public bool CanStartHistoricalInference => !HistoricalInferenceBusy && !Started && !InferenceBusy && !TrainingBusy && File.Exists(HistoricalInferenceModelPath ?? string.Empty) && Directory.Exists(HistoricalInferenceDataFolder ?? string.Empty);
        public bool CanContinueHistoricalInference => CanStartHistoricalInference && HistoricalInferenceHasIncompletePairs;
        public bool CanCancelHistoricalInference => HistoricalInferenceBusy;
        public bool CanReplayLastForward => File.Exists(LastForwardFilePath ?? string.Empty);
        public bool CanReplayLastReverse => File.Exists(LastReverseFilePath ?? string.Empty);
        public bool CanReplaySelectedFile => File.Exists(ReplaySelectedFilePath ?? string.Empty);
        public bool CanMarkManualReview => !Started && !InferenceBusy && File.Exists(_lastInferenceWorkbookPath) && !string.IsNullOrWhiteSpace(_lastInferenceDataName);
        public string ScanButtonText => Scanning ? "扫描中..." : "扫描/重连";
        public IReadOnlyList<string> FileLabelOptions { get; } = new[] { "OK", "NG" };
        public IReadOnlyList<string> FileLabelConfidenceOptions { get; } = new[] { "高置信", "倾向", "弱倾向" };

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
        private ObservableCollection<string> motorModelOptions = new ObservableCollection<string>();

        [ObservableProperty]
        private ObservableCollection<string> motorSeriesOptions = new ObservableCollection<string>();

        [ObservableProperty]
        private ObservableCollection<string> productionLineOptions = new ObservableCollection<string>();

        [ObservableProperty]
        private string motorModel = "Motor001";

        [ObservableProperty]
        private string motorSeries = "默认系列";

        [ObservableProperty]
        private string productionLine = "默认产线";

        [ObservableProperty]
        private string newMotorModelOption = string.Empty;

        [ObservableProperty]
        private string newMotorSeriesOption = string.Empty;

        [ObservableProperty]
        private string newProductionLineOption = string.Empty;

        [ObservableProperty]
        private string fileLabelStatus = "OK";

        [ObservableProperty]
        private string fileLabelConfidence = "高置信";

        [ObservableProperty]
        private string saveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData");

        [ObservableProperty]
        private double selectedSampleRate;

        [ObservableProperty]
        private int pointCount = 1024;

        [ObservableProperty]
        private int acquisitionSeconds = 3;

        [ObservableProperty]
        private int startDelaySeconds;

        [ObservableProperty]
        private int motorSpinupDelaySeconds = 5;

        [ObservableProperty]
        private int reverseIntervalSeconds = 10;

        [ObservableProperty]
        private string motionControllerIp = "192.168.0.11";

        [ObservableProperty]
        private int fixtureSettleSeconds = 1;

        [ObservableProperty]
        private int cylinderTimeoutSeconds = 5;

        [ObservableProperty]
        private bool limitInputActiveWhenOne = true;

        [ObservableProperty]
        private bool motorPresentWhenOne = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(MotionConnectionText))]
        [NotifyPropertyChangedFor(nameof(ManualMotionEnabled))]
        private bool motionConnected;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ManualMotionEnabled))]
        private bool liveMotionEnabled;

        partial void OnLiveMotionEnabledChanged(bool value)
        {
            if (!value && Started)
            {
                MotionStatusText = "真实输出授权已撤销，正在停止并回原位...";
                _startCts?.Cancel();
            }
        }

        partial void OnHistoricalInferenceModelPathChanged(string value)
        {
            if (!_settingsInitialized)
                return;

            SaveSettingsToDisk(CreateSettingsSnapshot());
        }

        partial void OnHistoricalInferenceDataFolderChanged(string value)
        {
            if (!_settingsInitialized)
                return;

            SaveSettingsToDisk(CreateSettingsSnapshot());
        }

        [ObservableProperty]
        private bool motionConnecting;

        [ObservableProperty]
        private string motionStatusText = "等待连接运动控制卡";

        [ObservableProperty]
        private string motionIoUpdatedText = "--";

        [ObservableProperty]
        private bool sensorCylinderHomeInput;

        [ObservableProperty]
        private bool sensorCylinderWorkInput;

        [ObservableProperty]
        private bool powerPressHomeInput;

        [ObservableProperty]
        private bool powerPressWorkInput;

        [ObservableProperty]
        private bool powerSlideHomeInput;

        [ObservableProperty]
        private bool powerSlideWorkInput;

        [ObservableProperty]
        private bool motorPresentInput;

        [ObservableProperty]
        private bool sensorValveOutput;

        [ObservableProperty]
        private bool powerPressValveOutput;

        [ObservableProperty]
        private bool powerSlideValveOutput;

        [ObservableProperty]
        private double ngZeroMissThreshold = DefaultNgZeroMissThreshold;

        [ObservableProperty]
        private double balancedBestThreshold = DefaultBalancedBestThreshold;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(StartButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(StopButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(DebugSettingsEnabled))]
        [NotifyPropertyChangedFor(nameof(CanEditCapturedFiles))]
        [NotifyPropertyChangedFor(nameof(ManualMotionEnabled))]
        [NotifyPropertyChangedFor(nameof(CanStartTraining))]
        [NotifyPropertyChangedFor(nameof(CanStartHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanMarkManualReview))]
        private bool started;

        [ObservableProperty]
        private string statusMessage = "正在等待采集卡连接";

        [ObservableProperty]
        private string acquisitionAlarmText = string.Empty;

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
        private string transientRuleResultText = "--";

        [ObservableProperty]
        private string transientRuleDetailText = "等待正反转采集完成";

        [ObservableProperty]
        private string transientRuleImagePath = string.Empty;

        [ObservableProperty]
        private string normalizedSpectrogramInferenceResultText = "等待生成";

        [ObservableProperty]
        private string normalizedSpectrogramForwardResultText = "--";

        [ObservableProperty]
        private string normalizedSpectrogramReverseResultText = "--";

        [ObservableProperty]
        private string normalizedSpectrogramForwardImagePath = string.Empty;

        [ObservableProperty]
        private string normalizedSpectrogramReverseImagePath = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditCapturedFiles))]
        [NotifyPropertyChangedFor(nameof(CanStartTraining))]
        [NotifyPropertyChangedFor(nameof(CanStartHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanMarkManualReview))]
        private bool inferenceBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditCapturedFiles))]
        private bool hasCapturedFiles;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanReplayLastForward))]
        private string lastForwardFilePath = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanReplayLastReverse))]
        private string lastReverseFilePath = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanReplaySelectedFile))]
        private string replaySelectedFilePath = string.Empty;

        [ObservableProperty]
        private bool liveListeningEnabled = true;

        // Session-only A/B switch. File writing, inference and audio always use full samples.
        [ObservableProperty]
        private bool realTimeWaveformEnabled = true;

        [ObservableProperty]
        private double liveListeningVolume = 30;

        [ObservableProperty]
        private string liveListeningStatus = "待采集（静音）";

        private LiveAudioMonitor _liveAudio;

        partial void OnLiveListeningVolumeChanged(double value)
        {
            if (_liveAudio != null) _liveAudio.Volume = value / 100.0;
        }

        [ObservableProperty]
        private double playbackFullScaleG = 5.0;

        [ObservableProperty]
        private string replayStatusText = "等待选择TDMS文件";

        [ObservableProperty]
        private string manualReviewStatusText = "等待推理结果";

        [ObservableProperty]
        private string forwardFileNote = string.Empty;

        [ObservableProperty]
        private string reverseFileNote = string.Empty;

        [ObservableProperty]
        private string selectedInferenceScript = BalancedBestScript;

        [ObservableProperty]
        private string trainingDataFolder = string.Empty;

        [ObservableProperty]
        private string trainingOutputRoot = string.Empty;

        [ObservableProperty]
        private string activeCustomModelPath = string.Empty;

        [ObservableProperty]
        private string customModelStateText = "尚未载入自训练模型";

        [ObservableProperty]
        private string customInferenceResultText = "--";

        [ObservableProperty]
        private string customInferenceScoreText = "--";

        [ObservableProperty]
        private string customInferenceThresholdText = "--";

        [ObservableProperty]
        private double inferenceProgress;

        [ObservableProperty]
        private string inferenceProgressText = "等待推理";

        [ObservableProperty]
        private double trainingProgress;

        [ObservableProperty]
        private string trainingStatusText = "等待开始训练";

        [ObservableProperty]
        private string trainingDetailText = "请选择包含 OK/NG 正反转 TDMS 的目录";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(StartButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(CanStartTraining))]
        [NotifyPropertyChangedFor(nameof(CanCancelTraining))]
        [NotifyPropertyChangedFor(nameof(CanStartHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        private bool trainingBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanCancelHistoricalInference))]
        private bool historicalInferenceBusy;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        private string historicalInferenceModelPath = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStartHistoricalInference))]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        private string historicalInferenceDataFolder = string.Empty;

        [ObservableProperty]
        private string historicalInferenceStatusText = "请选择模型和历史数据目录";

        [ObservableProperty]
        private string historicalInferenceDetailText = "等待扫描正反转TDMS文件";

        [ObservableProperty]
        private double historicalInferenceProgress;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanContinueHistoricalInference))]
        private bool historicalInferenceHasIncompletePairs;

        [ObservableProperty]
        private string historicalInferenceMissingSummary = string.Empty;

        [ObservableProperty]
        private string historicalInferenceResultWorkbookPath = string.Empty;

        [ObservableProperty]
        private ObservableCollection<string> historicalInferencePreviewRows = new ObservableCollection<string>();

        private sealed class InferenceRunResult
        {
            public string ScriptFileName { get; set; }
            public string ResultText { get; set; } = "--";
            public string ScoreText { get; set; } = "--";
            public string ThresholdText { get; set; } = "--";
            public bool Success { get; set; }
            public string Error { get; set; } = string.Empty;
        }

        private sealed class HistoricalModelSelection
        {
            public string PackageDir { get; set; } = string.Empty;
            public string ModelFile { get; set; }
            public string ModelKey { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
        }

        private sealed class HistoricalInferencePair
        {
            public string PairKey { get; set; } = string.Empty;
            public string ForwardPath { get; set; } = string.Empty;
            public string ReversePath { get; set; } = string.Empty;
            public string DataName { get; set; } = string.Empty;
            public string OriginalLabel { get; set; } = string.Empty;
            public MotorIdentity MotorInfo { get; set; } = new MotorIdentity();
        }

        private sealed class HistoricalPairScanResult
        {
            public int TotalTdmsCount { get; set; }
            public List<HistoricalInferencePair> Pairs { get; } = new List<HistoricalInferencePair>();
            public List<string> IncompleteMessages { get; } = new List<string>();
        }

        private sealed class MotorIdentity
        {
            public string MotorModel { get; set; } = string.Empty;
            public string ProductionLine { get; set; } = string.Empty;
            public string MotorSeries { get; set; } = string.Empty;
        }

        private sealed class CaptureDirectionResult
        {
            public string FilePath { get; set; }
            public CaptureQualityResult Quality { get; set; }
            public double[] ChannelOneData { get; set; } = Array.Empty<double>();
            public double SampleRate { get; set; }
        }

        private sealed class CaptureQualityResult
        {
            public MotorDirection Direction { get; set; }
            public bool Passed { get; set; }
            public string Message { get; set; } = string.Empty;
            public string DisplayReason { get; set; } = string.Empty;
            public int PointCount { get; set; }
            public double Mean { get; set; }
            public double AcRms { get; set; }
            public double AcP95 { get; set; }
            public double AcPeak { get; set; }

            public string DirectionText => Direction == MotorDirection.Forward ? "正转" : "反转";

            public string MetricsText =>
                "点数 " + PointCount.ToString(CultureInfo.InvariantCulture)
                + "，DC " + Mean.ToString("0.###", CultureInfo.InvariantCulture)
                + "g，AC RMS " + AcRms.ToString("0.###", CultureInfo.InvariantCulture)
                + "g，AC P95 " + AcP95.ToString("0.###", CultureInfo.InvariantCulture)
                + "g，AC Peak " + AcPeak.ToString("0.###", CultureInfo.InvariantCulture) + "g";
        }

        private sealed class NormalizedSpectrogramRunResult
        {
            public MotorDirection Direction { get; set; }
            public string ResultText { get; set; } = "--";
            public string ImagePath { get; set; } = string.Empty;
            public bool Success { get; set; }
            public string Error { get; set; } = string.Empty;
        }

        private sealed class ToolCommand
        {
            public ToolCommand(string fileName, string argumentPrefix, bool isPythonScript)
            {
                FileName = fileName;
                ArgumentPrefix = argumentPrefix;
                IsPythonScript = isPythonScript;
            }

            public string FileName { get; }
            public string ArgumentPrefix { get; }
            public bool IsPythonScript { get; }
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

        public async Task AutoConnectHardwareAndEnableLiveOutputAsync()
        {
            if (_disposed)
                return;

            try
            {
                AddLog("启动自动初始化：连接运动控制卡、允许真实输出、连接采集卡。");

                if (!MotionConnected)
                    await ConnectMotionControllerAsync();

                if (MotionConnected)
                {
                    LiveMotionEnabled = true;
                    AddLog("启动自动初始化：已允许真实输出。");
                }

                if (Device == null)
                    await AutoScanAndConnectAsync();
            }
            catch (Exception ex)
            {
                AddLog("启动自动初始化失败：" + ex.Message);
            }
        }

        public async Task StartFromShortcutAsync()
        {
            if (_disposed)
                return;

            if (Started || TrainingBusy)
            {
                AddLog("快捷键启动采集被忽略：当前已有流程运行中。");
                return;
            }

            AddLog("快捷键 Ctrl+J/K/L 触发开始采集。");
            await StartAsync();
        }

        public async Task PreloadInferenceServiceAsync()
        {
            if (_disposed)
                return;

            await Task.WhenAll(WarmupSixBandModelAsync(), WarmupDetrModelAsync());

        }

        private async Task WarmupSixBandModelAsync()
        {
            try
            {
                string packageDir = ResolveSixBandPackageDirectory();
                await _sixBandLock.WaitAsync();
                try
                {
                    await EnsureSixBandProcessAsync(packageDir, CancellationToken.None);
                }
                finally
                {
                    _sixBandLock.Release();
                }
            }
            catch (Exception ex)
            {
                AddLog("六段时域增强模型常驻服务预热失败，将回退到单次推理：" + ex.Message);
            }
        }        [RelayCommand]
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
        private void AddMotorModelOption()
        {
            AddTextOption(MotorModelOptions, NewMotorModelOption, value => MotorModel = value, "电机型号");
            NewMotorModelOption = string.Empty;
        }

        [RelayCommand]
        private void RemoveMotorModelOption()
        {
            RemoveSelectedOption(MotorModelOptions, MotorModel, value => MotorModel = value, "电机型号");
        }

        [RelayCommand]
        private void AddMotorSeriesOption()
        {
            AddTextOption(MotorSeriesOptions, NewMotorSeriesOption, value => MotorSeries = value, "电机系列");
            NewMotorSeriesOption = string.Empty;
        }

        [RelayCommand]
        private void RemoveMotorSeriesOption()
        {
            RemoveSelectedOption(MotorSeriesOptions, MotorSeries, value => MotorSeries = value, "电机系列");
        }

        [RelayCommand]
        private void AddProductionLineOption()
        {
            AddTextOption(ProductionLineOptions, NewProductionLineOption, value => ProductionLine = value, "产线");
            NewProductionLineOption = string.Empty;
        }

        [RelayCommand]
        private void RemoveProductionLineOption()
        {
            RemoveSelectedOption(ProductionLineOptions, ProductionLine, value => ProductionLine = value, "产线");
        }

        private void AddTextOption(ObservableCollection<string> options, string text, Action<string> selectValue, string displayName)
        {
            string value = (text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                AddLog("请先填写要新增的" + displayName + "。");
                return;
            }

            string existing = options.FirstOrDefault(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                options.Add(value);
                AddLog(displayName + "选项已新增：" + value);
            }
            else
            {
                value = existing;
                AddLog(displayName + "选项已存在，已切换到：" + value);
            }

            selectValue(value);
            SaveSettingsToDisk(CreateSettingsSnapshot());
        }

        private void RemoveSelectedOption(ObservableCollection<string> options, string selectedValue, Action<string> selectValue, string displayName)
        {
            if (options.Count <= 1)
            {
                AddLog(displayName + "至少保留一个选项。");
                return;
            }

            string value = (selectedValue ?? string.Empty).Trim();
            string existing = options.FirstOrDefault(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                AddLog("请先选择要删除的" + displayName + "。");
                return;
            }

            options.Remove(existing);
            string nextValue = options.FirstOrDefault() ?? string.Empty;
            selectValue(nextValue);
            SaveSettingsToDisk(CreateSettingsSnapshot());
            AddLog(displayName + "选项已删除：" + existing);
        }

        [RelayCommand]
        private void UseCurrentSaveFolderForTraining()
        {
            TrainingDataFolder = SaveFolder;
            if (string.IsNullOrWhiteSpace(TrainingOutputRoot))
                TrainingOutputRoot = Path.Combine(SaveFolder, "模型训练输出");
            TrainingDetailText = "训练数据目录已切换为当前采集保存目录。";
        }

        [RelayCommand]
        private async Task ReplayLastForwardAsync()
        {
            await ReplayTdmsAsync(LastForwardFilePath, "最近正转");
        }

        [RelayCommand]
        private async Task ReplayLastReverseAsync()
        {
            await ReplayTdmsAsync(LastReverseFilePath, "最近反转");
        }

        [RelayCommand]
        private async Task ReplaySelectedFileAsync()
        {
            await ReplayTdmsAsync(ReplaySelectedFilePath, "历史数据");
        }

        [RelayCommand]
        private void StopReplay()
        {
            _audioPlayback.Stop();
            ReplayStatusText = "回放已停止";
            AddLog("数据回放已停止。");
        }

        [RelayCommand]
        private async Task StartModelTrainingAsync()
        {
            if (!CanStartTraining)
                return;

            string inputDir = (TrainingDataFolder ?? string.Empty).Trim();
            if (!Directory.Exists(inputDir))
            {
                TrainingStatusText = "无法开始训练";
                TrainingDetailText = "训练数据目录不存在：" + inputDir;
                AddLog(TrainingDetailText);
                return;
            }

            string[] tdmsFiles;
            try
            {
                TrainingStatusText = "正在扫描训练数据";
                TrainingDetailText = inputDir;
                StatusMessage = "正在准备模型训练";
                await Task.Yield();

                tdmsFiles = await Task.Run(() => Directory
                        .EnumerateFiles(inputDir, "*", SearchOption.AllDirectories)
                        .Where(path => string.Equals(Path.GetExtension(path), ".tdms", StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray());
            }
            catch (Exception ex)
            {
                TrainingStatusText = "无法读取训练数据";
                TrainingDetailText = BusinessLogFormatter.Format(ex.Message) ?? "处理失败，请查看日志。";
                AddLog("扫描训练数据失败：" + ex.Message);
                return;
            }
            bool hasOk = tdmsFiles.Any(path => Path.GetFileName(path).IndexOf("OK", StringComparison.OrdinalIgnoreCase) >= 0);
            bool hasNg = tdmsFiles.Any(path => Path.GetFileName(path).IndexOf("NG", StringComparison.OrdinalIgnoreCase) >= 0);
            bool hasForward = tdmsFiles.Any(path => Path.GetFileName(path).Contains("正转") || Path.GetFileName(path).Contains("正传"));
            bool hasReverse = tdmsFiles.Any(path => Path.GetFileName(path).Contains("反转"));
            if (tdmsFiles.Length < 4 || !hasOk || !hasNg || !hasForward || !hasReverse)
            {
                TrainingStatusText = "训练数据不完整";
                TrainingDetailText = "目录中必须同时包含带 OK、NG、正转、反转标记的 TDMS 文件，当前共发现 "
                    + tdmsFiles.Length.ToString(CultureInfo.InvariantCulture) + " 个。";
                AddLog(TrainingDetailText);
                return;
            }

            string packageDir;
            try
            {
                packageDir = ResolveTrainingPackageDirectory();
            }
            catch (Exception ex)
            {
                TrainingStatusText = "未找到训练程序";
                TrainingDetailText = BusinessLogFormatter.Format(ex.Message) ?? "处理失败，请查看日志。";
                AddLog("模型训练无法启动：" + ex.Message);
                return;
            }

            string outputRoot = string.IsNullOrWhiteSpace(TrainingOutputRoot)
                ? Path.Combine(SaveFolder, "模型训练输出")
                : TrainingOutputRoot.Trim();
            string outputDir;
            try
            {
                outputDir = GetAvailableDirectoryPath(outputRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_非自归一化模型");
                Directory.CreateDirectory(outputDir);
            }
            catch (Exception ex)
            {
                TrainingStatusText = "无法创建训练输出目录";
                TrainingDetailText = BusinessLogFormatter.Format(ex.Message) ?? "处理失败，请查看日志。";
                AddLog("创建训练输出目录失败：" + ex.Message);
                return;
            }

            TrainingBusy = true;
            TrainingProgress = 0;
            TrainingStatusText = "正在启动训练";
            TrainingDetailText = "已发现 " + tdmsFiles.Length.ToString(CultureInfo.InvariantCulture) + " 个 TDMS 文件";
            StatusMessage = "模型训练中";
            AddLog("开始训练新模型，数据目录：" + inputDir);
            AddLog("本次训练输出目录：" + outputDir);

            _trainingCts?.Dispose();
            _trainingCts = new CancellationTokenSource();
            CancellationToken cancellationToken = _trainingCts.Token;

            try
            {
                ToolCommand trainingTool = ResolveToolCommand(packageDir, TrainingExecutableFileName, TrainingScriptFileName);
                string arguments = trainingTool.ArgumentPrefix
                    + " --input-dir " + Quote(inputDir)
                    + " --output-dir " + Quote(outputDir)
                    + " --amplitude-normalization none";
                await RunTrainingProcessAsync(packageDir, trainingTool.FileName, arguments, cancellationToken);

                string modelPath = Path.Combine(outputDir, "model.joblib");
                if (!File.Exists(modelPath))
                    modelPath = Path.Combine(outputDir, "tdms_ch1_pair_six_band_svm.joblib");
                if (!File.Exists(modelPath))
                    throw new FileNotFoundException("训练进程已结束，但没有找到模型文件。", modelPath);

                TrainingStatusText = "训练完成，正在载入模型";
                TrainingDetailText = modelPath;
                await VerifyAndActivateCustomModelAsync(modelPath, cancellationToken);
                TrainingProgress = 100;
                TrainingStatusText = "训练完成，模型已载入";
                TrainingDetailText = modelPath;
                StatusMessage = "新模型已载入";
                AddLog("训练完成并已载入自训练模型：" + modelPath);
            }
            catch (OperationCanceledException)
            {
                TrainingStatusText = "训练已取消";
                TrainingDetailText = "已停止本次训练；已写出的中间文件保留在：" + outputDir;
                StatusMessage = "模型训练已取消";
                AddLog(TrainingDetailText);
                TryDeleteDirectoryIfEmpty(outputDir);
            }
            catch (Exception ex)
            {
                TrainingStatusText = "训练失败";
                TrainingDetailText = BusinessLogFormatter.Format(ex.Message) ?? "处理失败，请查看日志。";
                StatusMessage = "模型训练失败";
                AddLog("模型训练失败：" + ex.Message);
                TryDeleteDirectoryIfEmpty(outputDir);
            }
            finally
            {
                TrainingBusy = false;
                _trainingCts?.Dispose();
                _trainingCts = null;
            }
        }

        private void TryDeleteDirectoryIfEmpty(string directoryPath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(directoryPath)
                    && Directory.Exists(directoryPath)
                    && !Directory.EnumerateFileSystemEntries(directoryPath).Any())
                {
                    Directory.Delete(directoryPath);
                    AddLog("训练未生成文件，已清理空输出目录：" + directoryPath);
                }
            }
            catch
            {
            }
        }

        [RelayCommand]
        private void CancelModelTraining()
        {
            if (!TrainingBusy)
                return;

            TrainingStatusText = "正在取消训练";
            TrainingDetailText = "正在停止模型训练...";
            _trainingCts?.Cancel();
        }

        [RelayCommand]
        private async Task StartHistoricalInferenceAsync()
        {
            await RunHistoricalInferenceAsync(false);
        }

        [RelayCommand]
        private async Task ContinueHistoricalInferenceAsync()
        {
            await RunHistoricalInferenceAsync(true);
        }

        [RelayCommand]
        private void CancelHistoricalInference()
        {
            if (!HistoricalInferenceBusy)
                return;

            HistoricalInferenceStatusText = "正在取消历史推理";
            HistoricalInferenceDetailText = "当前样本完成后将停止。";
            _historicalInferenceCts?.Cancel();
        }

        private async Task RunHistoricalInferenceAsync(bool ignoreIncompletePairs)
        {
            if (!CanStartHistoricalInference && !ignoreIncompletePairs)
                return;

            string modelPath = (HistoricalInferenceModelPath ?? string.Empty).Trim();
            string dataFolder = (HistoricalInferenceDataFolder ?? string.Empty).Trim();
            if (!File.Exists(modelPath))
            {
                HistoricalInferenceStatusText = "模型文件不存在";
                HistoricalInferenceDetailText = modelPath;
                return;
            }

            if (!Directory.Exists(dataFolder))
            {
                HistoricalInferenceStatusText = "数据目录不存在";
                HistoricalInferenceDetailText = dataFolder;
                return;
            }

            HistoricalInferenceStatusText = "正在扫描历史数据";
            HistoricalInferenceDetailText = dataFolder;
            HistoricalInferenceProgress = 0;
            HistoricalInferenceResultWorkbookPath = string.Empty;
            HistoricalInferencePreviewRows.Clear();
            AddLog("开始扫描历史推理数据目录：" + dataFolder);

            HistoricalPairScanResult scan;
            try
            {
                scan = await Task.Run(() => ScanHistoricalInferencePairs(dataFolder));
            }
            catch (Exception ex)
            {
                HistoricalInferenceStatusText = "扫描历史数据失败";
                HistoricalInferenceDetailText = ex.Message;
                AddLog("扫描历史推理数据失败：" + ex.Message);
                return;
            }

            HistoricalInferenceHasIncompletePairs = scan.IncompleteMessages.Count > 0;
            HistoricalInferenceMissingSummary = BuildHistoricalMissingSummary(scan);
            HistoricalInferencePreviewRows.Clear();
            foreach (string preview in BuildHistoricalPreviewRows(scan).Take(200))
                HistoricalInferencePreviewRows.Add(preview);

            if (scan.Pairs.Count == 0)
            {
                HistoricalInferenceStatusText = "没有找到完整正反转样本";
                HistoricalInferenceDetailText = HistoricalInferenceMissingSummary;
                AddLog("历史推理未找到完整正反转样本。");
                return;
            }

            if (scan.IncompleteMessages.Count > 0 && !ignoreIncompletePairs)
            {
                HistoricalInferenceStatusText = "发现数据不完整";
                HistoricalInferenceDetailText = "完整样本 " + scan.Pairs.Count.ToString(CultureInfo.InvariantCulture)
                    + " 对，不完整样本 " + scan.IncompleteMessages.Count.ToString(CultureInfo.InvariantCulture)
                    + " 个。可点击“继续推理完整样本”。";
                AddLog("历史推理发现不完整样本：" + HistoricalInferenceMissingSummary);
                return;
            }

            HistoricalModelSelection modelSelection;
            try
            {
                modelSelection = ResolveHistoricalModelSelection(modelPath);
            }
            catch (Exception ex)
            {
                HistoricalInferenceStatusText = "模型无法使用";
                HistoricalInferenceDetailText = ex.Message;
                AddLog("历史推理模型无法使用：" + ex.Message);
                return;
            }

            HistoricalInferenceBusy = true;
            HistoricalInferenceProgress = 0;
            HistoricalInferenceStatusText = "历史推理中";
            HistoricalInferenceDetailText = "完整样本 " + scan.Pairs.Count.ToString(CultureInfo.InvariantCulture) + " 对";
            StatusMessage = "历史数据推理中";
            _historicalInferenceCts?.Dispose();
            _historicalInferenceCts = new CancellationTokenSource();
            CancellationToken cancellationToken = _historicalInferenceCts.Token;
            var rows = new List<XlsxResultWriter.HistoricalInferenceResultRow>();

            try
            {
                for (int i = 0; i < scan.Pairs.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    HistoricalInferencePair pair = scan.Pairs[i];
                    HistoricalInferenceProgress = Math.Round(i * 100.0 / scan.Pairs.Count, 1);
                    HistoricalInferenceDetailText = "正在推理 " + (i + 1).ToString(CultureInfo.InvariantCulture)
                        + " / " + scan.Pairs.Count.ToString(CultureInfo.InvariantCulture)
                        + "：" + pair.DataName;
                    AddLog("历史推理：" + pair.DataName);

                    InferenceRunResult result = await RunSixBandInferenceAsync(
                        modelSelection.PackageDir,
                        modelSelection.ModelKey,
                        "历史六段推理",
                        pair.ForwardPath,
                        pair.ReversePath,
                        cancellationToken,
                        modelSelection.ModelFile);

                    string resultText = FormatSixBandResultForWorkbook(result.ThresholdText, result.ResultText);
                    if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
                        resultText = "分析失败：" + result.Error;

                    rows.Add(new XlsxResultWriter.HistoricalInferenceResultRow
                    {
                        DataName = pair.DataName,
                        OriginalLabel = pair.OriginalLabel,
                        MotorModel = pair.MotorInfo.MotorModel,
                        ProductionLine = pair.MotorInfo.ProductionLine,
                        MotorSeries = pair.MotorInfo.MotorSeries,
                        InferenceResult = resultText,
                        ModelName = modelSelection.DisplayName
                    });
                }

                string outputPath = Path.Combine(dataFolder, "历史推理结果_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".xlsx");
                XlsxResultWriter.WriteHistoricalInferenceResults(outputPath, rows);
                HistoricalInferenceResultWorkbookPath = outputPath;
                HistoricalInferenceProgress = 100;
                HistoricalInferenceStatusText = "历史推理完成";
                HistoricalInferenceDetailText = "已推理完整样本 " + rows.Count.ToString(CultureInfo.InvariantCulture) + " 对，结果表：" + outputPath;
                StatusMessage = "历史数据推理完成";
                AddLog("历史推理结果已保存：" + outputPath);
            }
            catch (OperationCanceledException)
            {
                HistoricalInferenceStatusText = "历史推理已取消";
                HistoricalInferenceDetailText = "已生成结果 " + rows.Count.ToString(CultureInfo.InvariantCulture) + " 行，取消时未写出最终表格。";
                StatusMessage = "历史数据推理已取消";
                AddLog(HistoricalInferenceDetailText);
            }
            catch (Exception ex)
            {
                HistoricalInferenceStatusText = "历史推理失败";
                HistoricalInferenceDetailText = ex.Message;
                StatusMessage = "历史数据推理失败";
                AddLog("历史推理失败：" + ex.Message);
            }
            finally
            {
                HistoricalInferenceBusy = false;
                _historicalInferenceCts?.Dispose();
                _historicalInferenceCts = null;
            }
        }

        private HistoricalModelSelection ResolveHistoricalModelSelection(string modelPath)
        {
            string fullPath = Path.GetFullPath(modelPath);
            string extension = Path.GetExtension(fullPath);
            if (string.Equals(extension, ".joblib", StringComparison.OrdinalIgnoreCase))
            {
                return new HistoricalModelSelection
                {
                    PackageDir = ResolveSixBandPackageDirectory(),
                    ModelFile = fullPath,
                    ModelKey = CustomTrainedModelKey,
                    DisplayName = Path.GetFileName(fullPath)
                };
            }

            string packageDir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(packageDir))
                throw new InvalidOperationException("无法识别模型所在目录。");

            EnsureToolExists(packageDir, SixBandExecutableFileName, SixBandStrictScript);
            return new HistoricalModelSelection
            {
                PackageDir = packageDir,
                ModelFile = null,
                ModelKey = Path.GetFileNameWithoutExtension(fullPath),
                DisplayName = Path.GetFileName(packageDir)
            };
        }

        private static HistoricalPairScanResult ScanHistoricalInferencePairs(string dataFolder)
        {
            string[] files = Directory
                .EnumerateFiles(dataFolder, "*", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetExtension(path), ".tdms", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                string direction = GetHistoricalDirection(file);
                if (string.IsNullOrWhiteSpace(direction))
                    continue;

                string key = BuildHistoricalPairKey(file);
                if (!groups.TryGetValue(key, out List<string> group))
                {
                    group = new List<string>();
                    groups[key] = group;
                }

                group.Add(file);
            }

            var result = new HistoricalPairScanResult { TotalTdmsCount = files.Length };
            foreach (KeyValuePair<string, List<string>> item in groups.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            {
                List<string> forwardFiles = item.Value
                    .Where(path => string.Equals(GetHistoricalDirection(path), "正转", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                List<string> reverseFiles = item.Value
                    .Where(path => string.Equals(GetHistoricalDirection(path), "反转", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int pairCount = Math.Min(forwardFiles.Count, reverseFiles.Count);
                for (int i = 0; i < pairCount; i++)
                {
                    result.Pairs.Add(new HistoricalInferencePair
                    {
                        PairKey = item.Key,
                        ForwardPath = forwardFiles[i],
                        ReversePath = reverseFiles[i],
                        DataName = BuildHistoricalDataName(item.Key, forwardFiles[i], reverseFiles[i], i, pairCount),
                        OriginalLabel = ExtractOriginalTrainingLabel(forwardFiles[i], reverseFiles[i]),
                        MotorInfo = ExtractMotorIdentity(forwardFiles[i], reverseFiles[i])
                    });
                }

                int missingForward = reverseFiles.Count - pairCount;
                int missingReverse = forwardFiles.Count - pairCount;
                if (missingForward > 0)
                    result.IncompleteMessages.Add(item.Key + " 缺少正转 " + missingForward.ToString(CultureInfo.InvariantCulture) + " 个");
                if (missingReverse > 0)
                    result.IncompleteMessages.Add(item.Key + " 缺少反转 " + missingReverse.ToString(CultureInfo.InvariantCulture) + " 个");
            }

            int directionalFileCount = groups.Values.Sum(group => group.Count);
            int ignoredFileCount = files.Length - directionalFileCount;
            if (ignoredFileCount > 0)
                result.IncompleteMessages.Add("有 " + ignoredFileCount.ToString(CultureInfo.InvariantCulture) + " 个TDMS文件未包含正转/反转方向，已忽略");

            if (files.Length % 2 != 0)
                result.IncompleteMessages.Insert(0, "TDMS文件总数为奇数：" + files.Length.ToString(CultureInfo.InvariantCulture) + " 个");

            return result;
        }

        private static IEnumerable<string> BuildHistoricalPreviewRows(HistoricalPairScanResult scan)
        {
            yield return "共发现TDMS：" + scan.TotalTdmsCount.ToString(CultureInfo.InvariantCulture)
                + " 个，完整样本：" + scan.Pairs.Count.ToString(CultureInfo.InvariantCulture) + " 对";

            foreach (HistoricalInferencePair pair in scan.Pairs.Take(50))
                yield return "完整：" + pair.DataName + "，原本标签：" + pair.OriginalLabel;

            foreach (string message in scan.IncompleteMessages.Take(50))
                yield return "警告：" + message;
        }

        private static string BuildHistoricalMissingSummary(HistoricalPairScanResult scan)
        {
            if (scan.IncompleteMessages.Count == 0)
                return "未发现缺失正反转数据。";

            return string.Join("；", scan.IncompleteMessages.Take(12))
                + (scan.IncompleteMessages.Count > 12 ? "；其余 " + (scan.IncompleteMessages.Count - 12).ToString(CultureInfo.InvariantCulture) + " 条略" : string.Empty);
        }

        private static string GetHistoricalDirection(string filePath)
        {
            string name = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
            if (name.Contains("正转") || name.Contains("正传"))
                return "正转";
            if (name.Contains("反转"))
                return "反转";
            return string.Empty;
        }

        private static string BuildHistoricalPairKey(string filePath)
        {
            string timestamp = ExtractFileTimestamp(filePath);
            string binaryLabel = ExtractOriginalLabelFromFileName(filePath);
            if (!string.IsNullOrWhiteSpace(timestamp))
                return (string.IsNullOrWhiteSpace(binaryLabel) ? "UNKNOWN" : binaryLabel) + "_TS_" + timestamp;

            string stem = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
            stem = Regex.Replace(stem, "(正转|正传|反转)", string.Empty);
            stem = Regex.Replace(stem, @"[\s_\-]+", "_").Trim('_');
            return string.IsNullOrWhiteSpace(stem) ? Path.GetFileNameWithoutExtension(filePath) : stem.ToUpperInvariant();
        }

        private static string BuildHistoricalDataName(string pairKey, string forwardPath, string reversePath, int index, int pairCount)
        {
            string timestamp = ExtractFileTimestamp(forwardPath);
            if (string.IsNullOrWhiteSpace(timestamp))
                timestamp = ExtractFileTimestamp(reversePath);

            string label = ExtractOriginalTrainingLabel(forwardPath, reversePath);
            string name = string.IsNullOrWhiteSpace(timestamp) ? pairKey : (string.IsNullOrWhiteSpace(label) ? timestamp : label + "_" + timestamp);
            if (pairCount > 1)
                name += "_" + (index + 1).ToString(CultureInfo.InvariantCulture);
            return name;
        }

        private static string ExtractOriginalTrainingLabel(string forwardPath, string reversePath)
        {
            string forwardLabel = ExtractOriginalTrainingLabelFromFileName(forwardPath);
            string reverseLabel = ExtractOriginalTrainingLabelFromFileName(reversePath);
            if (!string.IsNullOrWhiteSpace(forwardLabel) && string.Equals(forwardLabel, reverseLabel, StringComparison.OrdinalIgnoreCase))
                return forwardLabel;
            if (!string.IsNullOrWhiteSpace(forwardLabel))
                return forwardLabel;
            return reverseLabel;
        }

        private static string ExtractOriginalTrainingLabelFromFileName(string filePath)
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
            Match sixBand = Regex.Match(fileName, @"^([1-6]_(?:高置信|弱倾向|倾向)(?:OK|NG))(?:_|-|$)", RegexOptions.IgnoreCase);
            if (sixBand.Success)
                return sixBand.Groups[1].Value;

            Match textSixBand = Regex.Match(fileName, @"^((?:高置信|弱倾向|倾向)(?:OK|NG))(?:_|-|$)", RegexOptions.IgnoreCase);
            if (textSixBand.Success)
                return textSixBand.Groups[1].Value;

            return ExtractOriginalLabelFromFileName(filePath);
        }

        private static MotorIdentity ExtractMotorIdentity(string forwardPath, string reversePath)
        {
            MotorIdentity forward = ExtractMotorIdentityFromFileName(forwardPath);
            if (!IsEmptyMotorIdentity(forward))
                return forward;

            MotorIdentity reverse = ExtractMotorIdentityFromFileName(reversePath);
            return reverse;
        }

        private static bool IsEmptyMotorIdentity(MotorIdentity identity)
        {
            return identity == null
                || (string.IsNullOrWhiteSpace(identity.MotorModel)
                    && string.IsNullOrWhiteSpace(identity.ProductionLine)
                    && string.IsNullOrWhiteSpace(identity.MotorSeries));
        }

        private static MotorIdentity ExtractMotorIdentityFromFileName(string filePath)
        {
            string stem = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(stem))
                return new MotorIdentity();

            stem = Regex.Replace(stem, @"(?:^|_)\d{8}_\d{6}(?:_|$)", "_");
            stem = Regex.Replace(stem, @"(^|_)(正转|正传|反转)(_|$)", "_");
            stem = Regex.Replace(stem, @"^(?:(?:[1-6]_)?(?:高置信|弱倾向|倾向)?(?:OK|NG)|模糊不清|模糊)(?:_|-|$)", string.Empty, RegexOptions.IgnoreCase);
            stem = Regex.Replace(stem, @"[\s_\-]+", "_").Trim('_');

            string[] parts = stem
                .Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();

            if (parts.Length < 3)
                return new MotorIdentity();

            return new MotorIdentity
            {
                MotorModel = parts[0],
                MotorSeries = parts[1],
                ProductionLine = parts[2]
            };
        }

        [RelayCommand]
        private async Task LoadCustomModelAsync()
        {
            if (TrainingBusy || InferenceBusy || Started)
                return;

            string modelPath = (ActiveCustomModelPath ?? string.Empty).Trim();
            try
            {
                TrainingStatusText = "正在载入已有模型";
                TrainingDetailText = modelPath;
                await VerifyAndActivateCustomModelAsync(modelPath, CancellationToken.None);
                TrainingStatusText = "已有模型载入完成";
                TrainingDetailText = modelPath;
                AddLog("已载入自训练模型：" + modelPath);
            }
            catch (Exception ex)
            {
                CustomModelStateText = "模型载入失败";
                TrainingStatusText = "模型载入失败";
                TrainingDetailText = BusinessLogFormatter.Format(ex.Message) ?? "处理失败，请查看日志。";
                AddLog("自训练模型载入失败：" + ex.Message);
            }
        }

        private async Task VerifyAndActivateCustomModelAsync(string modelPath, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
                throw new FileNotFoundException("指定的 joblib 模型不存在。", modelPath);

            string fullModelPath = Path.GetFullPath(modelPath);
            string packageDir = ResolveTrainingPackageDirectory();
            string output;
            string verifierPath = Path.Combine(packageDir, VerifyModelExecutableFileName);
            if (File.Exists(verifierPath))
            {
                output = await RunExternalProcessAsync(verifierPath, Quote(fullModelPath), packageDir, cancellationToken, "模型载入");
            }
            else
            {
                string pythonCode = "import joblib,sys; p=joblib.load(sys.argv[1]); "
                    + "assert 'model' in p and 'selected_columns' in p; "
                    + "print('MODEL_LOADED', len(p['selected_columns']))";
                output = await RunPythonProcessAsync(
                    Path.GetDirectoryName(fullModelPath) ?? Environment.CurrentDirectory,
                    "-u -c " + Quote(pythonCode) + " " + Quote(fullModelPath),
                    cancellationToken,
                    "模型载入");
            }

            if (output.IndexOf("MODEL_LOADED", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException("Python 已执行，但没有确认模型载入成功。");

            ActiveCustomModelPath = fullModelPath;
            CustomModelStateText = "已载入并启用：" + fullModelPath;
            SaveSettingsToDisk(CreateSettingsSnapshot());
        }

        private async Task RunTrainingProcessAsync(string workingDirectory, string fileName, string arguments, CancellationToken cancellationToken)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = ToolProcessEncoding,
                StandardErrorEncoding = ToolProcessEncoding
            };
            ConfigureToolProcessEncoding(psi);
            try
            {
                psi.EnvironmentVariables["BRC_INFER_EXE_PATH"] = Path.Combine(ResolveSixBandPackageDirectory(), SixBandExecutableFileName);
            }
            catch
            {
                psi.EnvironmentVariables["BRC_INFER_EXE_PATH"] = Path.Combine(workingDirectory, SixBandExecutableFileName);
            }
            AddNativeSearchPath(psi, workingDirectory);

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
                _trainingProcess = process;
                var outputBuilder = new StringBuilder();
                await Task.Run(() => process.Start(), cancellationToken);
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();

                while (true)
                {
                    string line = await process.StandardOutput.ReadLineAsync();
                    if (line == null)
                        break;

                    outputBuilder.AppendLine(line);
                    if (TryApplyTrainingProgress(line))
                        continue;

                    if (!string.IsNullOrWhiteSpace(line))
                        AddLog("训练程序：" + line.Trim());
                }

                await Task.Run(() => process.WaitForExit());
                string stderr = await stderrTask;
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    outputBuilder.AppendLine(stderr);
                    AppendPythonOutputLog(stderr, new StringBuilder(), "训练程序");
                }

                if (process.ExitCode != 0)
                {
                    string errorText = outputBuilder.ToString();
                    if (errorText.Length > 5000)
                        errorText = errorText.Substring(errorText.Length - 5000);
                    throw new InvalidOperationException("Python 训练失败，退出码 " + process.ExitCode + "。" + Environment.NewLine + errorText);
                }
            }

            _trainingProcess = null;
        }

        private bool TryApplyTrainingProgress(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("BRC_PROGRESS|", StringComparison.Ordinal))
                return false;

            string[] parts = line.Split(new[] { '|' }, 4);
            if (parts.Length < 3 || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double progress))
                return false;

            TrainingProgress = Math.Max(0, Math.Min(100, progress));
            TrainingStatusText = parts[2];
            TrainingDetailText = parts.Length >= 4 ? parts[3] : string.Empty;
            StatusMessage = "模型训练中：" + TrainingStatusText + " " + TrainingProgress.ToString("0") + "%";
            return true;
        }

        [RelayCommand]
        private async Task ConnectMotionControllerAsync()
        {
            if (MotionConnecting || Started)
                return;

            MotionConnecting = true;
            MotionStatusText = "正在连接运动控制卡...";
            try
            {
                DisconnectMotionControllerInternal(false);
                IMotionController controller = await Task.Run(() => ZMotionController.Connect(MotionControllerIp));
                _motionController = controller;
                MotionConnected = true;
                MotionStatusText = "运动控制卡连接成功";
                AddLog("运动控制卡连接成功：" + controller.IpAddress);

                _motionPollingCts = new CancellationTokenSource();
                await RefreshMotionSnapshotAsync(_motionPollingCts.Token);
                _ = PollMotionControllerAsync(controller, _motionPollingCts.Token);
            }
            catch (Exception ex)
            {
                DisconnectMotionControllerInternal(false);
                MotionStatusText = "运动控制卡连接失败";
                AddLog("运动控制卡连接失败：" + FormatMotionException(ex));
            }
            finally
            {
                MotionConnecting = false;
            }
        }

        [RelayCommand]
        private void DisconnectMotionController()
        {
            if (Started)
            {
                AddLog("自动流程运行中，不能断开运动控制卡；请先停止流程。");
                return;
            }

            DisconnectMotionControllerInternal(true);
        }

        [RelayCommand]
        private async Task SetMotionOutputAsync(string action)
        {
            if (!ManualMotionEnabled || _motionController == null)
            {
                AddLog("手动动作被拒绝：请先连接运动控制卡并勾选“允许真实输出”。");
                return;
            }

            int output;
            bool enabled;
            string name;
            switch ((action ?? string.Empty).ToUpperInvariant())
            {
                case "CY1_ON": output = MotionIoMap.SensorValve; enabled = true; name = "CY1顶针气缸到工作位"; break;
                case "CY1_OFF": output = MotionIoMap.SensorValve; enabled = false; name = "CY1顶针气缸回原位"; break;
                case "CY2_ON": output = MotionIoMap.PowerPressValve; enabled = true; name = "CY2供电下压气缸到工作位"; break;
                case "CY2_OFF": output = MotionIoMap.PowerPressValve; enabled = false; name = "CY2供电下压气缸回原位"; break;
                case "CY3_ON": output = MotionIoMap.PowerSlideValve; enabled = true; name = "CY3供电横移气缸到工作位"; break;
                case "CY3_OFF": output = MotionIoMap.PowerSlideValve; enabled = false; name = "CY3供电横移气缸回原位"; break;
                default:
                    AddLog("未知的手动运动命令：" + action);
                    return;
            }

            try
            {
                await Task.Run(() => _motionController.WriteOutput(output, enabled));
                AddLog("手动动作：" + name + "，OUT" + output + "=" + (enabled ? "1" : "0"));
                await RefreshMotionSnapshotAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                MotionStatusText = "手动动作失败";
                AddLog("手动动作失败：" + FormatMotionException(ex));
            }
        }

        [RelayCommand]
        private async Task ReturnAllCylindersAsync()
        {
            if (!ManualMotionEnabled)
            {
                AddLog("回原位命令被拒绝：请先连接运动控制卡并勾选“允许真实输出”。");
                return;
            }

            await RetractAllCylindersAsync(CancellationToken.None, false);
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

            if (AcquisitionSeconds != NormalizedSpectrogramDurationSeconds)
            {
                StatusMessage = "单方向采集时长必须固定为3秒";
                AddLog("无法开始采集：突变异音检测要求单方向数据为3秒。请恢复采集时长后重试。");
                return;
            }

            if (!MotionConnected || _motionController == null)
            {
                StatusMessage = "运动控制卡未连接";
                AddLog("无法开始自动测试：运动控制卡未连接。");
                return;
            }

            if (!LiveMotionEnabled)
            {
                StatusMessage = "真实输出未授权";
                AddLog("无法开始自动测试：请先确认现场安全，再勾选“允许真实输出”。");
                return;
            }

            _startCts = new CancellationTokenSource();
            AcquisitionDiagnostics.Event("test.begin", "device=" + Device.ModuleInfo.DeviceId
                + "; interface=" + Device.ModuleInfo.InterfaceType + "; sample_rate=" + SelectedSampleRate
                + "; batch_points=" + PointCount + "; acquisition_seconds=" + AcquisitionSeconds);
            _audioPlayback.Stop();
            Started = true;
            ForwardLampOn = false;
            ReverseLampOn = false;
            AcquisitionAlarmText = string.Empty;
            Task<bool> returnHomeTask = null;
            bool fixtureReturnCompleted = false;
            bool fixtureReturnedHome = false;

            try
            {
                _currentCaptureFolder = GetDatedSaveFolder();
                Directory.CreateDirectory(_currentCaptureFolder);
                AddLog("本次采集保存目录：" + _currentCaptureFolder);
                SaveSettingsToDisk(CreateSettingsSnapshot());
                ResetInferenceResult();
                ResetDetrResults();
                if (Renderer is IDirectionalWaveformRenderer waveformRenderer)
                    await waveformRenderer.ClearWaveformsAsync();
                ResetCapturedFileEditor();
                _currentCaptureTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string captureIdentifier = BuildMotorIdentifier();
                string captureLabel = BuildFileLabel();
                AddLog("本次文件命名标识：" + captureIdentifier + "，标签：" + captureLabel + "，时间戳：" + _currentCaptureTimestamp);

                await ValidateAutomaticStartAsync(_startCts.Token);
                await MoveFixtureToWorkAsync(_startCts.Token);

                ConfigureDevice();

                if (FixtureSettleSeconds > 0)
                    await CountDownAsync(FixtureSettleSeconds, "顶针到位，等待传感器建立", _startCts.Token);

                await WaitForSensorStableAsync(_startCts.Token);
                ForwardLampOn = true;
                StatusMessage = "传感器已稳定，正转绿灯已亮，请按下通电按钮";
                AddLog("传感器稳定判定通过，正转绿灯已亮。等待人工通电及电机升速。");
                if (MotorSpinupDelaySeconds > 0)
                    await CountDownAsync(MotorSpinupDelaySeconds, "正转绿灯已亮，请通电并等待电机达到匀速", _startCts.Token);

                CaptureDirectionResult forwardCapture = await CaptureDirectionAsync(MotorDirection.Forward, _startCts.Token);
                string forwardTdms = forwardCapture.FilePath;
                LastForwardFilePath = forwardTdms;
                HasCapturedFiles = true;

                ForwardLampOn = false;
                if (ReverseIntervalSeconds > 0)
                    await CountDownAsync(ReverseIntervalSeconds, "等待切换反转", _startCts.Token);

                CaptureDirectionResult reverseCapture = await CaptureDirectionAsync(MotorDirection.Reverse, _startCts.Token);
                string reverseTdms = reverseCapture.FilePath;

                LastReverseFilePath = reverseTdms;
                HasCapturedFiles = true;

                SafeStopDevice();
                ForwardLampOn = false;
                ReverseLampOn = false;
                AddLog("正转和反转数据采集完成，立即开始气缸复位；模型推理同步进行。");
                returnHomeTask = RetractAllCylindersAsync(CancellationToken.None, false);

                await AnalyzeCapturedPairAsync(forwardCapture, reverseCapture, _startCts.Token);

                fixtureReturnedHome = await returnHomeTask;
                fixtureReturnCompleted = true;
                StatusMessage = fixtureReturnedHome ? "采集、复位和分析完成" : "采集和分析完成，但复位未完全确认";
                AddLog("正转和反转采集及分析完成。");
            }
            catch (OperationCanceledException)
            {
                StatusMessage = "采集已停止";
                AddLog("采集已手动停止。");
            }
            catch (Exception ex)
            {
                AcquisitionAlarmText = "自动测试异常：" + ex.Message;
                StatusMessage = AcquisitionAlarmText;
                AddLog("自动测试异常详情：" + ex);
            }
            finally
            {
                try
                {
                    SafeStopDevice();
                    if (!fixtureReturnCompleted)
                    {
                        fixtureReturnedHome = returnHomeTask != null
                            ? await returnHomeTask
                            : await RetractAllCylindersAsync(CancellationToken.None, false);
                    }

                    if (!fixtureReturnedHome && string.IsNullOrWhiteSpace(AcquisitionAlarmText))
                    {
                        AcquisitionAlarmText = "复位异常：至少一个气缸未确认回到原位，请查看运动控制状态和日志。";
                        StatusMessage = AcquisitionAlarmText;
                    }
                }
                catch (Exception cleanupEx)
                {
                    AcquisitionAlarmText = "自动测试收尾异常：" + cleanupEx.Message;
                    StatusMessage = AcquisitionAlarmText;
                    AddLog("自动测试收尾异常详情：" + cleanupEx);
                }
                finally
                {
                    ForwardLampOn = false;
                    ReverseLampOn = false;
                    Started = false;
                    AcquisitionDiagnostics.Event("test.end", "alarm=" + AcquisitionAlarmText);
                    _currentCaptureTimestamp = null;
                    _currentCaptureFolder = null;
                }
            }
        }

        [RelayCommand]
        private void Stop()
        {
            if (_liveAudio != null) _ = _liveAudio.StopAsync();
            _startCts?.Cancel();
            SafeStopDevice();
            MotionStatusText = "正在停止并回原位...";
        }

        private async Task PollMotionControllerAsync(IMotionController controller, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested && !_disposed)
                {
                    await Task.Delay(250, cancellationToken);
                    MotionIoSnapshot snapshot = await AcquisitionDiagnostics.RunAsync("motion.poll", () => controller.ReadSnapshot(), cancellationToken);
                    if (!ReferenceEquals(controller, _motionController))
                        return;
                    ApplyMotionSnapshot(snapshot);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!_disposed && ReferenceEquals(controller, _motionController))
                {
                    MotionStatusText = "运动控制卡通信中断";
                    AddLog("运动控制卡通信中断：" + FormatMotionException(ex));
                    DisconnectMotionControllerInternal(false);
                    _startCts?.Cancel();
                }
            }
        }

        private async Task<MotionIoSnapshot> RefreshMotionSnapshotAsync(CancellationToken cancellationToken)
        {
            IMotionController controller = _motionController;
            if (controller == null)
                throw new InvalidOperationException("运动控制卡未连接。");

            MotionIoSnapshot snapshot = await AcquisitionDiagnostics.RunAsync("motion.check", () => controller.ReadSnapshot(), cancellationToken);
            ApplyMotionSnapshot(snapshot);
            return snapshot;
        }

        private void ApplyMotionSnapshot(MotionIoSnapshot snapshot)
        {
            SensorCylinderHomeInput = snapshot.SensorCylinderHome;
            SensorCylinderWorkInput = snapshot.SensorCylinderWork;
            PowerPressHomeInput = snapshot.PowerPressHome;
            PowerPressWorkInput = snapshot.PowerPressWork;
            PowerSlideHomeInput = snapshot.PowerSlideHome;
            PowerSlideWorkInput = snapshot.PowerSlideWork;
            MotorPresentInput = snapshot.MotorPresent;
            SensorValveOutput = snapshot.SensorValve;
            PowerPressValveOutput = snapshot.PowerPressValve;
            PowerSlideValveOutput = snapshot.PowerSlideValve;
            MotionIoUpdatedText = snapshot.Timestamp.ToString("HH:mm:ss.fff");
        }

        private async Task ValidateAutomaticStartAsync(CancellationToken cancellationToken)
        {
            MotionIoSnapshot snapshot = await RefreshMotionSnapshotAsync(cancellationToken);
            ValidateNoContradictoryLimits(snapshot);

            if (!IsMotorPresent(snapshot.MotorPresent))
                throw new InvalidOperationException("IN7未检测到电机，自动测试已拒绝启动。");

            var notHome = new List<string>();
            if (!IsLimitActive(snapshot.SensorCylinderHome)) notHome.Add("顶针气缸(SQ1/IN1)");
            if (!IsLimitActive(snapshot.PowerPressHome)) notHome.Add("供电下压气缸(SQ3/IN3)");
            if (!IsLimitActive(snapshot.PowerSlideHome)) notHome.Add("供电横移气缸(SQ5/IN5)");
            if (notHome.Count > 0)
                throw new InvalidOperationException("以下机构不在原位：" + string.Join("、", notHome));

            MotionStatusText = "启动条件满足";
            AddLog("自动测试启动条件检查通过：电机在位，三个气缸均在原位。");
        }

        private async Task MoveFixtureToWorkAsync(CancellationToken cancellationToken)
        {
            await EnsureMotorPresentAsync(cancellationToken);
            await SetOutputAndWaitAsync(MotionIoMap.PowerSlideValve, true, MotionIoMap.PowerSlideWork, "供电横移气缸工作位(SQ6/IN6)", cancellationToken);

            await EnsureMotorPresentAsync(cancellationToken);
            await SetOutputAndWaitAsync(MotionIoMap.PowerPressValve, true, MotionIoMap.PowerPressWork, "供电下压气缸工作位(SQ4/IN4)", cancellationToken);

            await EnsureMotorPresentAsync(cancellationToken);
            await SetOutputAndWaitAsync(MotionIoMap.SensorValve, true, MotionIoMap.SensorCylinderWork, "顶针气缸工作位(SQ2/IN2)", cancellationToken);

            MotionStatusText = "夹具已到工作位";
        }

        private async Task SetOutputAndWaitAsync(int output, bool enabled, int targetInput, string targetName, CancellationToken cancellationToken)
        {
            IMotionController controller = _motionController;
            if (controller == null)
                throw new InvalidOperationException("运动控制卡未连接。");

            MotionStatusText = "动作中：" + targetName;
            await Task.Run(() => controller.WriteOutput(output, enabled), cancellationToken);
            AddLog("OUT" + output + "=" + (enabled ? "1" : "0") + "，等待" + targetName);
            await WaitForLimitInputAsync(targetInput, targetName, cancellationToken);
            MotionIoSnapshot snapshot = await RefreshMotionSnapshotAsync(cancellationToken);
            ValidateNoContradictoryLimits(snapshot);
            AddLog(targetName + "已确认。");
        }

        private async Task WaitForLimitInputAsync(int input, string targetName, CancellationToken cancellationToken)
        {
            IMotionController controller = _motionController;
            if (controller == null)
                throw new InvalidOperationException("运动控制卡未连接。");

            var timeout = TimeSpan.FromSeconds(Math.Max(1, CylinderTimeoutSeconds));
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool rawValue = await Task.Run(() => controller.ReadInput(input), cancellationToken);
                if (IsLimitActive(rawValue))
                    return;
                await Task.Delay(50, cancellationToken);
            }

            throw new TimeoutException(targetName + "在" + Math.Max(1, CylinderTimeoutSeconds) + "秒内未到位。");
        }

        private async Task EnsureMotorPresentAsync(CancellationToken cancellationToken)
        {
            IMotionController controller = _motionController;
            if (controller == null)
                throw new InvalidOperationException("运动控制卡未连接。");

            bool rawValue = await Task.Run(() => controller.ReadInput(MotionIoMap.MotorPresent), cancellationToken);
            if (!IsMotorPresent(rawValue))
                throw new InvalidOperationException("测试过程中IN7失去电机在位信号，流程已停止。");
        }

        private async Task EnsureFixtureAtWorkAsync(CancellationToken cancellationToken)
        {
            MotionIoSnapshot snapshot = await RefreshMotionSnapshotAsync(cancellationToken);
            ValidateNoContradictoryLimits(snapshot);
            if (!IsMotorPresent(snapshot.MotorPresent))
                throw new InvalidOperationException("测试过程中IN7失去电机在位信号，流程已停止。");

            var notAtWork = new List<string>();
            if (!IsLimitActive(snapshot.SensorCylinderWork)) notAtWork.Add("SQ2/IN2");
            if (!IsLimitActive(snapshot.PowerPressWork)) notAtWork.Add("SQ4/IN4");
            if (!IsLimitActive(snapshot.PowerSlideWork)) notAtWork.Add("SQ6/IN6");
            if (notAtWork.Count > 0)
                throw new InvalidOperationException("测试过程中机构离开工作位：" + string.Join("、", notAtWork));
        }

        private async Task<bool> RetractAllCylindersAsync(CancellationToken cancellationToken, bool throwOnFailure)
        {
            IMotionController controller = _motionController;
            if (controller == null || !MotionConnected)
                return false;

            MotionStatusText = "气缸回原位中";
            var failures = new List<string>();
            await RetractOneAsync(controller, MotionIoMap.SensorValve, MotionIoMap.SensorCylinderHome, "顶针气缸(SQ1/IN1)", failures, cancellationToken);
            await RetractOneAsync(controller, MotionIoMap.PowerPressValve, MotionIoMap.PowerPressHome, "供电下压气缸(SQ3/IN3)", failures, cancellationToken);
            await RetractOneAsync(controller, MotionIoMap.PowerSlideValve, MotionIoMap.PowerSlideHome, "供电横移气缸(SQ5/IN5)", failures, cancellationToken);

            try
            {
                await RefreshMotionSnapshotAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                failures.Add("刷新I/O状态失败：" + FormatMotionException(ex));
            }

            if (failures.Count == 0)
            {
                MotionStatusText = "所有气缸已回原位";
                AddLog("所有气缸已按顶针→下压→横移的顺序回原位。");
                return true;
            }

            MotionStatusText = "回原位未完全确认";
            foreach (string failure in failures)
                AddLog("回原位警告：" + failure);

            AcquisitionAlarmText = "复位异常：" + string.Join("；", failures);
            if (throwOnFailure)
                throw new InvalidOperationException(string.Join("；", failures));
            return false;
        }

        private async Task RetractOneAsync(IMotionController controller, int output, int homeInput, string name, List<string> failures, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Run(() => controller.WriteOutput(output, false), cancellationToken);
                AddLog("OUT" + output + "=0，等待" + name + "回原位。");
                await WaitForLimitInputAsync(homeInput, name + "原位", cancellationToken);
            }
            catch (Exception ex)
            {
                failures.Add(name + "：" + FormatMotionException(ex));
            }
        }

        private bool IsLimitActive(bool rawValue)
        {
            return LimitInputActiveWhenOne ? rawValue : !rawValue;
        }

        private bool IsMotorPresent(bool rawValue)
        {
            return MotorPresentWhenOne ? rawValue : !rawValue;
        }

        private void ValidateNoContradictoryLimits(MotionIoSnapshot snapshot)
        {
            var conflicts = new List<string>();
            if (IsLimitActive(snapshot.SensorCylinderHome) && IsLimitActive(snapshot.SensorCylinderWork)) conflicts.Add("顶针气缸SQ1与SQ2");
            if (IsLimitActive(snapshot.PowerPressHome) && IsLimitActive(snapshot.PowerPressWork)) conflicts.Add("供电下压气缸SQ3与SQ4");
            if (IsLimitActive(snapshot.PowerSlideHome) && IsLimitActive(snapshot.PowerSlideWork)) conflicts.Add("供电横移气缸SQ5与SQ6");
            if (conflicts.Count > 0)
                throw new InvalidOperationException("限位信号冲突（原位和工作位同时有效）：" + string.Join("、", conflicts));
        }

        private void DisconnectMotionControllerInternal(bool addLog)
        {
            _motionPollingCts?.Cancel();
            _motionPollingCts?.Dispose();
            _motionPollingCts = null;

            IMotionController controller = _motionController;
            _motionController = null;
            if (controller != null)
            {
                try
                {
                    controller.WriteOutput(MotionIoMap.PowerPressValve, false);
                    controller.WriteOutput(MotionIoMap.PowerSlideValve, false);
                    controller.WriteOutput(MotionIoMap.SensorValve, false);
                }
                catch (Exception ex)
                {
                    if (addLog)
                        AddLog("断开前关闭运动输出失败：" + FormatMotionException(ex));
                }
                finally
                {
                    controller.Dispose();
                }
            }

            MotionConnected = false;
            LiveMotionEnabled = false;
            MotionIoUpdatedText = "--";
            MotionStatusText = "运动控制卡未连接";
            if (addLog)
                AddLog("运动控制卡已断开，OUT1～OUT3已尝试关闭。");
        }

        private static string FormatMotionException(Exception ex)
        {
            if (ex is DllNotFoundException)
                return "未找到厂家64位zauxdll.dll/zmotion.dll。";
            if (ex is BadImageFormatException)
                return "厂家DLL位数不匹配；本程序需要64位DLL。";
            if (ex is EntryPointNotFoundException)
                return "厂家DLL版本不匹配：" + ex.Message;
            return ex.Message;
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

        [RelayCommand]
        private void ApplyManualReviewSelection(string reviewValue)
        {
            ApplyManualReview(reviewValue);
        }

        private void ApplyManualReview(string reviewValue)
        {
            if (!CanMarkManualReview)
            {
                ManualReviewStatusText = "暂无可复判的推理结果";
                AddLog("暂无可复判的推理结果，请先完成一次采集和推理。");
                return;
            }

            try
            {
                bool updated = XlsxResultWriter.SetManualReview(_lastInferenceWorkbookPath, _lastInferenceDataName, reviewValue);
                if (!updated)
                {
                    ManualReviewStatusText = "人工复判写入失败";
                    AddLog("人工复判写入失败：未找到可更新的推理结果行。");
                    return;
                }

                ManualReviewStatusText = "最近一次人工复判：" + reviewValue;
                AddLog("人工复判已写入：" + reviewValue + "，表格：" + _lastInferenceWorkbookPath);
            }
            catch (IOException ex)
            {
                ManualReviewStatusText = "人工复判写入失败，请先关闭表格";
                AddLog("人工复判写入失败，请先关闭推理结果.xlsx：" + ex.Message);
            }
            catch (Exception ex)
            {
                ManualReviewStatusText = "人工复判写入失败";
                AddLog("人工复判写入失败：" + ex.Message);
            }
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
            if (Math.Abs(SelectedSampleRate - TransientRuleEvaluator.RequiredSampleRate) > 0.5)
            {
                throw new InvalidOperationException(
                    "异音前置规则要求采样率为 "
                    + TransientRuleEvaluator.RequiredSampleRate.ToString("0", CultureInfo.InvariantCulture)
                    + " Hz，当前设备实际采样率为 "
                    + SelectedSampleRate.ToString("0.###", CultureInfo.InvariantCulture)
                    + " Hz。请在调试设置中恢复采样率后再采集。");
            }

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
            AcquisitionDiagnostics.Event("device.configured", "actual_sample_rate=" + SelectedSampleRate
                + "; all_channels=" + Device.ModuleInfo.ChannelCount + "; channels="
                + string.Join(",", ChannelProperties.Select(c => c.Id + ":enabled=" + c.IsEnabled
                    + ":coupling=" + c.SelectedCoupling + ":current=" + c.SelectedCurrent)));
        }

        private async Task WaitForSensorStableAsync(CancellationToken cancellationToken)
        {
            await EnsureFixtureAtWorkAsync(cancellationToken);

            var activeChannels = ChannelProperties.Where(c => c.IsEnabled).ToList();
            int channelOneBufferIndex = activeChannels.FindIndex(c => c.Id == 1);
            if (channelOneBufferIndex < 0)
                throw new InvalidOperationException("传感器稳定检测需要启用通道1。");

            int allChannelCount = Device.ModuleInfo.ChannelCount;
            int pointCountPerWindow = Math.Max(1, (int)Math.Round(SelectedSampleRate * SensorStabilityWindowSeconds));
            int requiredWindowCount = Math.Max(1, (int)Math.Ceiling(SensorStabilityRequiredSeconds / SensorStabilityWindowSeconds));
            var detector = new SensorStabilityDetector(requiredWindowCount, SensorStabilityDcLimitG, SensorStabilityDriftLimitG);
            var channelBuffers = activeChannels.Select(_ => new List<double>(pointCountPerWindow)).ToList();
            var timeout = Stopwatch.StartNew();
            var fixtureCheckTimer = Stopwatch.StartNew();

            StatusMessage = "正在判断传感器是否稳定";
            AddLog("开始传感器稳定检测：通道1按 "
                + (SensorStabilityWindowSeconds * 1000).ToString("0", CultureInfo.InvariantCulture)
                + " ms 分窗，连续最近 " + SensorStabilityRequiredSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                + " 秒满足 |均值|≤" + SensorStabilityDcLimitG.ToString("0.00", CultureInfo.InvariantCulture)
                + " g 且漂移≤" + SensorStabilityDriftLimitG.ToString("0.00", CultureInfo.InvariantCulture) + " g。");

            using (AcquisitionDiagnostics.Measure("sdk.start", "stage=stability"))
                Device.Start();
            try
            {
                while (timeout.Elapsed < TimeSpan.FromSeconds(SensorStabilityTimeoutSeconds))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (fixtureCheckTimer.Elapsed >= TimeSpan.FromSeconds(1))
                    {
                        await EnsureFixtureAtWorkAsync(cancellationToken);
                        fixtureCheckTimer.Restart();
                    }

                    int totalPointCount = pointCountPerWindow * allChannelCount;
                    var points = ArrayPool<double>.Shared.Rent(totalPointCount);
                    try
                    {
                        foreach (List<double> channelBuffer in channelBuffers)
                            channelBuffer.Clear();

                        var buffer = points.AsMemory().Slice(0, totalPointCount);
                        await AcquisitionDiagnostics.RunAsync("sdk.read", () => Device.GetChannelsData(buffer, TimeSpan.FromSeconds(2)),
                            cancellationToken, "stage=stability; points_per_channel=" + pointCountPerWindow);
                        AppendEnabledChannels(buffer, allChannelCount, activeChannels, channelBuffers);

                        List<double> channelOne = channelBuffers[channelOneBufferIndex];
                        double sum = 0;
                        int validCount = 0;
                        foreach (double value in channelOne)
                        {
                            if (double.IsNaN(value) || double.IsInfinity(value))
                                continue;

                            sum += value;
                            validCount++;
                        }

                        double mean = validCount == 0 ? double.NaN : sum / validCount;
                        bool stable = detector.AddWindowMean(mean);
                        StatusMessage = "传感器稳定检测中：ch1均值 "
                            + FormatSignedMetric(mean) + " g，近1秒漂移 "
                            + detector.CurrentDrift.ToString("0.000", CultureInfo.InvariantCulture) + " g";

                        if (stable)
                        {
                            AddLog("传感器已稳定：ch1最新均值 " + FormatSignedMetric(detector.LatestMean)
                                + " g，近1秒漂移 " + detector.CurrentDrift.ToString("0.000", CultureInfo.InvariantCulture) + " g。");
                            return;
                        }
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

            throw new TimeoutException("传感器在 " + SensorStabilityTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
                + " 秒内未稳定，请检查顶针接触、气缸压力和传感器安装。");
        }

        private static string FormatSignedMetric(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value)
                ? "--"
                : value.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture);
        }

        private async Task<CaptureDirectionResult> CaptureDirectionAsync(MotorDirection direction, CancellationToken cancellationToken)
        {
            await EnsureFixtureAtWorkAsync(cancellationToken);
            string directionText = direction == MotorDirection.Forward ? "正转" : "反转";
            ForwardLampOn = direction == MotorDirection.Forward;
            ReverseLampOn = direction == MotorDirection.Reverse;
            StatusMessage = directionText + "采集中";
            AddLog(directionText + "采集开始。");
            AddLog("波形显示：" + (RealTimeWaveformEnabled ? "实时，1秒/帧" : "仅采集后显示") + "，每通道最多2048点峰值包络。");

            var activeChannels = ChannelProperties.Where(c => c.IsEnabled).ToList();
            var channelBuffers = activeChannels.Select(_ => new List<double>()).ToList();
            int allChannelCount = Device.ModuleInfo.ChannelCount;
            int targetPointCountPerChannel = Math.Max(1, (int)Math.Round(SelectedSampleRate * Math.Max(1, AcquisitionSeconds)));
            int readPointCountPerChannel = Math.Max(1, PointCount);
            var renderTimer = Stopwatch.StartNew();
            TimeSpan renderInterval = TimeSpan.FromSeconds(1);
            var fixtureCheckTimer = Stopwatch.StartNew();

            LiveAudioMonitor liveAudio = null;
            CancellationTokenRegistration audioCancellation = default;
            try
            {
                if (LiveListeningEnabled && activeChannels.Any(c => c.Id == 1))
                {
                    try
                    {
                        liveAudio = await LiveAudioMonitor.StartAsync((int)Math.Round(SelectedSampleRate),
                            LiveListeningVolume / 100.0, cancellationToken);
                        _liveAudio = liveAudio;
                        liveAudio.Volume = LiveListeningVolume / 100.0;
                        audioCancellation = cancellationToken.Register(() => { _ = liveAudio.StopAsync(); });
                        LiveListeningStatus = directionText + "监听中 · ch1";
                        AddLog("实时听音启动：" + directionText + "，ch1，系统默认音频输出，采样率=" + SelectedSampleRate);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        LiveListeningStatus = "听音不可用：" + ex.Message;
                        AddLog("实时听音无法启动，继续采集：" + ex.Message);
                    }
                }
                else
                    LiveListeningStatus = LiveListeningEnabled ? "ch1未启用（静音）" : "听音已关闭";

                cancellationToken.ThrowIfCancellationRequested();
                using (AcquisitionDiagnostics.Measure("sdk.start", "stage=" + direction))
                    Device.Start();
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
                        await AcquisitionDiagnostics.RunAsync("sdk.read", () => Device.GetChannelsData(buffer, TimeSpan.FromSeconds(2)),
                            cancellationToken, "stage=" + direction + "; points_per_channel=" + currentReadPointCountPerChannel
                                + "; collected_before=" + collectedPointCount);
                        using (AcquisitionDiagnostics.Measure("capture.append", "stage=" + direction))
                            AppendEnabledChannels(buffer, allChannelCount, activeChannels, channelBuffers);

                        if (liveAudio != null)
                        {
                            // Tee only this new ch1 block. No second SDK read and no accumulated-buffer copy.
                            var ch1 = activeChannels.First(c => c.Id == 1);
                            liveAudio.Append(buffer.Span.Slice(0, currentReadPointCountPerChannel), ch1.SensitivityMvPerUnit);
                            if (liveAudio.Error != null) LiveListeningStatus = "听音中断：" + liveAudio.Error;
                        }

                        // Safety checks keep their original cadence even when previews are disabled.
                        if (fixtureCheckTimer.Elapsed >= TimeSpan.FromMilliseconds(500))
                        {
                            await EnsureFixtureAtWorkAsync(cancellationToken);
                            fixtureCheckTimer.Restart();
                        }

                        if (RealTimeWaveformEnabled && renderTimer.Elapsed >= renderInterval)
                        {
                            using (AcquisitionDiagnostics.Measure("capture.preview", "stage=" + direction))
                            {
                                var previewArrays = channelBuffers.Select(b => b.ToArray()).ToList();
                                await Renderer.Render(new AcquisitionBlock(activeChannels, BuildRenderBuffer(previewArrays), SelectedSampleRate, true, direction));
                            }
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
                Task audioStop = liveAudio?.StopAsync();
                audioCancellation.Dispose();
                _liveAudio = null;
                SafeStopDevice();
                if (audioStop != null)
                {
                    await audioStop;
                    AddLog("实时听音停止：" + directionText + "，丢弃积压音频点数=" + liveAudio.DroppedSamples
                        + (liveAudio.Error == null ? "" : "，音频错误=" + liveAudio.Error));
                    LiveListeningStatus = liveAudio.Error == null ? "待采集（静音）" : "听音已停止：" + liveAudio.Error;
                }
            }

            string filePath = BuildFilePath(direction);
            var arrays = channelBuffers.Select(b => b.ToArray()).ToList();
            int channelOneIndex = activeChannels.FindIndex(channel => channel.Id == 1);
            CaptureQualityResult quality = EvaluateCaptureQuality(direction, arrays, SelectedSampleRate);
            using (AcquisitionDiagnostics.Measure("capture.save", "stage=" + direction))
                await FileWriter.WriteAsync(filePath, direction, BuildMotorIdentifier(), SelectedSampleRate, activeChannels, arrays, cancellationToken);
            await Renderer.Render(new AcquisitionBlock(activeChannels, BuildRenderBuffer(arrays), SelectedSampleRate, true, direction));
            AddLog(directionText + "数据已保存：" + filePath);
            if (quality.Passed)
                AddLog(directionText + "规则筛选通过：" + quality.MetricsText);
            else
                AddLog(directionText + "规则筛选未通过：" + quality.Message + "；" + quality.MetricsText);

            return new CaptureDirectionResult
            {
                FilePath = filePath,
                Quality = quality,
                ChannelOneData = channelOneIndex >= 0
                    ? arrays[channelOneIndex]
                    : Array.Empty<double>(),
                SampleRate = SelectedSampleRate
            };
        }

        private CaptureQualityResult EvaluateCaptureQuality(MotorDirection direction, IReadOnlyList<double[]> channelData, double sampleRate)
        {
            var result = new CaptureQualityResult
            {
                Direction = direction,
                Passed = true
            };

            if (channelData == null || channelData.Count == 0 || channelData[0] == null)
            {
                result.Passed = false;
                result.Message = "未采集：没有可用的 ch1 数据";
                result.DisplayReason = "无通道1数据";
                return result;
            }

            double[] values = channelData[0].Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).ToArray();
            result.PointCount = values.Length;
            int minPointCount = Math.Max(512, (int)Math.Round(Math.Max(1, sampleRate) * PreModelMinimumCaptureSeconds));
            if (values.Length < minPointCount)
            {
                result.Passed = false;
                result.Message = "未采集或样本太少：ch1有效点数 " + values.Length.ToString(CultureInfo.InvariantCulture)
                    + "，要求至少 " + minPointCount.ToString(CultureInfo.InvariantCulture);
                result.DisplayReason = "有效数据不足";
                return result;
            }

            double mean = values.Average();
            result.Mean = mean;
            double sumSquare = 0;
            double maxAbsCentered = 0;
            var absCentered = new double[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                double centered = values[i] - mean;
                double abs = Math.Abs(centered);
                absCentered[i] = abs;
                sumSquare += centered * centered;
                if (abs > maxAbsCentered)
                    maxAbsCentered = abs;
            }

            result.AcRms = Math.Sqrt(sumSquare / Math.Max(1, values.Length));
            result.AcPeak = maxAbsCentered;
            result.AcP95 = Percentile(absCentered, 0.95);

            if (Math.Abs(result.Mean) > PreModelDcMeanLimitG)
            {
                result.Passed = false;
                result.Message = "直流偏移过大：传感器尚未稳定或零点异常，DC=" + result.Mean.ToString("0.###", CultureInfo.InvariantCulture) + "g";
                result.DisplayReason = "传感器未回稳";
                return result;
            }

            if (result.AcRms < PreModelAcRmsMinimumG
                && result.AcP95 < PreModelAcP95MinimumG
                && result.AcPeak < PreModelAcPeakMinimumG)
            {
                result.Passed = false;
                result.Message = "未启动或未采集：去直流后的振动幅值过小";
                result.DisplayReason = "振动幅值过小";
                return result;
            }

            result.Message = "通过";
            result.DisplayReason = "通过";
            return result;
        }

        private static double Percentile(double[] values, double percentile)
        {
            if (values == null || values.Length == 0)
                return 0;

            Array.Sort(values);
            double position = Math.Max(0, Math.Min(1, percentile)) * (values.Length - 1);
            int lower = (int)Math.Floor(position);
            int upper = (int)Math.Ceiling(position);
            if (lower == upper)
                return values[lower];

            double weight = position - lower;
            return values[lower] * (1 - weight) + values[upper] * weight;
        }

        private async Task ReplayTdmsAsync(string tdmsPath, string displayName)
        {
            if (Started)
            {
                ReplayStatusText = "采集流程中请使用实时听音，历史回放请等待本轮结束";
                return;
            }
            if (string.IsNullOrWhiteSpace(tdmsPath) || !File.Exists(tdmsPath))
            {
                ReplayStatusText = "TDMS文件不存在";
                AddLog("数据回放失败：TDMS文件不存在。");
                return;
            }

            try
            {
                ReplayStatusText = "正在转换并回放：" + displayName;
                await _audioPlayback.PlayAsync(tdmsPath, PlaybackFullScaleG, CancellationToken.None);
                ReplayStatusText = "正在回放：" + displayName;
                AddLog("数据回放开始：" + tdmsPath);
            }
            catch (Exception ex)
            {
                ReplayStatusText = "回放失败：" + ex.Message;
                AddLog("数据回放失败：" + ex.Message);
            }
        }

        private async Task AnalyzeCapturedPairAsync(CaptureDirectionResult forwardCapture, CaptureDirectionResult reverseCapture, CancellationToken cancellationToken)
        {
            using var diagnosticTiming = AcquisitionDiagnostics.Measure("analysis.pair");
            ResetDetrResults();
            bool runDetr = false;
            string forwardTdms = forwardCapture.FilePath;
            string reverseTdms = reverseCapture.FilePath;
            InferenceBusy = true;
            InferenceProgress = 0;
            InferenceProgressText = "准备推理";
            SetAllInferenceResultsBusy();

            try
            {
                StatusMessage = "特征提取中";
                InferenceProgress = 5;
                InferenceProgressText = "检查模型与采集文件";
                AddLog("开始分析数据，正转：" + forwardTdms);
                AddLog("开始分析数据，反转：" + reverseTdms);

                // Only acquisition validity can skip models; acoustic heuristics are disabled.
                string ruleRejectMessage = BuildPreModelRejectMessage(
                    forwardCapture.Quality, reverseCapture.Quality, null, string.Empty);
                if (!string.IsNullOrWhiteSpace(ruleRejectMessage))
                {
                    ApplyPreModelRuleRejectedResult(
                        ruleRejectMessage, forwardCapture.Quality, reverseCapture.Quality, null, string.Empty);
                    DetrResultText = "等待生成";
                    DetrForwardText = "采集无效";
                    DetrReverseText = "采集无效";
                    _detrWorkbookStatus = "未执行";
                    InferenceProgressText = "保存采集质量判定";
                    StatusMessage = "采集质量未通过：NG";
                    InferenceProgress = 100;
                    AddLog("采集质量未通过，已跳过模型：" + ruleRejectMessage);
                    return;
                }
                runDetr = true;

                bool useCustomModel = !string.IsNullOrWhiteSpace(ActiveCustomModelPath) && File.Exists(ActiveCustomModelPath);
                string sixBandPackageDir = ResolveSixBandPackageDirectory();
                string modelKey = useCustomModel ? CustomTrainedModelKey : SixBandDefaultModelKey;
                string modelLogName = useCustomModel ? "自训练六段阈值模型脚本" : "六段时域增强模型脚本";
                string modelFile = useCustomModel ? ActiveCustomModelPath : null;
                EnsureToolExists(sixBandPackageDir, SixBandExecutableFileName, SixBandStrictScript);

                StatusMessage = "模型推理中";
                InferenceProgress = 55;
                InferenceProgressText = useCustomModel ? "异常指数检测" : "异常指数检测";
                InferenceRunResult primaryResult = await RunSixBandInferenceAsync(
                    sixBandPackageDir,
                    modelKey,
                    modelLogName,
                    forwardTdms,
                    reverseTdms,
                    cancellationToken,
                    modelFile);
                ApplyPrimaryInferenceResult(primaryResult);
                if (useCustomModel)
                {
                    CustomInferenceResultText = primaryResult.ResultText;
                    CustomInferenceScoreText = primaryResult.ScoreText;
                    CustomInferenceThresholdText = primaryResult.ThresholdText;
                }
                else
                {
                    CustomInferenceResultText = "未启用";
                    CustomInferenceScoreText = "--";
                    CustomInferenceThresholdText = "--";
                }
                InferenceProgress = 85;

                Top8FeatureImagePath = string.Empty;

                InferenceProgress = 92;
                InferenceProgressText = "准备突变异音检测";

                bool allSuccess = primaryResult.Success;
                StatusMessage = allSuccess ? "模型推理完成" : "模型推理完成，部分失败";
                InferenceProgress = 94;
                InferenceProgressText = "突变异音检测中";
                AddLog("当前六段模型推理完成：" + NgZeroMissInferenceResultText + "，分数 " + NgZeroMissInferenceScoreText + "，分段 " + NgZeroMissInferenceThresholdText);
                if (!primaryResult.Success)
                    AddLog("当前六段模型推理失败：" + primaryResult.Error);
            }
            catch (Exception ex)
            {
                SetAllInferenceResultsFailed();
                StatusMessage = "模型推理失败";
                InferenceProgressText = "推理失败：" + ex.Message;
                AddLog("模型推理失败：" + ex.Message);
            }
            finally
            {
                if (runDetr)
                {
                    await RunDetrPairAsync(forwardTdms, reverseTdms, cancellationToken);
                    InferenceProgress = 100;
                    bool detectionComplete = DetrResultText == "OK" || DetrResultText == "NG";
                    InferenceProgressText = !ImpactDetectionPolicy.Enabled ? "分析结束（突变异音已停用）"
                        : detectionComplete ? "检测完成" : "突变异音检测未完成，请查看日志";
                }
                if (!ImpactDetectionPolicy.Enabled) ResetDetrResults();
                SaveInferenceWorkbook(forwardTdms, reverseTdms);
                InferenceBusy = false;
            }
        }

        private void SaveInferenceWorkbook(string forwardTdms, string reverseTdms)
        {
            try
            {
                string resultWorkbookPath = Path.Combine(GetCaptureOutputFolder(forwardTdms), "推理结果.xlsx");
                string dataName = BuildPairDataName(forwardTdms, reverseTdms);
                bool ruleRejected = !string.IsNullOrWhiteSpace(_preModelRuleFullDetailText);
                string ruleResult = ruleRejected ? "NG" : "OK";
                bool modelSkipped = string.Equals(NgZeroMissInferenceScoreText, "规则拦截", StringComparison.OrdinalIgnoreCase);
                string modelResult = modelSkipped ? "未执行" : FormatSixBandResultForWorkbook(
                    NgZeroMissInferenceThresholdText, NgZeroMissInferenceResultText);
                string modelScore = modelSkipped ? string.Empty : NgZeroMissInferenceScoreText;
                XlsxResultWriter.AppendResult(
                    resultWorkbookPath,
                    dataName,
                    ExtractOriginalLabel(forwardTdms, reverseTdms),
                    MotorModel,
                    ProductionLine,
                    MotorSeries,
                    ruleResult,
                    modelResult,
                    modelScore,
                    _detrWorkbookStatus,
                    _lastDetrResponse?.ForwardResult ?? _detrWorkbookStatus,
                    _lastDetrResponse?.ReverseResult ?? _detrWorkbookStatus);
                _lastInferenceWorkbookPath = resultWorkbookPath;
                _lastInferenceDataName = dataName;
                ManualReviewStatusText = "可对最近一次推理结果进行人工复判";
                OnPropertyChanged(nameof(CanMarkManualReview));
                AddLog("推理结果已保存：" + resultWorkbookPath);
            }
            catch (Exception ex)
            {
                AddLog("推理结果表格保存失败：" + ex.Message);
            }
        }

        private static string BuildPreModelRejectMessage(
            CaptureQualityResult forwardQuality,
            CaptureQualityResult reverseQuality,
            TransientRuleEvaluation transientEvaluation,
            string transientRuleError)
        {
            var messages = new List<string>();
            foreach (CaptureQualityResult quality in new[] { forwardQuality, reverseQuality })
            {
                if (quality == null)
                    continue;

                if (!quality.Passed)
                    messages.Add(quality.DirectionText + "：" + quality.Message + "（" + quality.MetricsText + "）");
            }

            if (!string.IsNullOrWhiteSpace(transientRuleError))
                messages.Add("异音前置规则执行失败：" + transientRuleError);
            else if (transientEvaluation != null && transientEvaluation.IsNg)
                messages.Add("异音前置规则：" + transientEvaluation.DetailText);

            return string.Join("；", messages);
        }

        private static string BuildPreModelRejectDisplayText(
            CaptureQualityResult forwardQuality,
            CaptureQualityResult reverseQuality,
            TransientRuleEvaluation transientEvaluation,
            string transientRuleError)
        {
            var lines = new List<string>();
            string[] qualityParts = new[] { forwardQuality, reverseQuality }
                .Where(quality => quality != null && !quality.Passed)
                .Select(quality => quality.DirectionText + " · "
                    + (string.IsNullOrWhiteSpace(quality.DisplayReason) ? "采集异常" : quality.DisplayReason))
                .ToArray();
            if (qualityParts.Length > 0)
                lines.Add("采集质量：" + string.Join("；", qualityParts));

            if (!string.IsNullOrWhiteSpace(transientRuleError))
            {
                lines.Add("异音规则：执行异常");
            }
            else if (transientEvaluation != null && transientEvaluation.IsNg)
            {
                lines.AddRange(transientEvaluation.DisplaySummaryText.Split(
                    new[] { "\r\n", "\n" },
                    StringSplitOptions.RemoveEmptyEntries));
            }

            return lines.Count == 0
                ? "规则筛选未通过"
                : string.Join(Environment.NewLine, lines);
        }

        private void ApplyPreModelRuleRejectedResult(
            string message,
            CaptureQualityResult forwardQuality,
            CaptureQualityResult reverseQuality,
            TransientRuleEvaluation transientEvaluation,
            string transientRuleError)
        {
            string shortMessage = string.IsNullOrWhiteSpace(message) ? "规则筛选未通过" : message;
            _preModelRuleFullDetailText = shortMessage;
            NgZeroMissInferenceResultText = "NG";
            NgZeroMissInferenceScoreText = "规则拦截";
            NgZeroMissInferenceThresholdText = BuildPreModelRejectDisplayText(
                forwardQuality,
                reverseQuality,
                transientEvaluation,
                transientRuleError);
            BalancedBestInferenceResultText = "--";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            CustomInferenceResultText = string.IsNullOrWhiteSpace(ActiveCustomModelPath) ? "未启用" : "规则跳过";
            CustomInferenceScoreText = "--";
            CustomInferenceThresholdText = "--";
            Top8FeatureImagePath = string.Empty;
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
                ToolCommand tool = ResolveToolCommand(packageDir, Top8FeatureBoxplotExecutable, Top8FeatureBoxplotScript);
                StatusMessage = "生成Top8特征图中";
                AddLog("开始生成Top8特征箱线图。");

                string arguments = tool.ArgumentPrefix
                    + " " + Quote(forwardTdms)
                    + " " + Quote(reverseTdms)
                    + " --output-dir " + Quote(SaveFolder)
                    + " --default-sample-rate " + SelectedSampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture);

                DateTime startedAtUtc = DateTime.UtcNow.AddSeconds(-1);
                string output = await RunToolProcessAsync(packageDir, tool, arguments, cancellationToken, "Top8特征图工具");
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

        private async Task GenerateNormalizedSpectrogramPairAsync(string forwardTdms, string reverseTdms, CancellationToken cancellationToken)
        {
            NormalizedSpectrogramInferenceResultText = "生成中";
            NormalizedSpectrogramForwardResultText = "生成中";
            NormalizedSpectrogramReverseResultText = "生成中";
            NormalizedSpectrogramForwardImagePath = string.Empty;
            NormalizedSpectrogramReverseImagePath = string.Empty;

            try
            {
                string packageDir = ResolveNormalizedSpectrogramPackageDirectory();
                EnsureToolExists(packageDir, NormalizedSpectrogramServiceExecutableFileName, NormalizedSpectrogramServiceScriptFileName);

                StatusMessage = "固定矩阵归一化时频图生成中";
                AddLog("开始生成001 OK固定矩阵归一化时频图，正转：" + forwardTdms);
                NormalizedSpectrogramRunResult forward = await GenerateNormalizedSpectrogramOneAsync(packageDir, forwardTdms, MotorDirection.Forward, cancellationToken);

                AddLog("开始生成001 OK固定矩阵归一化时频图，反转：" + reverseTdms);
                NormalizedSpectrogramRunResult reverse = await GenerateNormalizedSpectrogramOneAsync(packageDir, reverseTdms, MotorDirection.Reverse, cancellationToken);

                NormalizedSpectrogramForwardResultText = forward.ResultText;
                NormalizedSpectrogramReverseResultText = reverse.ResultText;
                NormalizedSpectrogramForwardImagePath = forward.ImagePath;
                NormalizedSpectrogramReverseImagePath = reverse.ImagePath;

                if (!forward.Success || !reverse.Success)
                {
                    NormalizedSpectrogramInferenceResultText = forward.Success || reverse.Success ? "部分失败" : "生成失败";
                    if (!forward.Success)
                        AddLog("正转固定矩阵归一化时频图生成失败：" + forward.Error);
                    if (!reverse.Success)
                        AddLog("反转固定矩阵归一化时频图生成失败：" + reverse.Error);
                    return;
                }

                NormalizedSpectrogramInferenceResultText = "已生成";
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                NormalizedSpectrogramInferenceResultText = "生成失败";
                if (string.IsNullOrWhiteSpace(NormalizedSpectrogramForwardImagePath))
                    NormalizedSpectrogramForwardResultText = "生成失败";
                if (string.IsNullOrWhiteSpace(NormalizedSpectrogramReverseImagePath))
                    NormalizedSpectrogramReverseResultText = "生成失败";
                AddLog("001 OK固定矩阵归一化时频图生成失败：" + ex.Message);
            }
        }

        private async Task<NormalizedSpectrogramRunResult> GenerateNormalizedSpectrogramOneAsync(string packageDir, string tdmsPath, MotorDirection direction, CancellationToken cancellationToken)
        {
            var result = new NormalizedSpectrogramRunResult { Direction = direction };

            try
            {
                string outputDir = Path.Combine(GetCaptureOutputFolder(tdmsPath), "Normalized_TimeFrequency");
                string output = await RunNormalizedSpectrogramServiceAsync(packageDir, tdmsPath, outputDir, cancellationToken);
                string error = ParseJsonString(output, "error");
                if (!string.IsNullOrWhiteSpace(error))
                    throw new InvalidOperationException(error);

                result.ResultText = ParseJsonString(output, "result");
                if (string.IsNullOrWhiteSpace(result.ResultText))
                    result.ResultText = "已生成";

                result.ImagePath = ParseJsonString(output, "image_png");
                if (string.IsNullOrWhiteSpace(result.ImagePath) || !File.Exists(result.ImagePath))
                    result.ImagePath = FindLatestNormalizedSpectrogramImage(outputDir, tdmsPath);

                if (string.IsNullOrWhiteSpace(result.ImagePath) || !File.Exists(result.ImagePath))
                    throw new InvalidOperationException("脚本已执行，但没有找到生成的时频图PNG。");

                result.Success = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.ResultText = "生成失败";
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
                StandardOutputEncoding = ToolProcessEncoding,
                StandardErrorEncoding = ToolProcessEncoding
            };
            ConfigureToolProcessEncoding(psi);
            AddNativeSearchPath(psi, workingDirectory);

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

        private Task<string> RunToolProcessAsync(string workingDirectory, ToolCommand tool, string arguments, CancellationToken cancellationToken, string logPrefix)
        {
            return tool.IsPythonScript
                ? RunPythonProcessAsync(workingDirectory, arguments, cancellationToken, logPrefix)
                : RunExternalProcessAsync(tool.FileName, arguments, workingDirectory, cancellationToken, logPrefix);
        }

        private async Task<string> RunExternalProcessAsync(string fileName, string arguments, string workingDirectory, CancellationToken cancellationToken, string logPrefix)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = ToolProcessEncoding,
                StandardErrorEncoding = ToolProcessEncoding
            };
            ConfigureToolProcessEncoding(psi);
            AddNativeSearchPath(psi, workingDirectory);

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
                    throw new InvalidOperationException("外部工具执行失败，退出码 " + process.ExitCode + "。" + Environment.NewLine + outputBuilder);

                return outputBuilder.ToString();
            }
        }

        private static ToolCommand ResolveToolCommand(string packageDir, string executableFileName, string scriptFileName)
        {
            ToolCommand native = ResolveNativeTool(packageDir, scriptFileName);
            if (native != null)
                return native;
            string executablePath = Path.Combine(packageDir, executableFileName);
            if (File.Exists(executablePath))
                return new ToolCommand(executablePath, string.Empty, false);

            string scriptPath = Path.Combine(packageDir, scriptFileName);
            if (File.Exists(scriptPath))
                return new ToolCommand("python", "-u " + Quote(scriptPath), true);

            string bytecodePath = Path.ChangeExtension(scriptPath, ".pyc");
            if (File.Exists(bytecodePath))
                return new ToolCommand("python", "-u " + Quote(bytecodePath), true);

            throw new FileNotFoundException("未找到可执行工具或脚本", executablePath + " / " + scriptPath);
        }

        private static void EnsureToolExists(string packageDir, string executableFileName, string scriptFileName)
        {
            ResolveToolCommand(packageDir, executableFileName, scriptFileName);
        }

        private static ToolCommand ResolveNativeTool(string directory, string fileName)
        {
            if (!Directory.Exists(directory)) return null;
            string command;
            switch (Path.GetFileNameWithoutExtension(fileName))
            {
                case "infer_tdms_ch1_pair_six_band": command = "infer"; break;
                case "six_band_infer_service": command = "serve"; break;
                case "train_tdms_ch1_pair_svm": command = "train"; break;
                case "verify_tdms_ch1_model": command = "verify"; break;
                default: return null;
            }
            string module = Directory.GetFiles(directory, "index_runtime*.pyd").Length == 1
                ? "index_runtime" : Directory.GetFiles(directory, "training_runtime*.pyd").Length == 1 ? "training_runtime" : null;
            if (module == null || (module == "training_runtime" && command == "serve")
                || (module == "index_runtime" && command != "serve" && command != "infer")) return null;
            return new ToolCommand("python", "-u -c " + Quote("import " + module + "; raise SystemExit(" + module + ".run('" + command + "'))"), true);
        }

        private static void AddNativeSearchPath(ProcessStartInfo psi, string workingDirectory)
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            var parts = new[]
            {
                baseDirectory,
                AppContext.BaseDirectory,
                workingDirectory,
                Path.Combine(baseDirectory, "MotionSdk")
            }
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            string existing = psi.EnvironmentVariables["PATH"] ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            psi.EnvironmentVariables["PATH"] = string.Join(Path.PathSeparator.ToString(), parts) + Path.PathSeparator + existing;
        }

        private static Encoding CreateToolProcessEncoding()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding("GB18030");
            }
            catch
            {
                return Encoding.UTF8;
            }
        }

        private static void ConfigureToolProcessEncoding(ProcessStartInfo psi)
        {
            psi.StandardOutputEncoding = ToolProcessEncoding;
            psi.StandardErrorEncoding = ToolProcessEncoding;
            psi.EnvironmentVariables["PYTHONUTF8"] = "0";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = ToolProcessEncoding.WebName;
        }

        private void AppendPythonOutputLog(string output, StringBuilder outputBuilder, string logPrefix)
        {
            if (string.IsNullOrWhiteSpace(output))
                return;

            string cleanedOutput = RepairUtf8DecodedAsGb18030(output);
            outputBuilder.AppendLine(cleanedOutput);
            foreach (string line in cleanedOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string cleanedLine = line.Trim();
                if (ShouldSuppressToolLogLine(cleanedLine))
                    continue;

                AddLog(logPrefix + "：" + cleanedLine);
            }
        }

        private static bool ShouldSuppressToolLogLine(string line)
        {
            return line.IndexOf("InconsistentVersionWarning", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("model_persistence.html#security-maintainability-limitations", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string RepairUtf8DecodedAsGb18030(string text)
        {
            if (string.IsNullOrEmpty(text) || !LooksLikeUtf8Mojibake(text))
                return text;

            try
            {
                string repaired = Encoding.UTF8.GetString(ToolProcessEncoding.GetBytes(text));
                return CountMojibakeMarkers(repaired) < CountMojibakeMarkers(text) ? repaired : text;
            }
            catch
            {
                return text;
            }
        }

        private static bool LooksLikeUtf8Mojibake(string text)
        {
            return CountMojibakeMarkers(text) >= 3;
        }

        private static int CountMojibakeMarkers(string text)
        {
            int count = 0;
            foreach (char ch in text)
            {
                if (ch == '\uFFFD' || ch == '锛' || ch == '妯' || ch == '鐗' || ch == '鎺'
                    || ch == '杞' || ch == '涓' || ch == '姝' || ch == '鍙' || ch == '绠')
                {
                    count++;
                }
            }

            return count;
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

        private static string FindLatestNormalizedSpectrogramImage(string outputDir, string tdmsPath)
        {
            if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir))
                return string.Empty;

            string stem = Path.GetFileNameWithoutExtension(tdmsPath) ?? string.Empty;
            string caseDir = Path.Combine(outputDir, SanitizeFileName(stem));
            if (!Directory.Exists(caseDir))
                caseDir = outputDir;

            return Directory.GetFiles(caseDir, "*_ch1_001OK50_matrix_ratio_jet.png", SearchOption.AllDirectories)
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

        private async Task<InferenceRunResult> RunSixBandInferenceAsync(
            string packageDir,
            string modelKey,
            string logPrefix,
            string forwardTdms,
            string reverseTdms,
            CancellationToken cancellationToken,
            string modelFile = null)
        {
            var runResult = new InferenceRunResult { ScriptFileName = modelKey };

            try
            {
                try
                {
                    InferenceRunResult serviceResult = await RunSixBandInferenceServiceAsync(
                        packageDir,
                        modelKey,
                        forwardTdms,
                        reverseTdms,
                        cancellationToken,
                        modelFile);
                    if (serviceResult.Success)
                        return serviceResult;

                    AddLog("六段时域增强模型常驻服务未返回有效结果，回退到单次推理：" + serviceResult.Error);
                }
                catch (Exception serviceEx)
                {
                    AddLog("六段时域增强模型常驻服务调用失败，回退到单次推理：" + serviceEx.Message);
                }

                ToolCommand tool = ResolveToolCommand(packageDir, SixBandExecutableFileName, SixBandStrictScript);
                string arguments = tool.ArgumentPrefix
                    + " " + Quote(forwardTdms)
                    + " " + Quote(reverseTdms)
                    + " --default-sample-rate " + GetInferenceDefaultSampleRate().ToString(CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(modelFile))
                    arguments += " --model " + Quote(modelFile);

                string output = await RunToolProcessAsync(packageDir, tool, arguments, cancellationToken, logPrefix);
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
                if (string.IsNullOrWhiteSpace(score))
                    score = ParseSixBandScoreFallback(output);
                if (string.IsNullOrWhiteSpace(band))
                    band = ParseSixBandBandFallback(output);
                result = ExtractOkNgText(result);
                if (string.IsNullOrWhiteSpace(result))
                    result = InferSixBandTargetFromBand(band);
                if (string.IsNullOrWhiteSpace(result))
                    result = ParseSixBandResultFallback(output);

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

        private static string ParseSixBandScoreFallback(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            string value = ParseFirstNumberAfter(output, "SVM");
            if (!string.IsNullOrWhiteSpace(value))
                return value;

            value = ParseFirstNumberAfter(output, "score");
            return value;
        }

        private double GetInferenceDefaultSampleRate()
        {
            return SelectedSampleRate > 0 ? SelectedSampleRate : 51200;
        }

        private static string ParseSixBandBandFallback(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                if (line.IndexOf(".tdms", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                Match match = Regex.Match(line, @"\b\d+\s*[_\-：:].*\b(?:OK|NG)\b", RegexOptions.IgnoreCase);
                if (match.Success)
                    return match.Value.Trim();
            }

            return string.Empty;
        }

        private static string ParseSixBandResultFallback(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                if (line.IndexOf(".tdms", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (line.IndexOf("OK_", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("NG_", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                Match match = Regex.Match(line, @"\b(OK|NG)\b", RegexOptions.IgnoreCase);
                if (match.Success)
                    return match.Groups[1].Value.ToUpperInvariant();
            }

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

        private async Task<InferenceRunResult> RunSixBandInferenceServiceAsync(
            string packageDir,
            string modelKey,
            string forwardTdms,
            string reverseTdms,
            CancellationToken cancellationToken,
            string modelFile = null)
        {
            await _sixBandLock.WaitAsync(cancellationToken);
            try
            {
                Process process = await EnsureSixBandProcessAsync(packageDir, cancellationToken);
                string request = "{"
                    + "\"forward_tdms\":\"" + JsonEscape(forwardTdms) + "\","
                    + "\"reverse_tdms\":\"" + JsonEscape(reverseTdms) + "\","
                    + "\"default_sample_rate\":" + GetInferenceDefaultSampleRate().ToString(CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(modelFile))
                    request += ",\"model_file\":\"" + JsonEscape(modelFile) + "\"";
                request += "}";

                await process.StandardInput.WriteLineAsync(request);
                await process.StandardInput.FlushAsync();

                string response = await ReadInferenceResponseAsync(process, cancellationToken);
                if (string.IsNullOrWhiteSpace(response))
                {
                    ResetSixBandProcess();
                    throw new InvalidOperationException("六段时域增强模型常驻服务未返回结果。");
                }

                if (response.IndexOf("\"ok\": false", StringComparison.OrdinalIgnoreCase) >= 0
                    || response.IndexOf("\"ok\":false", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return new InferenceRunResult
                    {
                        ScriptFileName = modelKey,
                        ResultText = "分析失败",
                        Error = ParseJsonString(response, "error")
                    };
                }

                string result = ExtractOkNgText(ParseJsonString(response, "result"));
                string score = ParseJsonNumber(response, "score");
                string band = ParseJsonString(response, "band");
                if (string.IsNullOrWhiteSpace(result))
                    result = InferSixBandTargetFromBand(band);

                return new InferenceRunResult
                {
                    ScriptFileName = modelKey,
                    ResultText = string.IsNullOrWhiteSpace(result) ? "未知" : result,
                    ScoreText = string.IsNullOrWhiteSpace(score) ? "--" : score,
                    ThresholdText = string.IsNullOrWhiteSpace(band) ? "六段阈值" : band,
                    Success = !string.IsNullOrWhiteSpace(result)
                };
            }
            finally
            {
                _sixBandLock.Release();
            }
        }

        private async Task<string> RunNormalizedSpectrogramServiceAsync(string packageDir, string tdmsPath, string outputDir, CancellationToken cancellationToken)
        {
            await _normalizedSpectrogramLock.WaitAsync(cancellationToken);
            try
            {
                Process process = await EnsureNormalizedSpectrogramProcessAsync(packageDir, cancellationToken);
                string request = "{"
                    + "\"tdms_path\":\"" + JsonEscape(tdmsPath) + "\","
                    + "\"output_dir\":\"" + JsonEscape(outputDir) + "\""
                    + "}";

                await process.StandardInput.WriteLineAsync(request);
                await process.StandardInput.FlushAsync();

                string response = await ReadInferenceResponseAsync(process, cancellationToken);
                if (string.IsNullOrWhiteSpace(response))
                {
                    ResetNormalizedSpectrogramProcess();
                    throw new InvalidOperationException("固定矩阵归一化时频图服务未返回结果。");
                }

                return response;
            }
            finally
            {
                _normalizedSpectrogramLock.Release();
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

            ToolCommand serviceTool = ResolveToolCommand(packageDir, "infer_service.exe", "infer_service.py");

            var psi = new ProcessStartInfo
            {
                FileName = serviceTool.FileName,
                Arguments = serviceTool.ArgumentPrefix,
                WorkingDirectory = packageDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = ToolProcessEncoding,
                StandardErrorEncoding = ToolProcessEncoding
            };
            ConfigureToolProcessEncoding(psi);
            AddNativeSearchPath(psi, packageDir);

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

        private async Task<Process> EnsureSixBandProcessAsync(string packageDir, CancellationToken cancellationToken)
        {
            if (_sixBandProcess != null && !_sixBandProcess.HasExited && string.Equals(_sixBandProcessPackageDir, packageDir, StringComparison.OrdinalIgnoreCase))
                return _sixBandProcess;

            ResetSixBandProcess();

            ToolCommand serviceTool = ResolveToolCommand(packageDir, SixBandServiceExecutableFileName, SixBandServiceScriptFileName);

            var psi = new ProcessStartInfo
            {
                FileName = serviceTool.FileName,
                Arguments = serviceTool.ArgumentPrefix,
                WorkingDirectory = packageDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = ToolProcessEncoding,
                StandardErrorEncoding = ToolProcessEncoding
            };
            ConfigureToolProcessEncoding(psi);
            AddNativeSearchPath(psi, packageDir);

            var process = new Process { StartInfo = psi };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    AddLog("六段时域增强模型服务：" + e.Data);
            };

            process.Start();
            AcquisitionDiagnostics.TrackProcess(process, "anomaly-model");
            process.BeginErrorReadLine();

            string ready = await Task.Run(() => process.StandardOutput.ReadLine(), cancellationToken);
            if (string.IsNullOrWhiteSpace(ready) || ready.IndexOf("\"ready\"", StringComparison.OrdinalIgnoreCase) < 0)
            {
                process.Kill();
                throw new InvalidOperationException("六段时域增强模型常驻服务启动失败：" + ready);
            }

            _sixBandProcess = process;
            _sixBandProcessPackageDir = packageDir;
            AddLog("异常指数模型预热完毕。");
            return process;
        }
        private async Task<Process> EnsureNormalizedSpectrogramProcessAsync(string packageDir, CancellationToken cancellationToken)
        {
            if (_normalizedSpectrogramProcess != null && !_normalizedSpectrogramProcess.HasExited && string.Equals(_normalizedSpectrogramProcessPackageDir, packageDir, StringComparison.OrdinalIgnoreCase))
                return _normalizedSpectrogramProcess;

            ResetNormalizedSpectrogramProcess();

            ToolCommand serviceTool = ResolveToolCommand(packageDir, NormalizedSpectrogramServiceExecutableFileName, NormalizedSpectrogramServiceScriptFileName);

            var psi = new ProcessStartInfo
            {
                FileName = serviceTool.FileName,
                Arguments = serviceTool.ArgumentPrefix,
                WorkingDirectory = packageDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = ToolProcessEncoding,
                StandardErrorEncoding = ToolProcessEncoding
            };
            ConfigureToolProcessEncoding(psi);
            AddNativeSearchPath(psi, packageDir);

            var process = new Process { StartInfo = psi };
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    AddLog("固定矩阵归一化时频图服务：" + e.Data);
            };

            process.Start();
            process.BeginErrorReadLine();

            string ready = await Task.Run(() => process.StandardOutput.ReadLine(), cancellationToken);
            if (string.IsNullOrWhiteSpace(ready) || ready.IndexOf("\"ready\"", StringComparison.OrdinalIgnoreCase) < 0)
            {
                process.Kill();
                throw new InvalidOperationException("固定矩阵归一化时频图服务启动失败：" + ready);
            }

            _normalizedSpectrogramProcess = process;
            _normalizedSpectrogramProcessPackageDir = packageDir;
            AddLog("固定矩阵归一化时频图服务已启动，001 OK×50基准矩阵已预加载。");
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

        private void ResetSixBandProcess()
        {
            try
            {
                if (_sixBandProcess != null && !_sixBandProcess.HasExited)
                {
                    try
                    {
                        _sixBandProcess.StandardInput.WriteLine("{\"command\":\"quit\"}");
                        _sixBandProcess.StandardInput.Flush();
                    }
                    catch
                    {
                    }

                    if (!_sixBandProcess.WaitForExit(500))
                        _sixBandProcess.Kill();
                }
            }
            catch
            {
            }
            finally
            {
                _sixBandProcess?.Dispose();
                _sixBandProcess = null;
                _sixBandProcessPackageDir = null;
            }
        }

        private void ResetNormalizedSpectrogramProcess()
        {
            try
            {
                if (_normalizedSpectrogramProcess != null && !_normalizedSpectrogramProcess.HasExited)
                {
                    try
                    {
                        _normalizedSpectrogramProcess.StandardInput.WriteLine("{\"command\":\"quit\"}");
                        _normalizedSpectrogramProcess.StandardInput.Flush();
                    }
                    catch
                    {
                    }

                    if (!_normalizedSpectrogramProcess.WaitForExit(500))
                        _normalizedSpectrogramProcess.Kill();
                }
            }
            catch
            {
            }
            finally
            {
                _normalizedSpectrogramProcess?.Dispose();
                _normalizedSpectrogramProcess = null;
                _normalizedSpectrogramProcessPackageDir = null;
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
                new[] { Top8FeatureBoxplotExecutable, Top8FeatureBoxplotScript },
                "未找到箱线图推理包目录，请确认 63_TDMS_ch1_OK_NG_便携推理包 或 InferencePackage 在程序目录附近。",
                "InferencePackage");
        }

        private string ResolveNormalizedSpectrogramPackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { NormalizedSpectrogramPackageDirectoryName },
                new[] { NormalizedSpectrogramServiceExecutableFileName, NormalizedSpectrogramServiceScriptFileName },
                "未找到001 OK固定矩阵归一化时频图工具，请确认 87_TDMS_ch1_001OK矩阵归一化时频图 或 NormalizedSpectrogramPackage 在程序目录附近。",
                "NormalizedSpectrogramPackage");
        }

        private string ResolveSixBandPackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { SixBandTimeDomainPackageDirectoryName, "84_TDMS_ch1_正反转六段阈值_便携推理包_V5_时域增强", "84_TDMS_ch1_正反转六段阈值_便携推理包_V4", "84_TDMS_ch1_正反转六段阈值_便携推理包" },
                new[] { SixBandExecutableFileName, SixBandStrictScript },
                "未找到六段时域增强模型推理包目录，请确认 " + SixBandTimeDomainPackageDirectoryName + " 在程序目录附近。");
        }

        private string ResolveTrainingPackageDirectory()
        {
            return ResolveInferencePackageDirectory(
                new[] { TrainingPackageDirectoryName },
                new[] { TrainingExecutableFileName, TrainingScriptFileName },
                "缺少模型训练组件，请完整复制本版本目录。",
                "TrainingRuntime", "TrainingPipeline");
        }

        private static string ResolveInferencePackageDirectory(string[] packageDirectoryNames, string requiredFileName, string errorMessage, params string[] aliasDirectoryNames)
        {
            return ResolveInferencePackageDirectory(packageDirectoryNames, new[] { requiredFileName }, errorMessage, aliasDirectoryNames);
        }

        private static string ResolveInferencePackageDirectory(string[] packageDirectoryNames, string[] requiredFileNames, string errorMessage, params string[] aliasDirectoryNames)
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

            string found = candidates.FirstOrDefault(d => requiredFileNames.Any(fileName => ToolFileExists(d, fileName)));
            if (found == null)
                throw new DirectoryNotFoundException(errorMessage);

            return found;
        }

        private static bool ToolFileExists(string directory, string fileName)
        {
            if (ResolveNativeTool(directory, fileName) != null)
                return true;
            string path = Path.Combine(directory, fileName);
            if (File.Exists(path))
                return true;

            if (string.Equals(Path.GetExtension(path), ".py", StringComparison.OrdinalIgnoreCase))
                return File.Exists(Path.ChangeExtension(path, ".pyc"));

            return false;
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

        private void ApplyPrimaryInferenceResult(InferenceRunResult result)
        {
            NgZeroMissInferenceResultText = result.ResultText;
            NgZeroMissInferenceScoreText = result.ScoreText;
            NgZeroMissInferenceThresholdText = result.ThresholdText;
            BalancedBestInferenceResultText = "--";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
        }

        private void SetAllInferenceResultsBusy()
        {
            _transientRuleFullDetailText = string.Empty;
            _preModelRuleFullDetailText = string.Empty;
            TransientRuleResultText = "分析中";
            TransientRuleDetailText = "正在计算通道1突变与周期特征";
            TransientRuleImagePath = string.Empty;
            NgZeroMissInferenceResultText = "分析中";
            NgZeroMissInferenceScoreText = "--";
            NgZeroMissInferenceThresholdText = "--";
            BalancedBestInferenceResultText = "分析中";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            CustomInferenceResultText = string.IsNullOrWhiteSpace(ActiveCustomModelPath) ? "未启用" : "分析中";
            CustomInferenceScoreText = "--";
            CustomInferenceThresholdText = "--";
            NormalizedSpectrogramInferenceResultText = "生成中";
            NormalizedSpectrogramForwardResultText = "等待生成";
            NormalizedSpectrogramReverseResultText = "等待生成";
            NormalizedSpectrogramForwardImagePath = string.Empty;
            NormalizedSpectrogramReverseImagePath = string.Empty;
        }

        private void SetAllInferenceResultsFailed()
        {
            NgZeroMissInferenceResultText = "分析失败";
            NgZeroMissInferenceScoreText = "--";
            NgZeroMissInferenceThresholdText = "--";
            BalancedBestInferenceResultText = "分析失败";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            CustomInferenceResultText = "分析失败";
            CustomInferenceScoreText = "--";
            CustomInferenceThresholdText = "--";
            if (string.IsNullOrWhiteSpace(NormalizedSpectrogramForwardImagePath)
                && string.IsNullOrWhiteSpace(NormalizedSpectrogramReverseImagePath))
            {
                NormalizedSpectrogramInferenceResultText = "生成失败";
                NormalizedSpectrogramForwardResultText = "生成失败";
                NormalizedSpectrogramReverseResultText = "生成失败";
            }
        }

        private void ResetInferenceResult()
        {
            _lastInferenceWorkbookPath = string.Empty;
            _lastInferenceDataName = string.Empty;
            _transientRuleFullDetailText = string.Empty;
            _preModelRuleFullDetailText = string.Empty;
            NgZeroMissInferenceResultText = "--";
            NgZeroMissInferenceScoreText = "--";
            NgZeroMissInferenceThresholdText = "--";
            BalancedBestInferenceResultText = "--";
            BalancedBestInferenceScoreText = "--";
            BalancedBestInferenceThresholdText = "--";
            CustomInferenceResultText = "--";
            CustomInferenceScoreText = "--";
            CustomInferenceThresholdText = "--";
            Top8FeatureImagePath = string.Empty;
            TransientRuleResultText = "--";
            TransientRuleDetailText = "等待正反转采集完成";
            TransientRuleImagePath = string.Empty;
            NormalizedSpectrogramInferenceResultText = "等待生成";
            NormalizedSpectrogramForwardResultText = "--";
            NormalizedSpectrogramReverseResultText = "--";
            NormalizedSpectrogramForwardImagePath = string.Empty;
            NormalizedSpectrogramReverseImagePath = string.Empty;
            InferenceProgress = 0;
            InferenceProgressText = "等待推理";
            ManualReviewStatusText = "等待推理结果";
            InferenceBusy = false;
            OnPropertyChanged(nameof(CanMarkManualReview));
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
            string safeName = SanitizeFileName(BuildMotorIdentifier());
            string label = SanitizeFileName(BuildFileLabel());
            string timestamp = string.IsNullOrWhiteSpace(_currentCaptureTimestamp) ? DateTime.Now.ToString("yyyyMMdd_HHmmss") : _currentCaptureTimestamp;
            return Path.Combine(GetCurrentCaptureFolder(), label + "_" + safeName + "_" + timestamp + "_" + suffix + ".tdms");
        }

        private string GetCurrentCaptureFolder()
        {
            if (!string.IsNullOrWhiteSpace(_currentCaptureFolder))
                return _currentCaptureFolder;

            return GetDatedSaveFolder();
        }

        private string GetDatedSaveFolder()
        {
            string root = string.IsNullOrWhiteSpace(SaveFolder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData")
                : SaveFolder;
            return Path.Combine(root, DateTime.Now.ToString("yyyy_MM_dd", CultureInfo.InvariantCulture));
        }

        private string GetCaptureOutputFolder(string tdmsPath)
        {
            string directory = Path.GetDirectoryName(tdmsPath ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(directory))
                return directory;

            return GetCurrentCaptureFolder();
        }
        private string BuildPairDataName(string forwardTdms, string reverseTdms)
        {
            string safeName = SanitizeFileName(BuildMotorIdentifier());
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

        private static string ExtractOriginalLabel(string forwardTdms, string reverseTdms)
        {
            string forwardLabel = ExtractOriginalLabelFromFileName(forwardTdms);
            string reverseLabel = ExtractOriginalLabelFromFileName(reverseTdms);
            if (!string.IsNullOrWhiteSpace(forwardLabel) && string.Equals(forwardLabel, reverseLabel, StringComparison.OrdinalIgnoreCase))
                return forwardLabel;

            if (!string.IsNullOrWhiteSpace(forwardLabel))
                return forwardLabel;

            return reverseLabel;
        }

        private static string ExtractOriginalLabelFromFileName(string filePath)
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
            Match unclearMatch = Regex.Match(fileName, @"^(模糊不清|模糊)(?:_|-|$)", RegexOptions.IgnoreCase);
            if (!unclearMatch.Success)
                unclearMatch = Regex.Match(fileName, @"(^|[_\-\s])(模糊不清|模糊)([_\-\s]|$)", RegexOptions.IgnoreCase);
            if (unclearMatch.Success)
                return "模糊不清";

            Match match = Regex.Match(fileName, @"^(?:[1-6]_)?(?:高置信|弱倾向|倾向)?(OK|NG)(?:_|-|$)", RegexOptions.IgnoreCase);
            if (!match.Success)
                match = Regex.Match(fileName, @"(^|[_\-\s])(OK|NG)([_\-\s]|$)", RegexOptions.IgnoreCase);
            if (match.Success && match.Groups.Count > 2)
                return match.Groups[2].Value.ToUpperInvariant();
            return match.Success ? match.Groups[1].Value.ToUpperInvariant() : string.Empty;
        }

        private string BuildFileLabel()
        {
            return string.Equals(FileLabelStatus, "NG", StringComparison.OrdinalIgnoreCase) ? "NG" : "OK";
        }

        private static string NormalizeFileLabelConfidence(string value)
        {
            string confidence = (value ?? string.Empty).Trim();
            if (confidence == "倾向" || confidence == "弱倾向" || confidence == "高置信")
                return confidence;

            return "高置信";
        }

        private string BuildMotorIdentifier()
        {
            string[] parts =
            {
                MotorModel,
                MotorSeries,
                ProductionLine
            };
            string value = string.Join("_", parts
                .Select(part => SanitizeFileName((part ?? string.Empty).Trim()))
                .Where(part => !string.IsNullOrWhiteSpace(part)));

            return string.IsNullOrWhiteSpace(value) ? "Motor" : value;
        }

        private static string ExtractFileTimestamp(string filePath)
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            MatchCollection matches = Regex.Matches(fileName ?? string.Empty, @"\d{8}_\d{6}");
            return matches.Count > 0 ? matches[matches.Count - 1].Value : string.Empty;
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

        private static string GetAvailableDirectoryPath(string rootDirectory, string directoryName)
        {
            Directory.CreateDirectory(rootDirectory);
            string candidate = Path.Combine(rootDirectory, directoryName);
            int index = 2;
            while (Directory.Exists(candidate))
            {
                candidate = Path.Combine(rootDirectory, directoryName + "_" + index.ToString(CultureInfo.InvariantCulture));
                index++;
            }

            return candidate;
        }

        private void ApplyGeneralSettings(AcquisitionSettings settings)
        {
            string migratedMotorModel = string.IsNullOrWhiteSpace(settings.MotorModel)
                ? (string.IsNullOrWhiteSpace(settings.MotorName) ? "Motor001" : settings.MotorName)
                : settings.MotorModel;
            MotorModelOptions = CreateOptionCollection(settings.MotorModelOptions, migratedMotorModel, "Motor001");
            MotorSeriesOptions = CreateOptionCollection(settings.MotorSeriesOptions, settings.MotorSeries, "默认系列");
            ProductionLineOptions = CreateOptionCollection(settings.ProductionLineOptions, settings.ProductionLine, "默认产线");
            MotorModel = SelectOption(MotorModelOptions, migratedMotorModel);
            MotorSeries = SelectOption(MotorSeriesOptions, settings.MotorSeries);
            ProductionLine = SelectOption(ProductionLineOptions, settings.ProductionLine);
            FileLabelStatus = string.Equals(settings.FileLabelStatus, "NG", StringComparison.OrdinalIgnoreCase) ? "NG" : "OK";
            FileLabelConfidence = NormalizeFileLabelConfidence(settings.FileLabelConfidence);
            SaveFolder = string.IsNullOrWhiteSpace(settings.SaveFolder) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData") : settings.SaveFolder;
            SelectedSampleRate = settings.SelectedSampleRate;
            PointCount = Math.Max(1, settings.PointCount);
            AcquisitionSeconds = NormalizedSpectrogramDurationSeconds;
            StartDelaySeconds = 0;
            MotorSpinupDelaySeconds = Math.Max(0, settings.MotorSpinupDelaySeconds);
            ReverseIntervalSeconds = Math.Max(0, settings.ReverseIntervalSeconds);
            MotionControllerIp = string.IsNullOrWhiteSpace(settings.MotionControllerIp) ? "192.168.0.11" : settings.MotionControllerIp;
            FixtureSettleSeconds = Math.Max(0, settings.FixtureSettleSeconds);
            CylinderTimeoutSeconds = Math.Max(1, settings.CylinderTimeoutSeconds);
            LimitInputActiveWhenOne = settings.LimitInputActiveWhenOne;
            MotorPresentWhenOne = settings.MotorPresentWhenOne;
            TrainingDataFolder = string.IsNullOrWhiteSpace(settings.TrainingDataFolder) ? SaveFolder : settings.TrainingDataFolder;
            TrainingOutputRoot = string.IsNullOrWhiteSpace(settings.TrainingOutputRoot) ? Path.Combine(SaveFolder, "模型训练输出") : settings.TrainingOutputRoot;
            ActiveCustomModelPath = settings.ActiveCustomModelPath ?? string.Empty;
            HistoricalInferenceModelPath = settings.HistoricalInferenceModelPath ?? string.Empty;
            HistoricalInferenceDataFolder = string.IsNullOrWhiteSpace(settings.HistoricalInferenceDataFolder) ? SaveFolder : settings.HistoricalInferenceDataFolder;
            CustomModelStateText = File.Exists(ActiveCustomModelPath)
                ? "已启用，推理时自动载入：" + ActiveCustomModelPath
                : "尚未载入自训练模型";
            SelectedInferenceScript = string.Equals(settings.InferenceScriptFileName, NgZeroMissScript, StringComparison.OrdinalIgnoreCase) ? NgZeroMissScript : BalancedBestScript;
            NgZeroMissThreshold = double.IsNaN(settings.NgZeroMissThreshold) || double.IsInfinity(settings.NgZeroMissThreshold) ? DefaultNgZeroMissThreshold : settings.NgZeroMissThreshold;
            BalancedBestThreshold = double.IsNaN(settings.BalancedBestThreshold) || double.IsInfinity(settings.BalancedBestThreshold) ? DefaultBalancedBestThreshold : settings.BalancedBestThreshold;
        }

        private AcquisitionSettings CreateSettingsSnapshot()
        {
            return new AcquisitionSettings
            {
                MotorName = BuildMotorIdentifier(),
                MotorModel = MotorModel,
                MotorSeries = MotorSeries,
                ProductionLine = ProductionLine,
                MotorModelOptions = MotorModelOptions.ToList(),
                MotorSeriesOptions = MotorSeriesOptions.ToList(),
                ProductionLineOptions = ProductionLineOptions.ToList(),
                FileLabelStatus = FileLabelStatus,
                FileLabelConfidence = NormalizeFileLabelConfidence(FileLabelConfidence),
                SaveFolder = SaveFolder,
                SelectedSampleRate = SelectedSampleRate,
                PointCount = PointCount,
                AcquisitionSeconds = NormalizedSpectrogramDurationSeconds,
                StartDelaySeconds = 0,
                MotorSpinupDelaySeconds = MotorSpinupDelaySeconds,
                ReverseIntervalSeconds = ReverseIntervalSeconds,
                MotionControllerIp = MotionControllerIp,
                FixtureSettleSeconds = FixtureSettleSeconds,
                CylinderTimeoutSeconds = CylinderTimeoutSeconds,
                LimitInputActiveWhenOne = LimitInputActiveWhenOne,
                MotorPresentWhenOne = MotorPresentWhenOne,
                TrainingDataFolder = TrainingDataFolder,
                TrainingOutputRoot = TrainingOutputRoot,
                ActiveCustomModelPath = ActiveCustomModelPath,
                HistoricalInferenceModelPath = HistoricalInferenceModelPath,
                HistoricalInferenceDataFolder = HistoricalInferenceDataFolder,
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

        private static ObservableCollection<string> CreateOptionCollection(IEnumerable<string> savedOptions, string selectedValue, string fallbackValue)
        {
            var values = new List<string>();
            foreach (string option in savedOptions ?? Enumerable.Empty<string>())
            {
                string value = (option ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(value) && !values.Any(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase)))
                    values.Add(value);
            }

            string selected = (selectedValue ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(selected) && !values.Any(item => string.Equals(item, selected, StringComparison.OrdinalIgnoreCase)))
                values.Insert(0, selected);

            string fallback = (fallbackValue ?? string.Empty).Trim();
            if (values.Count == 0 && !string.IsNullOrWhiteSpace(fallback))
                values.Add(fallback);

            return new ObservableCollection<string>(values);
        }

        private static string SelectOption(IEnumerable<string> options, string selectedValue)
        {
            string selected = (selectedValue ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(selected))
            {
                string existing = options.FirstOrDefault(item => string.Equals(item, selected, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    return existing;
            }

            return options.FirstOrDefault() ?? string.Empty;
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
                using (AcquisitionDiagnostics.Measure("sdk.stop"))
                    Device?.Stop();
            }
            catch (Exception ex)
            {
                if (!IsIgnorableStopException(ex))
                {
                    AcquisitionDiagnostics.Error("sdk.stop.error", ex);
                    AddLog("停止采集卡时出现异常：" + ex.Message);
                }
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

            AcquisitionDiagnostics.Event("application.log", message);
            message = BusinessLogFormatter.Format(message);
            if (string.IsNullOrWhiteSpace(message))
                return;
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
            AppendLogLineToFile(line);

            if (_logSynchronizationContext != null && SynchronizationContext.Current != _logSynchronizationContext)
            {
                _logSynchronizationContext.Post(_ => AppendLogLineToCollection(line), null);
                return;
            }

            AppendLogLineToCollection(line);
        }

        private void AppendLogLineToCollection(string line)
        {
            if (_disposed)
                return;

            try
            {
                Logs.Add(line);
                if (Logs.Count > 1000)
                    Logs.RemoveAt(0);
            }
            catch (InvalidOperationException)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(50);
                    if (_logSynchronizationContext != null)
                        _logSynchronizationContext.Post(_ => AppendLogLineToCollection(line), null);
                });
            }
        }

        private void AppendLogLineToFile(string line)
        {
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
            if (_liveAudio != null) _ = _liveAudio.StopAsync();
            _startCts?.Cancel();
            _trainingCts?.Cancel();
            _trainingCts?.Dispose();
            _historicalInferenceCts?.Cancel();
            _historicalInferenceCts?.Dispose();
            DisconnectMotionControllerInternal(false);
            ResetInferenceProcess();
            ResetSixBandProcess();
            ResetNormalizedSpectrogramProcess();
            _inferenceLock.Dispose();
            _detrClient?.Dispose();
            _sixBandLock.Dispose();
            _normalizedSpectrogramLock.Dispose();
            _audioPlayback.Dispose();
            SafeStopDevice();
            DisconnectCurrentDevice();
            GC.SuppressFinalize(this);
        }
    }
}
