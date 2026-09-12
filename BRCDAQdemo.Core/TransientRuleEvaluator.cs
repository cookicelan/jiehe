using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Core
{
    public interface ITransientRuleImageWriter
    {
        Task WriteAsync(
            string outputPath,
            string forwardFileName,
            string reverseFileName,
            TransientRuleEvaluation evaluation,
            CancellationToken cancellationToken);
    }

    public sealed class TransientRulePeak
    {
        public string Direction { get; set; } = string.Empty;
        public double ScoreDb { get; set; }
        public double PeakSeconds { get; set; }
        public double SupportSeconds { get; set; }

        public double WindowStartSeconds => PeakSeconds - SupportSeconds / 2;
        public double WindowEndSeconds => PeakSeconds + SupportSeconds / 2;
    }

    public sealed class TransientRuleBranchResult
    {
        public int Branch { get; set; }
        public double BandLowHz { get; set; }
        public double BandHighHz { get; set; }
        public bool UsesLocalBackground { get; set; }
        public double BaseThresholdDb { get; set; }
        public double GateBandLowHz { get; set; }
        public double GateBandHighHz { get; set; }
        public double GateThresholdDb { get; set; }
        public TransientRulePeak ForwardBasePeak { get; set; } = new TransientRulePeak();
        public TransientRulePeak ReverseBasePeak { get; set; } = new TransientRulePeak();
        public TransientRulePeak BasePeak { get; set; } = new TransientRulePeak();
        public TransientRulePeak GatePeak { get; set; } = new TransientRulePeak();
        public bool BasePassed { get; set; }
        public bool GatePassed { get; set; }
        public bool Triggered => BasePassed && GatePassed;
        public double BaseThresholdRatio => Math.Pow(10, BaseThresholdDb / 20);

        public string BandText => FormatBand(BandLowHz, BandHighHz);
        public string GateBandText => FormatBand(GateBandLowHz, GateBandHighHz);

        private static string FormatBand(double low, double high)
        {
            return (low / 1000).ToString("0.#", CultureInfo.InvariantCulture)
                + "-" + (high / 1000).ToString("0.#", CultureInfo.InvariantCulture) + " kHz";
        }
    }

    public sealed class TransientRuleDirectionView
    {
        public string Direction { get; set; } = string.Empty;
        public double DurationSeconds { get; set; }
        public double[] FrameTimesSeconds { get; set; } = Array.Empty<double>();
        public double[][] BaseCurvesDb { get; set; } = Array.Empty<double[]>();
        public double[] SpectrogramFrequenciesHz { get; set; } = Array.Empty<double>();
        public float[] SpectrogramRelativeDb { get; set; } = Array.Empty<float>();
        public int SpectrogramFrameCount { get; set; }
        public int SpectrogramFrequencyCount { get; set; }
    }

    public sealed class PeriodicRuleDirectionResult
    {
        public string Direction { get; set; } = string.Empty;
        public double PeakToMedianDb { get; set; }
        public double PeakFraction { get; set; }
        public double Autocorrelation { get; set; }
        public double PeakFrequencyHz { get; set; }
        public double[] SpectrumFrequenciesHz { get; set; } = Array.Empty<double>();
        public double[] SpectrumRelativeDb { get; set; } = Array.Empty<double>();
        public bool PeakPassed => PeakToMedianDb >= TransientRuleEvaluator.PeriodicPeakThresholdDb;
        public bool FractionPassed => PeakFraction >= TransientRuleEvaluator.PeriodicPeakFractionThreshold;
        public bool AutocorrelationPassed => Autocorrelation >= TransientRuleEvaluator.PeriodicAutocorrelationThreshold;
        public bool FrequencyPassed => PeakFrequencyHz >= TransientRuleEvaluator.PeriodicMinimumFrequencyHz
            && PeakFrequencyHz <= TransientRuleEvaluator.PeriodicMaximumFrequencyHz;
        public bool Triggered => PeakPassed && FractionPassed && AutocorrelationPassed && FrequencyPassed;
    }

    public sealed class PeriodicRuleResult
    {
        public PeriodicRuleDirectionResult Forward { get; set; } = new PeriodicRuleDirectionResult();
        public PeriodicRuleDirectionResult Reverse { get; set; } = new PeriodicRuleDirectionResult();
        public bool Triggered => Forward.Triggered || Reverse.Triggered;

        public PeriodicRuleDirectionResult DisplayDirection
        {
            get
            {
                if (Forward.Triggered != Reverse.Triggered)
                    return Forward.Triggered ? Forward : Reverse;
                return PassRatio(Forward) >= PassRatio(Reverse) ? Forward : Reverse;
            }
        }

        private static double PassRatio(PeriodicRuleDirectionResult result)
        {
            double frequencyPass = result.FrequencyPassed ? 1 : 0;
            return Math.Min(
                Math.Min(result.PeakToMedianDb / TransientRuleEvaluator.PeriodicPeakThresholdDb,
                    result.PeakFraction / TransientRuleEvaluator.PeriodicPeakFractionThreshold),
                Math.Min(result.Autocorrelation / TransientRuleEvaluator.PeriodicAutocorrelationThreshold, frequencyPass));
        }
    }

    public sealed class HighFrequencyShadowDirectionResult
    {
        public string Direction { get; set; } = string.Empty;
        public TransientRulePeak LocalPeak { get; set; } = new TransientRulePeak();
        public TransientRulePeak GlobalPeak { get; set; } = new TransientRulePeak();
        public double TonalPeakDb { get; set; }
        public double TonalPeakFrequencyHz { get; set; }
        public double[] SpectrumFrequenciesHz { get; set; } = Array.Empty<double>();
        public double[] SpectrumRelativeDb { get; set; } = Array.Empty<double>();
        public bool LocalPassed => LocalPeak.ScoreDb >= TransientRuleEvaluator.HighFrequencyShadowLocalThresholdDb;
        public bool GlobalPassed => GlobalPeak.ScoreDb >= TransientRuleEvaluator.HighFrequencyShadowGlobalThresholdDb;
        public bool TonalPassed => TonalPeakDb >= TransientRuleEvaluator.HighFrequencyShadowTonalThresholdDb;
        public bool Triggered => LocalPassed && GlobalPassed && TonalPassed;
    }

    public sealed class HighFrequencyShadowResult
    {
        public HighFrequencyShadowDirectionResult Forward { get; set; } = new HighFrequencyShadowDirectionResult();
        public HighFrequencyShadowDirectionResult Reverse { get; set; } = new HighFrequencyShadowDirectionResult();
        public bool Triggered => Forward.Triggered || Reverse.Triggered;

        public HighFrequencyShadowDirectionResult DisplayDirection
        {
            get
            {
                if (Forward.Triggered != Reverse.Triggered)
                    return Forward.Triggered ? Forward : Reverse;
                return PassRatio(Forward) >= PassRatio(Reverse) ? Forward : Reverse;
            }
        }

        private static double PassRatio(HighFrequencyShadowDirectionResult result)
        {
            return Math.Min(
                Math.Min(result.LocalPeak.ScoreDb / TransientRuleEvaluator.HighFrequencyShadowLocalThresholdDb,
                    result.GlobalPeak.ScoreDb / TransientRuleEvaluator.HighFrequencyShadowGlobalThresholdDb),
                result.TonalPeakDb / TransientRuleEvaluator.HighFrequencyShadowTonalThresholdDb);
        }
    }

    public sealed class TransientRuleEvaluation
    {
        public const string FrozenRuleName = "通道1异音前置规则A";

        public bool IsNg { get; set; }
        public bool LegacyTransientIsNg { get; set; }
        public int DisplayBranch { get; set; }
        public IReadOnlyList<TransientRuleBranchResult> Branches { get; set; } = Array.Empty<TransientRuleBranchResult>();
        public TransientRuleDirectionView Forward { get; set; } = new TransientRuleDirectionView();
        public TransientRuleDirectionView Reverse { get; set; } = new TransientRuleDirectionView();
        public PeriodicRuleResult PeriodicRule { get; set; } = new PeriodicRuleResult();
        public HighFrequencyShadowResult HighFrequencyShadow { get; set; } = new HighFrequencyShadowResult();

        public TransientRuleBranchResult DisplayBranchResult => Branches.First(b => b.Branch == DisplayBranch);
        public bool DisplayPeriodicRule => PeriodicRule.Triggered && !LegacyTransientIsNg;
        public bool DisplayHighFrequencyShadow => !IsNg && HighFrequencyShadow.Triggered;

        public string ResultText => IsNg ? "NG" : "通过";

        public string DisplaySummaryText
        {
            get
            {
                if (LegacyTransientIsNg)
                {
                    TransientRuleBranchResult branch = DisplayBranchResult;
                    string branches = string.Join("/", Branches
                        .Where(item => item.Triggered)
                        .Select(item => item.Branch.ToString(CultureInfo.InvariantCulture)));
                    string ruleName = "拦截：突变分支" + branches;
                    if (PeriodicRule.Triggered)
                        ruleName += "、周期擦碰";
                    return ruleName + Environment.NewLine + branch.BasePeak.Direction + " · " + branch.BandText;
                }

                if (PeriodicRule.Triggered)
                {
                    PeriodicRuleDirectionResult periodic = PeriodicRule.DisplayDirection;
                    return "拦截：周期擦碰规则" + Environment.NewLine + periodic.Direction + " · 2-4 kHz";
                }

                if (HighFrequencyShadow.Triggered)
                    return "正式规则通过" + Environment.NewLine + "高频线谱影子命中（不拦截）";

                return "未触发异音拦截规则";
            }
        }

        public string DetailText
        {
            get
            {
                TransientRuleBranchResult branch = DisplayBranchResult;
                string prefix = LegacyTransientIsNg
                    ? "触发分支" + string.Join("/", Branches.Where(b => b.Triggered).Select(b => b.Branch.ToString(CultureInfo.InvariantCulture)))
                    : "未触发，最接近分支" + branch.Branch.ToString(CultureInfo.InvariantCulture);
                string legacyDetail = prefix
                    + "；基础 " + branch.BandText + " " + branch.BasePeak.ScoreDb.ToString("0.00", CultureInfo.InvariantCulture)
                    + "/" + branch.BaseThresholdDb.ToString("0.00", CultureInfo.InvariantCulture) + " dB（"
                    + branch.BasePeak.Direction + " " + branch.BasePeak.WindowStartSeconds.ToString("0.000", CultureInfo.InvariantCulture)
                    + "-" + branch.BasePeak.WindowEndSeconds.ToString("0.000", CultureInfo.InvariantCulture) + " s）"
                    + "；附加 " + branch.GateBandText + " " + branch.GatePeak.ScoreDb.ToString("0.00", CultureInfo.InvariantCulture)
                    + "/" + branch.GateThresholdDb.ToString("0.00", CultureInfo.InvariantCulture) + " dB";

                var details = new List<string>();
                if (LegacyTransientIsNg || !PeriodicRule.Triggered)
                    details.Add(legacyDetail);
                if (PeriodicRule.Triggered)
                {
                    PeriodicRuleDirectionResult periodic = PeriodicRule.DisplayDirection;
                    details.Add("周期擦碰命中（" + periodic.Direction + "）：峰强度 "
                        + periodic.PeakToMedianDb.ToString("0.00", CultureInfo.InvariantCulture) + "/"
                        + TransientRuleEvaluator.PeriodicPeakThresholdDb.ToString("0.00", CultureInfo.InvariantCulture)
                        + " dB，峰占比 " + (periodic.PeakFraction * 100).ToString("0.0", CultureInfo.InvariantCulture)
                        + "/" + (TransientRuleEvaluator.PeriodicPeakFractionThreshold * 100).ToString("0", CultureInfo.InvariantCulture)
                        + "%，自相关 " + periodic.Autocorrelation.ToString("0.00", CultureInfo.InvariantCulture)
                        + "/" + TransientRuleEvaluator.PeriodicAutocorrelationThreshold.ToString("0.00", CultureInfo.InvariantCulture)
                        + "，频率 " + periodic.PeakFrequencyHz.ToString("0.00", CultureInfo.InvariantCulture) + " Hz");
                }
                else
                {
                    details.Add("周期擦碰未命中");
                }

                if (HighFrequencyShadow.Triggered)
                {
                    HighFrequencyShadowDirectionResult shadow = HighFrequencyShadow.DisplayDirection;
                    details.Add("持续高频线谱影子命中（仅记录，不参与NG）：" + shadow.Direction
                        + "，局部 " + shadow.LocalPeak.ScoreDb.ToString("0.00", CultureInfo.InvariantCulture) + "/"
                        + TransientRuleEvaluator.HighFrequencyShadowLocalThresholdDb.ToString("0.00", CultureInfo.InvariantCulture)
                        + " dB，全局 " + shadow.GlobalPeak.ScoreDb.ToString("0.00", CultureInfo.InvariantCulture) + "/"
                        + TransientRuleEvaluator.HighFrequencyShadowGlobalThresholdDb.ToString("0.00", CultureInfo.InvariantCulture)
                        + " dB，线谱 " + shadow.TonalPeakDb.ToString("0.00", CultureInfo.InvariantCulture) + "/"
                        + TransientRuleEvaluator.HighFrequencyShadowTonalThresholdDb.ToString("0.00", CultureInfo.InvariantCulture) + " dB");
                }
                else
                {
                    details.Add("持续高频线谱影子未命中");
                }
                return string.Join("；", details);
            }
        }
    }

    public static class TransientRuleEvaluator
    {
        public const double RequiredSampleRate = 51200;
        public const int FftSamples = 1024;
        public const int HopSamples = 256;
        public const double EdgeExclusionSeconds = 0.1;
        public const double SpectrogramMinimumDb = -12;
        public const double SpectrogramMaximumDb = 18;
        public const double PeriodicBandLowHz = 2000;
        public const double PeriodicBandHighHz = 4000;
        public const double PeriodicSpectrumLowHz = 5;
        public const double PeriodicSpectrumHighHz = 80;
        public const double PeriodicPeakThresholdDb = 27;
        public const double PeriodicPeakFractionThreshold = 0.25;
        public const double PeriodicAutocorrelationThreshold = 0.70;
        public const double PeriodicMinimumFrequencyHz = 8;
        public const double PeriodicMaximumFrequencyHz = 25;
        public const double HighFrequencyShadowBandLowHz = 6500;
        public const double HighFrequencyShadowBandHighHz = 16000;
        public const double HighFrequencyShadowLocalThresholdDb = 2.75;
        public const double HighFrequencyShadowGlobalThresholdDb = 3.0;
        public const double HighFrequencyShadowTonalThresholdDb = 34;

        private sealed class Definition
        {
            public Definition(double lowHz, double highHz, bool localBackground, int frames)
            {
                LowHz = lowHz;
                HighHz = highHz;
                LocalBackground = localBackground;
                Frames = frames;
            }

            public double LowHz { get; }
            public double HighHz { get; }
            public bool LocalBackground { get; }
            public int Frames { get; }
        }

        private sealed class FeatureResult
        {
            public double[] Curve { get; set; } = Array.Empty<double>();
            public double[] Centers { get; set; } = Array.Empty<double>();
            public double Score { get; set; }
            public double PeakSeconds { get; set; }
            public double SupportSeconds { get; set; }
        }

        private sealed class DirectionResult
        {
            public FeatureResult[] Features { get; set; } = Array.Empty<FeatureResult>();
            public TransientRuleDirectionView View { get; set; } = new TransientRuleDirectionView();
            public PeriodicRuleDirectionResult Periodic { get; set; } = new PeriodicRuleDirectionResult();
            public HighFrequencyShadowDirectionResult HighFrequencyShadow { get; set; } = new HighFrequencyShadowDirectionResult();
        }

        private static readonly Definition[] Definitions =
        {
            new Definition(300, 6500, false, 1),
            new Definition(4000, 6500, true, 1),
            new Definition(800, 2000, false, 1),
            new Definition(2000, 4000, false, 29),
            new Definition(2000, 4000, false, 1),
            new Definition(800, 2000, true, 1)
        };

        private static readonly double[] BaseThresholds = { 5.75, 2.75, 4.75 };
        private static readonly double[] GateThresholds = { 3.0, 3.5, 2.75 };

        public static TransientRuleEvaluation EvaluatePair(
            IReadOnlyList<double> forward,
            IReadOnlyList<double> reverse,
            double sampleRate,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (Math.Abs(sampleRate - RequiredSampleRate) > 0.5)
                throw new InvalidOperationException("突变异音规则要求采样率为 51200 Hz，当前为 "
                    + sampleRate.ToString("0.###", CultureInfo.InvariantCulture) + " Hz。");

            DirectionResult forwardResult = AnalyzeDirection(forward, sampleRate, "正转", cancellationToken);
            DirectionResult reverseResult = AnalyzeDirection(reverse, sampleRate, "反转", cancellationToken);
            var branches = new List<TransientRuleBranchResult>();

            for (int branchIndex = 0; branchIndex < 3; branchIndex++)
            {
                FeatureResult forwardBase = forwardResult.Features[branchIndex];
                FeatureResult reverseBase = reverseResult.Features[branchIndex];
                FeatureResult forwardGate = forwardResult.Features[branchIndex + 3];
                FeatureResult reverseGate = reverseResult.Features[branchIndex + 3];
                TransientRulePeak forwardBasePeak = CreatePeak("正转", forwardBase);
                TransientRulePeak reverseBasePeak = CreatePeak("反转", reverseBase);
                TransientRulePeak basePeak = forwardBase.Score >= reverseBase.Score ? forwardBasePeak : reverseBasePeak;
                TransientRulePeak gatePeak = forwardGate.Score >= reverseGate.Score
                    ? CreatePeak("正转", forwardGate)
                    : CreatePeak("反转", reverseGate);
                Definition definition = Definitions[branchIndex];
                Definition gateDefinition = Definitions[branchIndex + 3];

                branches.Add(new TransientRuleBranchResult
                {
                    Branch = branchIndex + 1,
                    BandLowHz = definition.LowHz,
                    BandHighHz = definition.HighHz,
                    UsesLocalBackground = definition.LocalBackground,
                    BaseThresholdDb = BaseThresholds[branchIndex],
                    GateBandLowHz = gateDefinition.LowHz,
                    GateBandHighHz = gateDefinition.HighHz,
                    GateThresholdDb = GateThresholds[branchIndex],
                    ForwardBasePeak = forwardBasePeak,
                    ReverseBasePeak = reverseBasePeak,
                    BasePeak = basePeak,
                    GatePeak = gatePeak,
                    BasePassed = basePeak.ScoreDb >= BaseThresholds[branchIndex],
                    GatePassed = gatePeak.ScoreDb >= GateThresholds[branchIndex]
                });
            }

            List<TransientRuleBranchResult> triggered = branches.Where(b => b.Triggered).ToList();
            TransientRuleBranchResult display = triggered.Count > 0
                ? triggered.OrderByDescending(CombinedMargin).First()
                : branches.OrderByDescending(ClosestPassRatio).First();
            var periodicRule = new PeriodicRuleResult
            {
                Forward = forwardResult.Periodic,
                Reverse = reverseResult.Periodic
            };
            var highFrequencyShadow = new HighFrequencyShadowResult
            {
                Forward = forwardResult.HighFrequencyShadow,
                Reverse = reverseResult.HighFrequencyShadow
            };
            bool legacyTransientIsNg = triggered.Count > 0;

            return new TransientRuleEvaluation
            {
                IsNg = legacyTransientIsNg || periodicRule.Triggered,
                LegacyTransientIsNg = legacyTransientIsNg,
                DisplayBranch = display.Branch,
                Branches = branches,
                Forward = forwardResult.View,
                Reverse = reverseResult.View,
                PeriodicRule = periodicRule,
                HighFrequencyShadow = highFrequencyShadow
            };
        }

        private static double CombinedMargin(TransientRuleBranchResult branch)
        {
            return Math.Min(branch.BasePeak.ScoreDb - branch.BaseThresholdDb, branch.GatePeak.ScoreDb - branch.GateThresholdDb);
        }

        private static double ClosestPassRatio(TransientRuleBranchResult branch)
        {
            return Math.Min(branch.BasePeak.ScoreDb / branch.BaseThresholdDb, branch.GatePeak.ScoreDb / branch.GateThresholdDb);
        }

        private static TransientRulePeak CreatePeak(string direction, FeatureResult feature)
        {
            return new TransientRulePeak
            {
                Direction = direction,
                ScoreDb = feature.Score,
                PeakSeconds = feature.PeakSeconds,
                SupportSeconds = feature.SupportSeconds
            };
        }

        private static DirectionResult AnalyzeDirection(
            IReadOnlyList<double> samples,
            double sampleRate,
            string direction,
            CancellationToken cancellationToken)
        {
            if (samples == null || samples.Count < FftSamples)
                throw new InvalidOperationException(direction + "数据不足，无法执行突变异音规则。");

            var centered = new double[samples.Count];
            for (int i = 0; i < samples.Count; i++)
            {
                double value = samples[i];
                if (double.IsNaN(value) || double.IsInfinity(value))
                    throw new InvalidOperationException(direction + "通道1包含无效数值，无法执行突变异音规则。");
                centered[i] = value;
            }

            double median = Median(centered);
            for (int i = 0; i < centered.Length; i++)
                centered[i] -= median;

            int frameCount = 1 + (centered.Length - FftSamples) / HopSamples;
            int frequencyBinCount = FftSamples / 2 + 1;
            var powers = new double[frameCount * frequencyBinCount];
            var times = new double[frameCount];
            var valid = new bool[frameCount];
            var real = new double[FftSamples];
            var imaginary = new double[FftSamples];
            var window = CreatePeriodicHann(FftSamples);
            double halfWindowSeconds = FftSamples / sampleRate / 2;
            double durationSeconds = centered.Length / sampleRate;

            for (int frame = 0; frame < frameCount; frame++)
            {
                if ((frame & 31) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                int start = frame * HopSamples;
                for (int i = 0; i < FftSamples; i++)
                {
                    real[i] = centered[start + i] * window[i];
                    imaginary[i] = 0;
                }

                FftInPlace(real, imaginary);
                int frameOffset = frame * frequencyBinCount;
                for (int bin = 0; bin < frequencyBinCount; bin++)
                {
                    double power = real[bin] * real[bin] + imaginary[bin] * imaginary[bin];
                    powers[frameOffset + bin] = Math.Max(power, 1e-20);
                }

                times[frame] = (start + FftSamples / 2.0) / sampleRate;
                valid[frame] = times[frame] - halfWindowSeconds >= EdgeExclusionSeconds - 1e-9
                    && times[frame] + halfWindowSeconds <= durationSeconds - EdgeExclusionSeconds + 1e-9;
            }

            var energyCache = new Dictionary<string, double[]>();
            var features = new FeatureResult[Definitions.Length];
            for (int i = 0; i < Definitions.Length; i++)
            {
                Definition definition = Definitions[i];
                string energyKey = definition.LowHz.ToString(CultureInfo.InvariantCulture)
                    + ":" + definition.HighHz.ToString(CultureInfo.InvariantCulture);
                if (!energyCache.TryGetValue(energyKey, out double[] energy))
                {
                    energy = ComputeBandEnergyDb(powers, frameCount, frequencyBinCount, sampleRate, definition.LowHz, definition.HighHz);
                    energyCache[energyKey] = energy;
                }

                double[] backgroundAdjusted;
                if (definition.LocalBackground)
                {
                    double[] background = MedianFilterReflect(energy, 101);
                    backgroundAdjusted = new double[energy.Length];
                    for (int frame = 0; frame < energy.Length; frame++)
                        backgroundAdjusted[frame] = energy[frame] - background[frame];
                }
                else
                {
                    double background = MedianWhere(energy, valid);
                    backgroundAdjusted = energy.Select(value => value - background).ToArray();
                }

                features[i] = BuildFeature(backgroundAdjusted, times, durationSeconds, sampleRate, definition.Frames);
            }

            string periodicEnergyKey = PeriodicBandLowHz.ToString(CultureInfo.InvariantCulture)
                + ":" + PeriodicBandHighHz.ToString(CultureInfo.InvariantCulture);
            double[] periodicEnergy = energyCache[periodicEnergyKey];
            double[] periodicBackground = MedianFilterReflect(periodicEnergy, 101);
            var periodicResidual = new double[periodicEnergy.Length];
            for (int frame = 0; frame < periodicEnergy.Length; frame++)
                periodicResidual[frame] = periodicEnergy[frame] - periodicBackground[frame];
            PeriodicRuleDirectionResult periodic = ComputePeriodicRule(direction, periodicResidual, valid, cancellationToken);

            HighFrequencyShadowDirectionResult highFrequencyShadow = ComputeHighFrequencyShadow(
                direction,
                powers,
                frameCount,
                frequencyBinCount,
                sampleRate,
                valid,
                features[1],
                features[4],
                cancellationToken);

            TransientRuleDirectionView view = BuildDirectionView(
                direction,
                durationSeconds,
                powers,
                frameCount,
                frequencyBinCount,
                sampleRate,
                times,
                valid,
                features);

            return new DirectionResult
            {
                Features = features,
                View = view,
                Periodic = periodic,
                HighFrequencyShadow = highFrequencyShadow
            };
        }

        private static TransientRuleDirectionView BuildDirectionView(
            string direction,
            double durationSeconds,
            double[] powers,
            int frameCount,
            int frequencyBinCount,
            double sampleRate,
            double[] times,
            bool[] valid,
            FeatureResult[] features)
        {
            int firstBin = Math.Max(0, (int)Math.Ceiling(300 * FftSamples / sampleRate));
            int lastBin = Math.Min(frequencyBinCount - 1, (int)Math.Floor(16000 * FftSamples / sampleRate));
            int visibleFrequencyCount = Math.Max(1, lastBin - firstBin + 1);
            var frequencies = new double[visibleFrequencyCount];
            var relativeDb = new float[visibleFrequencyCount * frameCount];
            var row = new double[frameCount];

            for (int frequencyIndex = 0; frequencyIndex < visibleFrequencyCount; frequencyIndex++)
            {
                int bin = firstBin + frequencyIndex;
                frequencies[frequencyIndex] = bin * sampleRate / FftSamples;
                for (int frame = 0; frame < frameCount; frame++)
                    row[frame] = 10 * Math.Log10(powers[frame * frequencyBinCount + bin]);

                double background = MedianWhere(row, valid);
                int outputOffset = frequencyIndex * frameCount;
                for (int frame = 0; frame < frameCount; frame++)
                    relativeDb[outputOffset + frame] = (float)(row[frame] - background);
            }

            return new TransientRuleDirectionView
            {
                Direction = direction,
                DurationSeconds = durationSeconds,
                FrameTimesSeconds = times,
                BaseCurvesDb = new[] { features[0].Curve, features[1].Curve, features[2].Curve },
                SpectrogramFrequenciesHz = frequencies,
                SpectrogramRelativeDb = relativeDb,
                SpectrogramFrameCount = frameCount,
                SpectrogramFrequencyCount = visibleFrequencyCount
            };
        }

        private static PeriodicRuleDirectionResult ComputePeriodicRule(
            string direction,
            double[] localResidual,
            bool[] valid,
            CancellationToken cancellationToken)
        {
            var selectedValues = new List<double>();
            for (int i = 0; i < localResidual.Length; i++)
            {
                if (valid[i])
                    selectedValues.Add(localResidual[i]);
            }
            if (selectedValues.Count < 32)
                throw new InvalidOperationException(direction + "数据不足，无法执行周期擦碰规则。");

            double[] values = selectedValues.ToArray();
            double mean = values.Average();
            double squareSum = 0;
            for (int i = 0; i < values.Length; i++)
            {
                values[i] -= mean;
                squareSum += values[i] * values[i];
            }

            double modulationSampleRate = RequiredSampleRate / HopSamples;
            int minimumLag = Math.Max(1, (int)Math.Round(modulationSampleRate / PeriodicSpectrumHighHz));
            int maximumLag = Math.Min(values.Length - 1, (int)Math.Round(modulationSampleRate / PeriodicSpectrumLowHz));
            double autocorrelation = 0;
            if (squareSum > 1e-20)
            {
                autocorrelation = double.NegativeInfinity;
                for (int lag = minimumLag; lag <= maximumLag; lag++)
                {
                    double sum = 0;
                    for (int i = 0; i + lag < values.Length; i++)
                        sum += values[i] * values[i + lag];
                    autocorrelation = Math.Max(autocorrelation, sum / squareSum);
                }
                if (double.IsNegativeInfinity(autocorrelation))
                    autocorrelation = 0;
            }

            double[] window = CreateSymmetricHann(values.Length);
            var frequencies = new List<double>();
            var powers = new List<double>();
            int maximumBin = values.Length / 2;
            for (int bin = 0; bin <= maximumBin; bin++)
            {
                double frequency = bin * modulationSampleRate / values.Length;
                if (frequency < PeriodicSpectrumLowHz - 1e-12 || frequency > PeriodicSpectrumHighHz + 1e-12)
                    continue;
                if ((bin & 31) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                double angle = -2 * Math.PI * bin / values.Length;
                double stepReal = Math.Cos(angle);
                double stepImaginary = Math.Sin(angle);
                double phaseReal = 1;
                double phaseImaginary = 0;
                double sumReal = 0;
                double sumImaginary = 0;
                for (int i = 0; i < values.Length; i++)
                {
                    double sample = values[i] * window[i];
                    sumReal += sample * phaseReal;
                    sumImaginary += sample * phaseImaginary;
                    double nextPhaseReal = phaseReal * stepReal - phaseImaginary * stepImaginary;
                    phaseImaginary = phaseReal * stepImaginary + phaseImaginary * stepReal;
                    phaseReal = nextPhaseReal;
                }

                frequencies.Add(frequency);
                powers.Add(Math.Max(sumReal * sumReal + sumImaginary * sumImaginary, 1e-20));
            }
            if (powers.Count == 0)
                throw new InvalidOperationException(direction + "周期擦碰规则没有可用调制频点。");

            double[] powerValues = powers.ToArray();
            double medianPower = Math.Max(Median(powerValues), 1e-20);
            double totalPower = powerValues.Sum();
            int peakIndex = 0;
            for (int i = 1; i < powerValues.Length; i++)
            {
                if (powerValues[i] > powerValues[peakIndex])
                    peakIndex = i;
            }

            var relativeDb = new double[powerValues.Length];
            for (int i = 0; i < powerValues.Length; i++)
                relativeDb[i] = 10 * Math.Log10(powerValues[i] / medianPower);

            return new PeriodicRuleDirectionResult
            {
                Direction = direction,
                PeakToMedianDb = relativeDb[peakIndex],
                PeakFraction = powerValues[peakIndex] / Math.Max(totalPower, 1e-20),
                Autocorrelation = autocorrelation,
                PeakFrequencyHz = frequencies[peakIndex],
                SpectrumFrequenciesHz = frequencies.ToArray(),
                SpectrumRelativeDb = relativeDb
            };
        }

        private static HighFrequencyShadowDirectionResult ComputeHighFrequencyShadow(
            string direction,
            double[] powers,
            int frameCount,
            int frequencyBinCount,
            double sampleRate,
            bool[] valid,
            FeatureResult localFeature,
            FeatureResult globalFeature,
            CancellationToken cancellationToken)
        {
            int firstBin = Math.Max(0, (int)Math.Ceiling(HighFrequencyShadowBandLowHz * FftSamples / sampleRate));
            int lastExclusive = Math.Min(frequencyBinCount,
                (int)Math.Ceiling(HighFrequencyShadowBandHighHz * FftSamples / sampleRate));
            int validCount = valid.Count(value => value);
            if (lastExclusive <= firstBin || validCount == 0)
                throw new InvalidOperationException(direction + "持续高频线谱影子规则没有有效频点。");

            int count = lastExclusive - firstBin;
            var frequencies = new double[count];
            var averagePowers = new double[count];
            for (int index = 0; index < count; index++)
            {
                if ((index & 31) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                int bin = firstBin + index;
                frequencies[index] = bin * sampleRate / FftSamples;
                double sum = 0;
                for (int frame = 0; frame < frameCount; frame++)
                {
                    if (valid[frame])
                        sum += powers[frame * frequencyBinCount + bin];
                }
                averagePowers[index] = Math.Max(sum / validCount, 1e-20);
            }

            double medianPower = Math.Max(Median(averagePowers), 1e-20);
            int peakIndex = 0;
            for (int i = 1; i < averagePowers.Length; i++)
            {
                if (averagePowers[i] > averagePowers[peakIndex])
                    peakIndex = i;
            }
            var relativeDb = new double[averagePowers.Length];
            for (int i = 0; i < averagePowers.Length; i++)
                relativeDb[i] = 10 * Math.Log10(averagePowers[i] / medianPower);

            return new HighFrequencyShadowDirectionResult
            {
                Direction = direction,
                LocalPeak = CreatePeak(direction, localFeature),
                GlobalPeak = CreatePeak(direction, globalFeature),
                TonalPeakDb = relativeDb[peakIndex],
                TonalPeakFrequencyHz = frequencies[peakIndex],
                SpectrumFrequenciesHz = frequencies,
                SpectrumRelativeDb = relativeDb
            };
        }

        private static FeatureResult BuildFeature(
            double[] curve,
            double[] frameTimes,
            double durationSeconds,
            double sampleRate,
            int frames)
        {
            double[] resultCurve;
            if (frames <= 1)
            {
                resultCurve = curve;
            }
            else
            {
                resultCurve = new double[curve.Length - frames + 1];
                double sum = 0;
                for (int i = 0; i < curve.Length; i++)
                {
                    sum += curve[i];
                    if (i >= frames)
                        sum -= curve[i - frames];
                    if (i >= frames - 1)
                        resultCurve[i - frames + 1] = sum / frames;
                }
            }

            var centers = new double[resultCurve.Length];
            double centerShift = (frames - 1) * HopSamples / sampleRate / 2;
            double supportSeconds = (FftSamples + (frames - 1) * HopSamples) / sampleRate;
            int peakIndex = -1;
            double peak = double.NegativeInfinity;
            for (int i = 0; i < resultCurve.Length; i++)
            {
                centers[i] = frameTimes[i] + centerShift;
                bool usable = centers[i] - supportSeconds / 2 >= EdgeExclusionSeconds - 1e-9
                    && centers[i] + supportSeconds / 2 <= durationSeconds - EdgeExclusionSeconds + 1e-9;
                if (usable && resultCurve[i] > peak)
                {
                    peak = resultCurve[i];
                    peakIndex = i;
                }
            }

            if (peakIndex < 0)
                throw new InvalidOperationException("采集时长不足，突变异音规则没有可用窗口。");

            return new FeatureResult
            {
                Curve = resultCurve,
                Centers = centers,
                Score = peak,
                PeakSeconds = centers[peakIndex],
                SupportSeconds = supportSeconds
            };
        }

        private static double[] ComputeBandEnergyDb(
            double[] powers,
            int frameCount,
            int frequencyBinCount,
            double sampleRate,
            double lowHz,
            double highHz)
        {
            int firstBin = Math.Max(0, (int)Math.Ceiling(lowHz * FftSamples / sampleRate));
            int lastExclusive = Math.Min(frequencyBinCount, (int)Math.Ceiling(highHz * FftSamples / sampleRate));
            var energy = new double[frameCount];
            for (int frame = 0; frame < frameCount; frame++)
            {
                double sum = 0;
                int offset = frame * frequencyBinCount;
                for (int bin = firstBin; bin < lastExclusive; bin++)
                    sum += powers[offset + bin];
                energy[frame] = 10 * Math.Log10(Math.Max(sum, 1e-20));
            }
            return energy;
        }

        private static double[] MedianFilterReflect(double[] source, int size)
        {
            int radius = size / 2;
            var result = new double[source.Length];
            var values = new double[size];
            for (int i = 0; i < source.Length; i++)
            {
                for (int j = -radius; j <= radius; j++)
                    values[j + radius] = source[ReflectIndex(i + j, source.Length)];
                Array.Sort(values);
                result[i] = values[radius];
            }
            return result;
        }

        private static int ReflectIndex(int index, int length)
        {
            while (index < 0 || index >= length)
            {
                if (index < 0)
                    index = -index - 1;
                if (index >= length)
                    index = 2 * length - index - 1;
            }
            return index;
        }

        private static double MedianWhere(double[] values, bool[] selected)
        {
            var buffer = new List<double>();
            for (int i = 0; i < values.Length; i++)
            {
                if (selected[i])
                    buffer.Add(values[i]);
            }
            if (buffer.Count == 0)
                throw new InvalidOperationException("突变异音规则没有有效背景窗口。");
            return Median(buffer.ToArray());
        }

        private static double Median(double[] values)
        {
            if (values == null || values.Length == 0)
                throw new ArgumentException("中位数输入不能为空。", nameof(values));
            var copy = (double[])values.Clone();
            Array.Sort(copy);
            int middle = copy.Length / 2;
            return copy.Length % 2 == 0 ? (copy[middle - 1] + copy[middle]) / 2 : copy[middle];
        }

        private static double[] CreatePeriodicHann(int length)
        {
            var window = new double[length];
            for (int i = 0; i < length; i++)
                window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / length);
            return window;
        }

        private static double[] CreateSymmetricHann(int length)
        {
            var window = new double[length];
            if (length == 1)
            {
                window[0] = 1;
                return window;
            }
            for (int i = 0; i < length; i++)
                window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (length - 1));
            return window;
        }

        private static void FftInPlace(double[] real, double[] imaginary)
        {
            int length = real.Length;
            for (int i = 1, j = 0; i < length; i++)
            {
                int bit = length >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double realValue = real[i];
                    real[i] = real[j];
                    real[j] = realValue;
                    double imaginaryValue = imaginary[i];
                    imaginary[i] = imaginary[j];
                    imaginary[j] = imaginaryValue;
                }
            }

            for (int size = 2; size <= length; size <<= 1)
            {
                double angle = -2 * Math.PI / size;
                double stepReal = Math.Cos(angle);
                double stepImaginary = Math.Sin(angle);
                int half = size >> 1;
                for (int start = 0; start < length; start += size)
                {
                    double phaseReal = 1;
                    double phaseImaginary = 0;
                    for (int offset = 0; offset < half; offset++)
                    {
                        int even = start + offset;
                        int odd = even + half;
                        double oddReal = real[odd] * phaseReal - imaginary[odd] * phaseImaginary;
                        double oddImaginary = real[odd] * phaseImaginary + imaginary[odd] * phaseReal;
                        real[odd] = real[even] - oddReal;
                        imaginary[odd] = imaginary[even] - oddImaginary;
                        real[even] += oddReal;
                        imaginary[even] += oddImaginary;
                        double nextPhaseReal = phaseReal * stepReal - phaseImaginary * stepImaginary;
                        phaseImaginary = phaseReal * stepImaginary + phaseImaginary * stepReal;
                        phaseReal = nextPhaseReal;
                    }
                }
            }
        }
    }
}
