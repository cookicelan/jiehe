using System;
using System.Collections.Generic;

namespace BRCDAQdemo.Core
{
    /// <summary>Display-only peak envelope. Original samples and their time coordinates are retained.</summary>
    public sealed class WaveformDisplayData
    {
        public const int MaxPoints = 2048;
        public double[] Times { get; private set; }
        public double[] Values { get; private set; }
        public double PeakToPeak { get; private set; }
        public double Average { get; private set; }

        public static WaveformDisplayData Create(ReadOnlySpan<double> samples, double sampleRate,
            double sensitivity, bool valuesAreScaled)
        {
            if (sampleRate <= 0 || double.IsNaN(sampleRate) || double.IsInfinity(sampleRate))
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            double scale = valuesAreScaled || sensitivity <= 0 ? 1 : 1 / sensitivity;
            var indices = new List<int>(Math.Min(samples.Length, MaxPoints));
            if (samples.Length <= MaxPoints)
            {
                for (int i = 0; i < samples.Length; i++) indices.Add(i);
            }
            else
            {
                // Reserve the first and last point so the displayed duration stays exact.
                indices.Add(0);
                int buckets = (MaxPoints - 2) / 2;
                for (int bucket = 0; bucket < buckets; bucket++)
                {
                    int start = 1 + (int)((long)bucket * (samples.Length - 2) / buckets);
                    int end = 1 + (int)((long)(bucket + 1) * (samples.Length - 2) / buckets);
                    int min = start, max = start;
                    for (int i = start + 1; i < end; i++)
                    {
                        if (samples[i] < samples[min]) min = i;
                        if (samples[i] > samples[max]) max = i;
                    }
                    indices.Add(Math.Min(min, max));
                    if (min != max) indices.Add(Math.Max(min, max));
                }
                indices.Add(samples.Length - 1);
            }

            var result = new WaveformDisplayData
            {
                Times = new double[indices.Count], Values = new double[indices.Count]
            };
            for (int i = 0; i < indices.Count; i++)
            {
                result.Times[i] = indices[i] / sampleRate;
                result.Values[i] = samples[indices[i]] * scale;
            }
            if (samples.Length > 0)
            {
                // Legend statistics use every sample, not the envelope's biased distribution.
                double min = samples[0], max = samples[0], sum = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    min = Math.Min(min, samples[i]);
                    max = Math.Max(max, samples[i]);
                    sum += samples[i];
                }
                result.PeakToPeak = (max - min) * scale;
                result.Average = sum / samples.Length * scale;
            }
            return result;
        }
    }
}
