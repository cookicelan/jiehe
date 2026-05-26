using BRCDAQdemo.Core.Lib;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        public string SaveFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData");
        public double SelectedSampleRate { get; set; }
        public int PointCount { get; set; } = 1024;
        public int AcquisitionSeconds { get; set; } = 5;
        public int StartDelaySeconds { get; set; }
        public int ReverseIntervalSeconds { get; set; } = 10;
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
        private readonly string _settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.xml");
        private BrcDevice _device;
        private CancellationTokenSource _startCts;
        private bool _disposed;
        private AcquisitionSettings _loadedSettings;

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

        public string ScanButtonText => Scanning ? "扫描中..." : "扫描/重连";

        [ObservableProperty]
        private ObservableCollection<ChannelProperty> channelProperties = new ObservableCollection<ChannelProperty>();

        [ObservableProperty]
        private ObservableCollection<string> logs = new ObservableCollection<string>();

        [ObservableProperty]
        private string motorName = "Motor001";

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
        [NotifyPropertyChangedFor(nameof(StartButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(StopButtonEnabled))]
        [NotifyPropertyChangedFor(nameof(DebugSettingsEnabled))]
        private bool started;

        [ObservableProperty]
        private string statusMessage = "正在等待采集卡连接";

        [ObservableProperty]
        private bool forwardLampOn;

        [ObservableProperty]
        private bool reverseLampOn;

        public bool StartButtonEnabled => Device != null && !Started;
        public bool StopButtonEnabled => Started;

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

        [RelayCommand]
        private async Task ScanAndConnectAsync()
        {
            await ScanAndConnectAsync(false);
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
            _startCts = new CancellationTokenSource();
            Started = true;
            ForwardLampOn = false;
            ReverseLampOn = false;

            try
            {
                ConfigureDevice();
                if (StartDelaySeconds > 0)
                    await CountDownAsync(StartDelaySeconds, "等待采集开始", _startCts.Token);

                await CaptureDirectionAsync(MotorDirection.Forward, _startCts.Token);

                ForwardLampOn = false;
                if (ReverseIntervalSeconds > 0)
                    await CountDownAsync(ReverseIntervalSeconds, "等待切换反转", _startCts.Token);

                await CaptureDirectionAsync(MotorDirection.Reverse, _startCts.Token);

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
            }
        }

        [RelayCommand]
        private void Stop()
        {
            _startCts?.Cancel();
            SafeStopDevice();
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

        private async Task CaptureDirectionAsync(MotorDirection direction, CancellationToken cancellationToken)
        {
            string directionText = direction == MotorDirection.Forward ? "正转" : "反转";
            ForwardLampOn = direction == MotorDirection.Forward;
            ReverseLampOn = direction == MotorDirection.Reverse;
            StatusMessage = directionText + "采集中";
            AddLog(directionText + "采集开始。");

            var activeChannels = ChannelProperties.Where(c => c.IsEnabled).ToList();
            var channelBuffers = activeChannels.Select(_ => new List<double>()).ToList();
            int allChannelCount = Device.ModuleInfo.ChannelCount;
            int totalPointCount = Math.Max(1, PointCount) * allChannelCount;
            DateTime endTime = DateTime.Now.AddSeconds(Math.Max(1, AcquisitionSeconds));
            var renderTimer = Stopwatch.StartNew();
            TimeSpan renderInterval = TimeSpan.FromMilliseconds(500);

            Device.Start();

            try
            {
                while (DateTime.Now < endTime)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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

                        int remaining = Math.Max(0, (int)Math.Ceiling((endTime - DateTime.Now).TotalSeconds));
                        StatusMessage = directionText + "采集中，剩余 " + remaining + " 秒";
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
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            return Path.Combine(SaveFolder, safeName + "_" + suffix + "_" + timestamp + ".tdms");
        }

        private static string SanitizeFileName(string fileName)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '_');
            return fileName;
        }

        private void ApplyGeneralSettings(AcquisitionSettings settings)
        {
            MotorName = string.IsNullOrWhiteSpace(settings.MotorName) ? "Motor001" : settings.MotorName;
            SaveFolder = string.IsNullOrWhiteSpace(settings.SaveFolder) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BRCMotorData") : settings.SaveFolder;
            SelectedSampleRate = settings.SelectedSampleRate;
            PointCount = Math.Max(1, settings.PointCount);
            AcquisitionSeconds = Math.Max(1, settings.AcquisitionSeconds);
            StartDelaySeconds = Math.Max(0, settings.StartDelaySeconds);
            ReverseIntervalSeconds = Math.Max(0, settings.ReverseIntervalSeconds);
        }

        private AcquisitionSettings CreateSettingsSnapshot()
        {
            return new AcquisitionSettings
            {
                MotorName = MotorName,
                SaveFolder = SaveFolder,
                SelectedSampleRate = SelectedSampleRate,
                PointCount = PointCount,
                AcquisitionSeconds = AcquisitionSeconds,
                StartDelaySeconds = StartDelaySeconds,
                ReverseIntervalSeconds = ReverseIntervalSeconds,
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
                AddLog("停止采集卡时出现异常：" + ex.Message);
            }
        }

        private void AddLog(string message)
        {
            if (_disposed)
                return;

            Logs.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + message);
            if (Logs.Count > 1000)
                Logs.RemoveAt(0);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _startCts?.Cancel();
            SafeStopDevice();
            DisconnectCurrentDevice();
            GC.SuppressFinalize(this);
        }
    }
}
