using BRCDAQdemo.Core.Motion;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core.ViewModels
{
    public sealed partial class IoIndicator : ObservableObject
    {
        public IoIndicator(string address, string description) { Address = address; Description = description; }
        public string Address { get; }
        public string Description { get; }
        [ObservableProperty] private bool raw;
    }
    public sealed partial class StationPanelViewModel : ObservableObject
    {
        public StationPanelViewModel(StationIoMap map)
        {
            Name = map.Station + " 工位 · CH" + map.Channel;
            string[] descriptions = { "顶针原位", "顶针工作位", "夹紧松开", "夹紧到位", "横移退出", "横移进入", "电机在位" };
            for (int i = 0; i < 7; i++) Inputs.Add(new IoIndicator("IN" + (map.SensorHome + i), descriptions[i]));
            Outputs.Add(new IoIndicator("OUT" + map.SensorValve, "顶针电磁阀"));
            Outputs.Add(new IoIndicator("OUT" + map.PressValve, "夹紧电磁阀"));
            Outputs.Add(new IoIndicator("OUT" + map.SlideValve, "横移电磁阀"));
        }
        public string Name { get; }
        public ObservableCollection<IoIndicator> Inputs { get; } = new ObservableCollection<IoIndicator>();
        public ObservableCollection<IoIndicator> Outputs { get; } = new ObservableCollection<IoIndicator>();
        [ObservableProperty] private string state = "等待启动";
        [ObservableProperty] private string latestResult = "尚未检测";
        [ObservableProperty] private int completedCount;
        public void Apply(MotionIoSnapshot s)
        {
            bool[] values = { s.SensorCylinderHome, s.SensorCylinderWork, s.PowerPressHome, s.PowerPressWork, s.PowerSlideHome, s.PowerSlideWork, s.MotorPresent };
            for (int i = 0; i < values.Length; i++) Inputs[i].Raw = values[i];
            Outputs[0].Raw = s.SensorValve; Outputs[1].Raw = s.PowerPressValve; Outputs[2].Raw = s.PowerSlideValve;
        }
    }
    public partial class ScopeWindowViewModel
    {
        private readonly StationTurnScheduler _stationTurns = new StationTurnScheduler();
        private TestStation _cycleStation = TestStation.A;
        private bool _watchStationSafety, _watchWorkLimits;
        private string _stationSafetyError;
        private StationIoMap ActiveMap => StationIoMap.For(_cycleStation);
        public StationPanelViewModel StationA { get; } = new StationPanelViewModel(StationIoMap.A);
        public StationPanelViewModel StationB { get; } = new StationPanelViewModel(StationIoMap.B);
        public IReadOnlyList<StationPanelViewModel> StationPanels => new[] { StationA, StationB };
        public IReadOnlyList<string> FirstStationOptions { get; } = new[] { "A", "B" };
        [ObservableProperty] private string firstStation = "A";
        [ObservableProperty] private bool continuousAlternating = true;
        [ObservableProperty] private string currentStationText = "A/B 双工位 · 等待启动";
        [ObservableProperty] private bool motionActionBusy;
        partial void OnMotionActionBusyChanged(bool value) => OnPropertyChanged(nameof(ManualMotionEnabled));
        private StationPanelViewModel ActiveStationPanel => _cycleStation == TestStation.A ? StationA : StationB;
        private FixtureMotionSequence CreateMotionSequence(TestStation station) => new FixtureMotionSequence(
            _motionController ?? throw new InvalidOperationException("运动控制卡未连接。"), StationIoMap.For(station),
            LimitInputActiveWhenOne, MotorPresentWhenOne, TimeSpan.FromSeconds(Math.Max(1, CylinderTimeoutSeconds)), AddLog);

        [RelayCommand]
        private async Task StartAsync()
        {
            if (Started || MotionActionBusy || TrainingBusy || HistoricalInferenceBusy || InferenceBusy) return;
            if (Device == null || Renderer == null || FileWriter == null)
            { StatusMessage = "采集卡未连接"; AddLog(StatusMessage); return; }
            if (!MotionConnected || _motionController == null || !LiveMotionEnabled)
            { StatusMessage = "请连接运动控制卡并允许真实输出"; AddLog(StatusMessage); return; }
            if (!ChannelProperties.Any(c => c.Id == 1) || !ChannelProperties.Any(c => c.Id == 2))
            { StatusMessage = "双工位需要CH1、CH2两路采集通道"; AddLog(StatusMessage); return; }
            if (AcquisitionSeconds != 3) { StatusMessage = "每方向采集时间必须为3秒"; return; }
            foreach (var channel in ChannelProperties.Where(c => c.Id == 1 || c.Id == 2)) channel.IsEnabled = true;
            _startCts?.Dispose(); _startCts = new CancellationTokenSource();
            var token = _startCts.Token;
            _stationTurns.SelectFirst(FirstStation == "B" ? TestStation.B : TestStation.A);
            _stationSafetyError = null; AcquisitionAlarmText = string.Empty;
            _audioPlayback.Stop(); Started = true;
            try
            {
                SaveSettingsToDisk(CreateSettingsSnapshot());
                do
                {
                    _cycleStation = _stationTurns.Next;
                    CurrentStationText = _cycleStation + "工位 · CH" + ActiveMap.Channel + " · 等待上件";
                    await WaitForStationProductAsync(token);
                    await ValidateAutomaticStartAsync(token);
                    _stationTurns.Begin(_cycleStation);
                    await RunStationCycleAsync(token);
                    token.ThrowIfCancellationRequested();
                    _stationTurns.Complete(_cycleStation);
                    ActiveStationPanel.CompletedCount++;
                    ActiveStationPanel.State = "已完成，请取走电机后换件";
                    CurrentStationText = "本轮" + _cycleStation + "工位完成，下一工位：" + _stationTurns.Next;
                } while (ContinuousAlternating && !token.IsCancellationRequested);
            }
            catch (OperationCanceledException)
            {
                StatusMessage = string.IsNullOrEmpty(_stationSafetyError) ? "双工位测试已停止" : _stationSafetyError;
                if (!string.IsNullOrEmpty(_stationSafetyError)) AcquisitionAlarmText = _stationSafetyError;
                ActiveStationPanel.State = StatusMessage;
                AddLog(StatusMessage);
            }
            catch (Exception ex)
            {
                AcquisitionAlarmText = "双工位测试异常：" + ex.Message;
                StatusMessage = AcquisitionAlarmText; ActiveStationPanel.State = AcquisitionAlarmText;
                AddLog("双工位异常详情：" + ex);
            }
            finally
            {
                _watchStationSafety = false; _watchWorkLimits = false;
                SafeStopDevice(); ForwardLampOn = false; ReverseLampOn = false;
                Started = false; CurrentStationText += " · 已停止";
                _currentCaptureTimestamp = null; _currentCaptureFolder = null;
            }
        }
        private async Task WaitForStationProductAsync(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var all = await RefreshMotionSnapshotAsync(token);
                bool present = IsMotorPresent(all.For(_cycleStation).MotorPresent);
                if (_stationTurns.CanStart(_cycleStation, present)) return;
                string text = _stationTurns.NeedsRemoval(_cycleStation)
                    ? _cycleStation + "工位：请先取走上一件电机，再放入新电机"
                    : _cycleStation + "工位：等待电机在位 IN" + ActiveMap.MotorPresent;
                StatusMessage = text; ActiveStationPanel.State = text;
                await Task.Delay(100, token);
            }
        }
        private async Task RunStationCycleAsync(CancellationToken token)
        {
            Task<bool> returnHomeTask = null;
            bool moved = false;
            try
            {
                _currentCaptureFolder = Path.Combine(GetDatedSaveFolder(), _cycleStation + "工位");
                Directory.CreateDirectory(_currentCaptureFolder);
                _currentCaptureTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                ResetInferenceResult(); ResetDetrResults(); ResetCapturedFileEditor();
                if (Renderer is IDirectionalWaveformRenderer waveform) await waveform.ClearWaveformsAsync();
                CurrentStationText = _cycleStation + "工位 · CH" + ActiveMap.Channel + " · 本轮采集/结果";
                ActiveStationPanel.State = "横移、夹紧、顶针到位中";
                AddLog("开始" + _cycleStation + "工位，CH" + ActiveMap.Channel + "，文件目录：" + _currentCaptureFolder);
                _watchStationSafety = true; moved = true;
                await MoveFixtureToWorkAsync(token); _watchWorkLimits = true;
                ConfigureDevice();
                if (FixtureSettleSeconds > 0) await CountDownAsync(FixtureSettleSeconds, "顶针到位，等待传感器建立", token);
                ActiveStationPanel.State = "传感器判稳中";
                await WaitForSensorStableAsync(token);
                ForwardLampOn = true;
                AddLog(_cycleStation + "工位判稳通过；电机供电与换向仍由外部控制。");
                if (MotorSpinupDelaySeconds > 0) await CountDownAsync(MotorSpinupDelaySeconds, _cycleStation + "工位正转绿灯，请通电/确认升速", token);
                ActiveStationPanel.State = "正转采集中";
                var forward = await CaptureDirectionAsync(MotorDirection.Forward, token);
                LastForwardFilePath = forward.FilePath; HasCapturedFiles = true; ForwardLampOn = false;
                if (ReverseIntervalSeconds > 0) await CountDownAsync(ReverseIntervalSeconds, _cycleStation + "工位等待外部切换反转", token);
                ActiveStationPanel.State = "反转采集中";
                var reverse = await CaptureDirectionAsync(MotorDirection.Reverse, token);
                LastReverseFilePath = reverse.FilePath;
                SafeStopDevice(); ForwardLampOn = false; ReverseLampOn = false;
                _watchStationSafety = false; _watchWorkLimits = false;
                AddLog(_cycleStation + "工位采集完成，顶针→松开→退出；与本轮模型分析并行。");
                ActiveStationPanel.State = "复位/分析中";
                returnHomeTask = RetractAllCylindersAsync(CancellationToken.None, false);
                await AnalyzeCapturedPairAsync(forward, reverse, token);
                if (!await returnHomeTask) throw new InvalidOperationException("本工位复位未完成，禁止开始下一工位。");
                ActiveStationPanel.LatestResult = "综合指标分类分数：" + NgZeroMissInferenceThresholdText + "；目标检测：" + DetrResultText;
                StatusMessage = _cycleStation + "工位采集、复位和分析完成";
            }
            finally
            {
                _watchStationSafety = false; _watchWorkLimits = false; SafeStopDevice();
                if (moved)
                {
                    bool home = returnHomeTask != null ? await returnHomeTask : await RetractAllCylindersAsync(CancellationToken.None, false);
                    if (!home && string.IsNullOrWhiteSpace(AcquisitionAlarmText)) AcquisitionAlarmText = _cycleStation + "工位复位失败";
                }
            }
        }
        private void ApplyDualStationSnapshot(MotionIoSnapshot snapshot)
        {
            StationA.Apply(snapshot); StationB.Apply(snapshot.For(TestStation.B));
            var now = DateTimeOffset.UtcNow;
            _stationTurns.Observe(TestStation.A, IsMotorPresent(snapshot.MotorPresent), now);
            _stationTurns.Observe(TestStation.B, IsMotorPresent(snapshot.StationB.MotorPresent), now);
            if (_watchStationSafety && _motionController != null)
            {
                try { CreateMotionSequence(_cycleStation).Validate(snapshot.For(_cycleStation), requireWork: _watchWorkLimits); }
                catch (Exception ex)
                {
                    _stationSafetyError = ex.Message; AcquisitionAlarmText = ex.Message;
                    _startCts?.Cancel(); SafeStopDevice();
                }
            }
        }
    }
}
