using System;

namespace BRCDAQdemo.Core.ViewModels
{
    // Three-window median slope and amplitude checks for sensor stability.
    public sealed class SensorStabilityDetector
    {
        public const double WindowSeconds = 0.1;
        public const int WindowCount = 3;
        public const double SlopeLimitGPerSecond = 0.1;
        public const double AmplitudeLimitG = 0.3;
        public const string Description = "每0.3秒判定：三个0.1秒窗带符号中位数，两段相邻斜率绝对值均≤0.1g/s，每窗|中位数|及RMS均≤0.3g；不跳过首窗";

        public double LatestMedian { get; private set; }
        public double MaxAbsoluteMedian { get; private set; }
        public double MaxRms { get; private set; }
        public double MaxSlope { get; private set; }
        public bool IsStable { get; private set; }

        // Each call evaluates exactly one complete, non-overlapping block.
        public bool Evaluate(ReadOnlySpan<double> samples, int pointsPerWindow, double sampleRate)
        {
            IsStable = false;
            LatestMedian = MaxAbsoluteMedian = MaxRms = MaxSlope = double.NaN;
            if (pointsPerWindow <= 0 || pointsPerWindow > int.MaxValue / WindowCount
                || samples.Length != pointsPerWindow * WindowCount
                || double.IsNaN(sampleRate) || double.IsInfinity(sampleRate) || sampleRate <= 0)
                throw new ArgumentException("稳定判定需要三个完整窗口及有效采样率。");

            var medians = new double[WindowCount];
            var sorted = new double[pointsPerWindow];
            double maxMedian = 0, maxRms = 0;
            for (int w = 0; w < WindowCount; w++)
            {
                double sumSquares = 0;
                var window = samples.Slice(w * pointsPerWindow, pointsPerWindow);
                for (int i = 0; i < window.Length; i++)
                {
                    double value = window[i];
                    if (double.IsNaN(value) || double.IsInfinity(value)) return false;
                    sorted[i] = value;
                    sumSquares += value * value;
                }
                Array.Sort(sorted);
                int middle = pointsPerWindow / 2;
                medians[w] = pointsPerWindow % 2 == 0
                    ? sorted[middle - 1] / 2 + sorted[middle] / 2 : sorted[middle];
                maxMedian = Math.Max(maxMedian, Math.Abs(medians[w]));
                maxRms = Math.Max(maxRms, Math.Sqrt(sumSquares / pointsPerWindow));
            }
            LatestMedian = medians[2];
            MaxAbsoluteMedian = maxMedian;
            MaxRms = maxRms;
            double seconds = pointsPerWindow / sampleRate;
            MaxSlope = Math.Max(Math.Abs(medians[1] - medians[0]), Math.Abs(medians[2] - medians[1])) / seconds;
            // Floating-point tolerance only; does not materially relax physical thresholds.
            const double epsilon = 1e-12;
            IsStable = MaxAbsoluteMedian <= AmplitudeLimitG + epsilon
                && MaxRms <= AmplitudeLimitG + epsilon
                && MaxSlope <= SlopeLimitGPerSecond + epsilon;
            return IsStable;
        }
    }
}
