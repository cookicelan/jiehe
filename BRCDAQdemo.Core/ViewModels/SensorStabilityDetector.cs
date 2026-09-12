using System;
using System.Collections.Generic;

namespace BRCDAQdemo.Core.ViewModels
{
    public sealed class SensorStabilityDetector
    {
        private readonly Queue<double> _windowMeans = new Queue<double>();

        public SensorStabilityDetector(int requiredWindowCount, double dcLimit, double driftLimit)
        {
            if (requiredWindowCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(requiredWindowCount));
            if (dcLimit < 0)
                throw new ArgumentOutOfRangeException(nameof(dcLimit));
            if (driftLimit < 0)
                throw new ArgumentOutOfRangeException(nameof(driftLimit));

            RequiredWindowCount = requiredWindowCount;
            DcLimit = dcLimit;
            DriftLimit = driftLimit;
        }

        public int RequiredWindowCount { get; }
        public double DcLimit { get; }
        public double DriftLimit { get; }
        public double LatestMean { get; private set; }
        public double CurrentDrift { get; private set; }
        public bool IsStable { get; private set; }

        public bool AddWindowMean(double mean)
        {
            if (double.IsNaN(mean) || double.IsInfinity(mean))
            {
                Reset();
                return false;
            }

            if (_windowMeans.Count == RequiredWindowCount)
                _windowMeans.Dequeue();

            _windowMeans.Enqueue(mean);
            LatestMean = mean;

            double minimum = double.PositiveInfinity;
            double maximum = double.NegativeInfinity;
            double maximumAbsoluteMean = 0;
            foreach (double value in _windowMeans)
            {
                minimum = Math.Min(minimum, value);
                maximum = Math.Max(maximum, value);
                maximumAbsoluteMean = Math.Max(maximumAbsoluteMean, Math.Abs(value));
            }

            CurrentDrift = maximum - minimum;
            IsStable = _windowMeans.Count == RequiredWindowCount
                && maximumAbsoluteMean <= DcLimit
                && CurrentDrift <= DriftLimit;
            return IsStable;
        }

        public void Reset()
        {
            _windowMeans.Clear();
            LatestMean = 0;
            CurrentDrift = 0;
            IsStable = false;
        }
    }
}
