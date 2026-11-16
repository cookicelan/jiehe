using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core.Motion
{
    public enum TestStation { A, B }

    public sealed class StationIoMap
    {
        private StationIoMap(TestStation station, int firstInput, int firstOutput, int channel)
        {
            Station = station;
            SensorHome = firstInput; SensorWork = firstInput + 1;
            PressHome = firstInput + 2; PressWork = firstInput + 3;
            SlideHome = firstInput + 4; SlideWork = firstInput + 5;
            MotorPresent = firstInput + 6;
            SensorValve = firstOutput; PressValve = firstOutput + 1; SlideValve = firstOutput + 2;
            Channel = channel;
        }
        public static StationIoMap A { get; } = new StationIoMap(TestStation.A, 1, 1, 1);
        public static StationIoMap B { get; } = new StationIoMap(TestStation.B, 8, 4, 2);
        public static StationIoMap For(TestStation station) => station == TestStation.A ? A : B;
        public TestStation Station { get; }
        public int Channel { get; }
        public int SensorHome { get; }
        public int SensorWork { get; }
        public int PressHome { get; }
        public int PressWork { get; }
        public int SlideHome { get; }
        public int SlideWork { get; }
        public int MotorPresent { get; }
        public int SensorValve { get; }
        public int PressValve { get; }
        public int SlideValve { get; }
        public MotionIoSnapshot Read(IMotionController controller) => new MotionIoSnapshot
        {
            SensorCylinderHome = controller.ReadInput(SensorHome), SensorCylinderWork = controller.ReadInput(SensorWork),
            PowerPressHome = controller.ReadInput(PressHome), PowerPressWork = controller.ReadInput(PressWork),
            PowerSlideHome = controller.ReadInput(SlideHome), PowerSlideWork = controller.ReadInput(SlideWork),
            MotorPresent = controller.ReadInput(MotorPresent), SensorValve = controller.ReadOutput(SensorValve),
            PowerPressValve = controller.ReadOutput(PressValve), PowerSlideValve = controller.ReadOutput(SlideValve),
            Timestamp = DateTime.Now
        };
    }

    // Tracks replacement separately from alternating turns; a stopped/restarted run cannot retest a retained product.
    public sealed class StationTurnScheduler
    {
        private readonly object _gate = new object();
        private readonly bool[] _needsRemoval = new bool[2];
        private readonly DateTimeOffset?[] _absentSince = new DateTimeOffset?[2];
        public TestStation Next { get; private set; } = TestStation.A;
        public void SelectFirst(TestStation station) { lock (_gate) Next = station; }
        public void Observe(TestStation station, bool present, DateTimeOffset now)
        {
            lock (_gate)
            {
                int i = (int)station;
                if (present) _absentSince[i] = null;
                else
                {
                    if (!_absentSince[i].HasValue) _absentSince[i] = now;
                    if (now - _absentSince[i].Value >= TimeSpan.FromMilliseconds(300)) _needsRemoval[i] = false;
                }
            }
        }
        public bool NeedsRemoval(TestStation station) { lock (_gate) return _needsRemoval[(int)station]; }
        public bool CanStart(TestStation station, bool present)
        { lock (_gate) return station == Next && present && !_needsRemoval[(int)station]; }
        public void Begin(TestStation station)
        {
            lock (_gate)
            {
                if (station != Next || _needsRemoval[(int)station]) throw new InvalidOperationException("工位顺序不符或上件尚未取走。");
                _needsRemoval[(int)station] = true;
                _absentSince[(int)station] = null;
            }
        }
        public void Complete(TestStation station)
        {
            lock (_gate)
            {
                if (station != Next) throw new InvalidOperationException("不能完成非当前工位。");
                Next = station == TestStation.A ? TestStation.B : TestStation.A;
            }
        }
    }

    public sealed class FixtureMotionSequence
    {
        private readonly IMotionController _controller;
        private readonly StationIoMap _map;
        private readonly bool _limitsHigh, _presentHigh;
        private readonly TimeSpan _timeout;
        private readonly Action<string> _log;
        public FixtureMotionSequence(IMotionController controller, StationIoMap map, bool limitsHigh, bool presentHigh,
            TimeSpan timeout, Action<string> log = null)
        {
            _controller = controller; _map = map; _limitsHigh = limitsHigh; _presentHigh = presentHigh;
            _timeout = timeout; _log = log ?? (_ => { });
        }
        private bool Active(bool raw) => _limitsHigh ? raw : !raw;
        private bool Present(bool raw) => _presentHigh ? raw : !raw;
        private string Prefix => _map.Station + "工位：";
        public void Validate(MotionIoSnapshot s, bool requireHome = false, bool requireWork = false)
        {
            if ((Active(s.SensorCylinderHome) && Active(s.SensorCylinderWork)) ||
                (Active(s.PowerPressHome) && Active(s.PowerPressWork)) ||
                (Active(s.PowerSlideHome) && Active(s.PowerSlideWork)))
                throw new InvalidOperationException(Prefix + "原位与工作位同时有效，限位冲突。");
            if (!Present(s.MotorPresent)) throw new InvalidOperationException(Prefix + "IN" + _map.MotorPresent + "未检测到电机或电机已离位。");
            if (requireHome && (!Active(s.SensorCylinderHome) || !Active(s.PowerPressHome) || !Active(s.PowerSlideHome)
                || Active(s.SensorCylinderWork) || Active(s.PowerPressWork) || Active(s.PowerSlideWork)
                || s.SensorValve || s.PowerPressValve || s.PowerSlideValve))
                throw new InvalidOperationException(Prefix + "启动前必须确认三个原位有效、工作位无效且三个输出关闭。");
            if (requireWork && (!Active(s.SensorCylinderWork) || !Active(s.PowerPressWork) || !Active(s.PowerSlideWork)))
                throw new InvalidOperationException(Prefix + "测试中机构离开工作位。");
        }
        public async Task MoveToWorkAsync(CancellationToken token)
        {
            Validate(await SnapshotAsync(token), requireHome: true);
            await MoveAsync(_map.SlideValve, _map.SlideWork, _map.SlideHome, "横移进入", token);
            await MoveAsync(_map.PressValve, _map.PressWork, _map.PressHome, "下压夹紧", token);
            await MoveAsync(_map.SensorValve, _map.SensorWork, _map.SensorHome, "顶针伸出", token);
            Validate(await SnapshotAsync(token), requireWork: true);
        }
        private async Task<MotionIoSnapshot> SnapshotAsync(CancellationToken token)
            => await Task.Run(() => _map.Read(_controller), token);
        private async Task MoveAsync(int output, int target, int opposite, string name, CancellationToken token)
        {
            Validate(await SnapshotAsync(token));
            await Task.Run(() => _controller.WriteOutput(output, true), token);
            _log(Prefix + "OUT" + output + "=1，等待" + name + " IN" + target);
            await WaitAsync(target, opposite, name, true, token);
        }
        private async Task WaitAsync(int target, int opposite, string name, bool checkMotor, CancellationToken token)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < _timeout)
            {
                token.ThrowIfCancellationRequested();
                var s = await SnapshotAsync(token);
                if (checkMotor) Validate(s);
                bool arrived = await Task.Run(() => Active(_controller.ReadInput(target)), token);
                bool other = await Task.Run(() => Active(_controller.ReadInput(opposite)), token);
                if (arrived && other) throw new InvalidOperationException(Prefix + name + "原位/工作位冲突。");
                if (arrived) return;
                await Task.Delay(50, token);
            }
            throw new TimeoutException(Prefix + name + " IN" + target + "在" + _timeout.TotalSeconds + "秒内未到位。");
        }
        public async Task ReturnHomeAsync(CancellationToken token)
        {
            // Do not release the clamp/slide if the probe has not retracted; do not move the slide with the clamp still down.
            await RetractAsync(_map.SensorValve, _map.SensorHome, _map.SensorWork, "顶针退回", token);
            await RetractAsync(_map.PressValve, _map.PressHome, _map.PressWork, "夹紧松开", token);
            await RetractAsync(_map.SlideValve, _map.SlideHome, _map.SlideWork, "横移退出", token);
        }
        private async Task RetractAsync(int output, int target, int opposite, string name, CancellationToken token)
        {
            await Task.Run(() => _controller.WriteOutput(output, false), token);
            _log(Prefix + "OUT" + output + "=0，等待" + name + " IN" + target);
            await WaitAsync(target, opposite, name, false, token);
        }
    }
}
