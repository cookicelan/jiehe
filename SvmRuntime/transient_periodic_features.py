# -*- coding: utf-8 -*-
"""Short-time transient and periodic vibration indicators.

The module deliberately contains only deterministic feature extraction.  It
does not inspect labels, choose thresholds from evaluation data, or depend on
the SVM implementation.  The extraction is invariant to one global amplitude
scale, so it can be connected to either a raw-signal or a normalised pipeline.

Core representation
-------------------
For each carrier band, a fourth-order zero-phase Butterworth filter is applied.
The band-limited equivalent RMS is then calculated in 20 ms windows with a
5 ms hop.  A centred 101-frame rolling median is the approximately 505 ms
local background.  Continuous local-background ratios, robust z-scores,
energy-envelope autocorrelation, modulation spectrum, event intervals and
three-block periodic stability are reported.

All reported values are relative or dimensionless except explicit time and
frequency locations.  Multiplying the complete input signal by a non-zero
constant therefore leaves the feature vector unchanged, within floating-point
rounding.
"""

from __future__ import annotations

from dataclasses import dataclass
import math
from typing import MutableMapping

import numpy as np
from scipy import ndimage, signal, stats


WINDOW_S = 0.020
HOP_S = 0.005
LOCAL_BACKGROUND_FRAMES = 101
EVENT_Z_THRESHOLD = 3.0
MODULATION_LOW_HZ = 1.0
MODULATION_HIGH_HZ = 45.0
BLOCK_PEAK_DIV_MEDIAN_MIN = 3.0
PERIODIC_PEAK_RATIO_THRESHOLD = 1.372
PERIODIC_PEAK_FRACTION_THRESHOLD = 0.25
JOINT_GLOBAL_RATIO_THRESHOLD = 1.496
FEATURE_ABS_CLIP = 1.0e12

# The first eight bands cover the audible/mechanical carrier range without
# gaps.  The final broad band is an impulsive-noise fallback that is not tied
# to the user's original 2-6.5 kHz observation.
TRANSIENT_PERIODIC_BANDS: tuple[tuple[int, int], ...] = (
    (20, 200),
    (200, 800),
    (800, 2000),
    (2000, 4000),
    (4000, 6500),
    (6500, 10000),
    (10000, 16000),
    (16000, 24000),
    (2000, 12000),
)

ACF_LAG_RANGES_MS: tuple[tuple[int, int], ...] = (
    (20, 50),
    (50, 150),
    (150, 500),
    (500, 1000),
)

BAND_FEATURE_SUFFIXES: tuple[str, ...] = (
    "local_ratio_max",
    "local_ratio_p99",
    "local_ratio_top5_mean",
    "global_ratio_max",
    "local_robust_z_max",
    "local_robust_z_p99",
    "z3_frame_fraction",
    "z3_event_rate_hz",
    "z3_longest_event_ms",
    "acf_20_50ms_peak",
    "acf_20_50ms_peak_lag_ms",
    "acf_50_150ms_peak",
    "acf_50_150ms_peak_lag_ms",
    "acf_150_500ms_peak",
    "acf_150_500ms_peak_lag_ms",
    "acf_500_1000ms_peak",
    "acf_500_1000ms_peak_lag_ms",
    "mod_1_45hz_peak_frequency_hz",
    "mod_1_45hz_peak_div_median",
    "mod_1_45hz_peak_power_share",
    "mod_1_45hz_harmonic_power_share",
    "mod_1_45hz_spectral_entropy",
    "event_interval_median_ms",
    "event_interval_cv",
    "event_interval_repeat_fraction_10pct",
    "event_height_cv",
    "block_peak_frequency_mad_hz",
    "block_periodic_presence_fraction",
)

SPECIAL_FEATURE_NAMES: tuple[str, ...] = (
    "time_bp_2000_4000_periodic_peak_gt_1p372_fraction",
    "time_bp_2000_4000_periodic_peak_gt_1p372_fraction_ge_0p25",
    "time_joint_4000_6500_local_2000_4000_global_min",
    "time_joint_4000_6500_local_2000_4000_global_product_excess",
    "time_joint_4000_6500_2000_4000_same_window_robust_z_min_max",
    "time_joint_4000_6500_2000_4000_energy_series_spearman",
    "time_joint_rule_4000_6500_local_ge_1p372_and_2000_4000_global_ge_1p496",
    "time_joint_rule_4000_6500_local_ge_1p372_and_2000_4000_peak_fraction_ge_0p25",
)


@dataclass(frozen=True)
class BandAnalysis:
    """Reusable short-time representation for one carrier band."""

    rms: np.ndarray
    local_background: np.ndarray
    local_ratio: np.ndarray
    robust_z: np.ndarray
    positive_log_ratio: np.ndarray
    event_peak_indices: np.ndarray
    event_peak_heights: np.ndarray


def _band_prefix(low: int, high: int) -> str:
    return f"time_bp_{low}_{high}"


def expected_feature_names() -> tuple[str, ...]:
    """Return the stable ordered feature schema produced by this module."""

    names: list[str] = []
    for low, high in TRANSIENT_PERIODIC_BANDS:
        prefix = _band_prefix(low, high)
        names.extend(f"{prefix}_{suffix}" for suffix in BAND_FEATURE_SUFFIXES)
    names.extend(SPECIAL_FEATURE_NAMES)
    return tuple(names)


EXPECTED_FEATURE_COUNT = len(expected_feature_names())


def _finite_1d(values: np.ndarray) -> np.ndarray:
    array = np.asarray(values, dtype=np.float64).reshape(-1)
    if array.size == 0:
        raise ValueError("振动信号不能为空")
    return np.nan_to_num(array, nan=0.0, posinf=0.0, neginf=0.0)


def _finite_scalar(value: float) -> float:
    number = float(value)
    if not math.isfinite(number):
        return 0.0
    return float(np.clip(number, -FEATURE_ABS_CLIP, FEATURE_ABS_CLIP))


def _relative_epsilon(values: np.ndarray) -> float:
    array = np.abs(_finite_1d(values))
    positive = array[array > 0.0]
    if positive.size == 0:
        return float(np.finfo(np.float64).tiny)
    scale = float(np.median(positive))
    maximum = float(np.max(positive))
    return max(
        float(np.finfo(np.float64).tiny),
        scale * 1.0e-12,
        maximum * 1.0e-15,
    )


def _safe_ratio(numerator: float, denominator: float, reference: np.ndarray) -> float:
    eps = _relative_epsilon(reference)
    return _finite_scalar(float(numerator) / max(abs(float(denominator)), eps))


def _bandpass(values: np.ndarray, sample_rate: int, low: int, high: int) -> np.ndarray:
    nyquist = float(sample_rate) / 2.0
    if low <= 0 or high >= nyquist or low >= high:
        raise ValueError(
            f"频带{low}-{high} Hz与采样率{sample_rate} Hz不兼容"
        )
    sos = signal.butter(
        4,
        [float(low) / nyquist, float(high) / nyquist],
        btype="bandpass",
        output="sos",
    )
    array = _finite_1d(values)
    # Production signals are three seconds long.  The fallback keeps this
    # standalone module defined for unusually short unit-test inputs.
    default_padlen = 3 * (2 * sos.shape[0] + 1)
    if array.size <= default_padlen:
        return np.asarray(signal.sosfilt(sos, array), dtype=np.float64)
    return np.asarray(signal.sosfiltfilt(sos, array), dtype=np.float64)


def _short_time_rms(values: np.ndarray, sample_rate: int) -> np.ndarray:
    array = _finite_1d(values)
    window = max(1, int(round(WINDOW_S * sample_rate)))
    hop = max(1, int(round(HOP_S * sample_rate)))
    if array.size < window:
        return np.array([math.sqrt(float(np.mean(array * array)))], dtype=np.float64)

    starts = np.arange(0, array.size - window + 1, hop, dtype=np.int64)
    squared = np.square(array, dtype=np.float64)
    cumulative = np.concatenate((np.zeros(1, dtype=np.float64), np.cumsum(squared)))
    mean_square = (cumulative[starts + window] - cumulative[starts]) / float(window)
    return np.sqrt(np.maximum(mean_square, 0.0))


def _rolling_median(values: np.ndarray, requested_size: int) -> np.ndarray:
    array = _finite_1d(values)
    size = min(int(requested_size), int(array.size))
    if size % 2 == 0:
        size = max(1, size - 1)
    if size <= 1:
        return array.copy()
    return np.asarray(ndimage.median_filter(array, size=size, mode="reflect"), dtype=np.float64)


def _analyse_band(values: np.ndarray, sample_rate: int, low: int, high: int) -> BandAnalysis:
    filtered = _bandpass(values, sample_rate, low, high)
    rms = _short_time_rms(filtered, sample_rate)
    background = _rolling_median(rms, LOCAL_BACKGROUND_FRAMES)
    eps = _relative_epsilon(rms)
    denominator = np.maximum(background, eps)
    ratio = np.clip(rms / denominator, 0.0, FEATURE_ABS_CLIP)

    local_absolute_deviation = np.abs(rms - background)
    local_mad = _rolling_median(local_absolute_deviation, LOCAL_BACKGROUND_FRAMES)
    # A small relative floor prevents a numerically flat background from
    # turning machine rounding into an enormous robust z-score.
    robust_scale = np.maximum(1.4826 * local_mad, 1.0e-3 * denominator)
    robust_z = np.clip((rms - background) / np.maximum(robust_scale, eps), -FEATURE_ABS_CLIP, FEATURE_ABS_CLIP)

    positive_log_ratio = np.maximum(
        np.log(np.maximum(ratio, np.finfo(np.float64).tiny)),
        0.0,
    )
    event_peak_indices, event_peak_heights = _event_peaks(robust_z)
    return BandAnalysis(
        rms=rms,
        local_background=background,
        local_ratio=ratio,
        robust_z=robust_z,
        positive_log_ratio=positive_log_ratio,
        event_peak_indices=event_peak_indices,
        event_peak_heights=event_peak_heights,
    )


def _event_peaks(robust_z: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    values = _finite_1d(robust_z)
    mask = values >= EVENT_Z_THRESHOLD
    if not np.any(mask):
        return np.array([], dtype=np.int64), np.array([], dtype=np.float64)

    padded = np.concatenate(([False], mask, [False]))
    starts = np.flatnonzero(np.diff(padded.astype(np.int8)) == 1)
    stops = np.flatnonzero(np.diff(padded.astype(np.int8)) == -1)
    peak_indices: list[int] = []
    peak_heights: list[float] = []
    for start, stop in zip(starts, stops):
        segment = values[start:stop]
        if segment.size == 0:
            continue
        local_index = int(np.argmax(segment))
        peak_indices.append(int(start + local_index))
        peak_heights.append(float(segment[local_index]))
    return np.asarray(peak_indices, dtype=np.int64), np.asarray(peak_heights, dtype=np.float64)


def _normalised_autocorrelation(values: np.ndarray) -> np.ndarray:
    array = _finite_1d(values)
    centred = array - float(np.mean(array))
    energy = float(np.dot(centred, centred))
    if energy <= _relative_epsilon(array) ** 2:
        return np.zeros(array.size, dtype=np.float64)
    nfft = 1 << int(math.ceil(math.log2(max(2, 2 * array.size - 1))))
    spectrum = np.fft.rfft(centred, n=nfft)
    autocorrelation = np.fft.irfft(spectrum * np.conj(spectrum), n=nfft)[: array.size]
    return np.asarray(autocorrelation / max(float(autocorrelation[0]), np.finfo(np.float64).tiny), dtype=np.float64)


def _acf_peak_and_lag(
    autocorrelation: np.ndarray,
    low_ms: int,
    high_ms: int,
) -> tuple[float, float]:
    low_index = max(1, int(math.ceil(low_ms / (HOP_S * 1000.0))))
    high_index = min(
        int(autocorrelation.size),
        int(math.floor(high_ms / (HOP_S * 1000.0))) + 1,
    )
    if high_index <= low_index:
        return 0.0, 0.0
    segment = np.asarray(autocorrelation[low_index:high_index], dtype=np.float64)
    peak_local = int(np.argmax(segment))
    peak = float(segment[peak_local])
    if not math.isfinite(peak) or peak <= 0.0:
        return 0.0, 0.0
    lag_ms = float((low_index + peak_local) * HOP_S * 1000.0)
    return _finite_scalar(peak), _finite_scalar(lag_ms)


def _modulation_metrics(values: np.ndarray) -> dict[str, float]:
    array = _finite_1d(values)
    if array.size < 4:
        return {
            "peak_frequency_hz": 0.0,
            "peak_div_median": 0.0,
            "peak_power_share": 0.0,
            "harmonic_power_share": 0.0,
            "spectral_entropy": 0.0,
        }

    centred = array - float(np.mean(array))
    if float(np.dot(centred, centred)) <= _relative_epsilon(array) ** 2:
        return {
            "peak_frequency_hz": 0.0,
            "peak_div_median": 0.0,
            "peak_power_share": 0.0,
            "harmonic_power_share": 0.0,
            "spectral_entropy": 0.0,
        }

    envelope_sample_rate = 1.0 / HOP_S
    windowed = centred * np.hanning(array.size)
    power = np.abs(np.fft.rfft(windowed)) ** 2
    frequencies = np.fft.rfftfreq(array.size, d=HOP_S)
    mask = (frequencies >= MODULATION_LOW_HZ) & (frequencies <= MODULATION_HIGH_HZ)
    band_power = np.asarray(power[mask], dtype=np.float64)
    band_frequencies = np.asarray(frequencies[mask], dtype=np.float64)
    total = float(np.sum(band_power))
    if band_power.size == 0 or total <= _relative_epsilon(power):
        return {
            "peak_frequency_hz": 0.0,
            "peak_div_median": 0.0,
            "peak_power_share": 0.0,
            "harmonic_power_share": 0.0,
            "spectral_entropy": 0.0,
        }

    peak_index = int(np.argmax(band_power))
    peak_frequency = float(band_frequencies[peak_index])
    peak_power = float(band_power[peak_index])
    median_power = float(np.median(band_power))
    frequency_resolution = float(envelope_sample_rate / array.size)

    peak_neighbourhood = np.abs(band_frequencies - peak_frequency) <= frequency_resolution * 1.01
    peak_share = float(np.sum(band_power[peak_neighbourhood]) / total)

    harmonic_mask = np.zeros(band_power.size, dtype=bool)
    for harmonic in range(1, 5):
        target = harmonic * peak_frequency
        if target > MODULATION_HIGH_HZ:
            break
        harmonic_mask |= np.abs(band_frequencies - target) <= frequency_resolution * 1.01
    harmonic_share = float(np.sum(band_power[harmonic_mask]) / total)

    probabilities = band_power / total
    if probabilities.size <= 1:
        entropy = 0.0
    else:
        entropy = float(
            -np.sum(probabilities * np.log(probabilities + np.finfo(np.float64).tiny))
            / math.log(probabilities.size)
        )

    return {
        "peak_frequency_hz": _finite_scalar(peak_frequency),
        "peak_div_median": _safe_ratio(peak_power, median_power, band_power),
        "peak_power_share": _finite_scalar(peak_share),
        "harmonic_power_share": _finite_scalar(harmonic_share),
        "spectral_entropy": _finite_scalar(entropy),
    }


def _event_interval_metrics(analysis: BandAnalysis) -> dict[str, float]:
    indices = np.asarray(analysis.event_peak_indices, dtype=np.int64)
    heights = _finite_1d(analysis.event_peak_heights) if analysis.event_peak_heights.size else np.array([], dtype=np.float64)
    if indices.size < 2:
        interval_median_ms = 0.0
        interval_cv = 0.0
        repeat_fraction = 0.0
    else:
        intervals_ms = np.diff(indices).astype(np.float64) * HOP_S * 1000.0
        interval_median_ms = float(np.median(intervals_ms))
        interval_cv = _safe_ratio(float(np.std(intervals_ms)), float(np.mean(intervals_ms)), intervals_ms)
        if interval_median_ms <= 0.0:
            repeat_fraction = 0.0
        else:
            repeat_fraction = float(
                np.mean(np.abs(intervals_ms - interval_median_ms) <= 0.10 * interval_median_ms)
            )

    if heights.size < 2:
        height_cv = 0.0
    else:
        height_cv = _safe_ratio(float(np.std(heights)), float(np.mean(heights)), heights)
    return {
        "event_interval_median_ms": _finite_scalar(interval_median_ms),
        "event_interval_cv": _finite_scalar(interval_cv),
        "event_interval_repeat_fraction_10pct": _finite_scalar(repeat_fraction),
        "event_height_cv": _finite_scalar(height_cv),
    }


def _block_periodicity(values: np.ndarray, global_peak_frequency_hz: float) -> tuple[float, float]:
    array = _finite_1d(values)
    if global_peak_frequency_hz <= 0.0 or array.size < 12:
        return 0.0, 0.0

    blocks = np.array_split(array, 3)
    block_frequencies: list[float] = []
    present = 0
    tolerance_hz = max(1.0, 0.10 * global_peak_frequency_hz)
    for block in blocks:
        metrics = _modulation_metrics(block)
        frequency = float(metrics["peak_frequency_hz"])
        prominence = float(metrics["peak_div_median"])
        block_frequencies.append(frequency)
        if (
            prominence >= BLOCK_PEAK_DIV_MEDIAN_MIN
            and abs(frequency - global_peak_frequency_hz) <= tolerance_hz
        ):
            present += 1

    frequencies = np.asarray(block_frequencies, dtype=np.float64)
    median_frequency = float(np.median(frequencies))
    mad_hz = float(np.median(np.abs(frequencies - median_frequency)))
    return _finite_scalar(mad_hz), _finite_scalar(present / 3.0)


def _longest_event_ms(robust_z: np.ndarray) -> float:
    mask = _finite_1d(robust_z) >= EVENT_Z_THRESHOLD
    if not np.any(mask):
        return 0.0
    padded = np.concatenate(([False], mask, [False]))
    starts = np.flatnonzero(np.diff(padded.astype(np.int8)) == 1)
    stops = np.flatnonzero(np.diff(padded.astype(np.int8)) == -1)
    longest_frames = int(np.max(stops - starts))
    return _finite_scalar((WINDOW_S + max(0, longest_frames - 1) * HOP_S) * 1000.0)


def _top_n_mean(values: np.ndarray, n: int) -> float:
    array = _finite_1d(values)
    count = min(max(1, int(n)), int(array.size))
    if count == array.size:
        return _finite_scalar(float(np.mean(array)))
    partitioned = np.partition(array, array.size - count)
    return _finite_scalar(float(np.mean(partitioned[-count:])))


def _band_features(
    analysis: BandAnalysis,
    signal_duration_s: float,
) -> dict[str, float]:
    ratio = analysis.local_ratio
    robust_z = analysis.robust_z
    rms = analysis.rms
    event_count = int(analysis.event_peak_indices.size)
    global_ratio = _safe_ratio(float(np.max(rms)), float(np.median(rms)), rms)

    output: dict[str, float] = {
        "local_ratio_max": _finite_scalar(float(np.max(ratio))),
        "local_ratio_p99": _finite_scalar(float(np.percentile(ratio, 99))),
        "local_ratio_top5_mean": _top_n_mean(ratio, 5),
        "global_ratio_max": global_ratio,
        "local_robust_z_max": _finite_scalar(float(np.max(robust_z))),
        "local_robust_z_p99": _finite_scalar(float(np.percentile(robust_z, 99))),
        "z3_frame_fraction": _finite_scalar(float(np.mean(robust_z >= EVENT_Z_THRESHOLD))),
        "z3_event_rate_hz": _finite_scalar(event_count / max(signal_duration_s, HOP_S)),
        "z3_longest_event_ms": _longest_event_ms(robust_z),
    }

    autocorrelation = _normalised_autocorrelation(analysis.positive_log_ratio)
    for low_ms, high_ms in ACF_LAG_RANGES_MS:
        peak, lag_ms = _acf_peak_and_lag(autocorrelation, low_ms, high_ms)
        output[f"acf_{low_ms}_{high_ms}ms_peak"] = peak
        output[f"acf_{low_ms}_{high_ms}ms_peak_lag_ms"] = lag_ms

    modulation = _modulation_metrics(analysis.positive_log_ratio)
    output["mod_1_45hz_peak_frequency_hz"] = modulation["peak_frequency_hz"]
    output["mod_1_45hz_peak_div_median"] = modulation["peak_div_median"]
    output["mod_1_45hz_peak_power_share"] = modulation["peak_power_share"]
    output["mod_1_45hz_harmonic_power_share"] = modulation["harmonic_power_share"]
    output["mod_1_45hz_spectral_entropy"] = modulation["spectral_entropy"]
    output.update(_event_interval_metrics(analysis))

    block_mad_hz, block_presence = _block_periodicity(
        analysis.positive_log_ratio,
        modulation["peak_frequency_hz"],
    )
    output["block_peak_frequency_mad_hz"] = block_mad_hz
    output["block_periodic_presence_fraction"] = block_presence

    if tuple(output.keys()) != BAND_FEATURE_SUFFIXES:
        missing = sorted(set(BAND_FEATURE_SUFFIXES) - set(output))
        extra = sorted(set(output) - set(BAND_FEATURE_SUFFIXES))
        raise RuntimeError(f"频带特征schema不一致，missing={missing}, extra={extra}")
    return output


def _periodic_peak_fraction(local_ratio: np.ndarray) -> float:
    ratio = _finite_1d(local_ratio)
    minimum_distance = max(1, int(round(WINDOW_S / HOP_S)))
    peak_indices, _ = signal.find_peaks(
        ratio,
        distance=minimum_distance,
        prominence=0.02,
    )
    if peak_indices.size == 0:
        return 0.0
    return _finite_scalar(float(np.mean(ratio[peak_indices] > PERIODIC_PEAK_RATIO_THRESHOLD)))


def _spearman_finite(left: np.ndarray, right: np.ndarray) -> float:
    x = _finite_1d(left)
    y = _finite_1d(right)
    count = min(int(x.size), int(y.size))
    if count < 2:
        return 0.0
    x = x[:count]
    y = y[:count]
    x_rank = stats.rankdata(x)
    y_rank = stats.rankdata(y)
    if float(np.std(x_rank)) == 0.0 or float(np.std(y_rank)) == 0.0:
        return 0.0
    return _finite_scalar(float(np.corrcoef(x_rank, y_rank)[0, 1]))


def extract_transient_periodic_indicators(
    data: np.ndarray,
    sample_rate: int,
) -> dict[str, float]:
    """Extract the fixed 260-feature transient/periodic candidate pool.

    Parameters
    ----------
    data:
        One direction of one vibration recording.  A constant input-amplitude
        scale does not change the returned features.
    sample_rate:
        Sampling rate in hertz.  It must support the highest 24 kHz band.
    """

    if int(sample_rate) != sample_rate or int(sample_rate) <= 0:
        raise ValueError(f"采样率无效: {sample_rate!r}")
    rate = int(sample_rate)
    if rate / 2.0 <= max(high for _, high in TRANSIENT_PERIODIC_BANDS):
        raise ValueError(f"采样率{rate} Hz无法覆盖24 kHz候选频带")

    values = _finite_1d(data)
    if values.size < max(8, int(round(WINDOW_S * rate))):
        raise ValueError("振动信号长度不足一个20 ms分析窗")
    centred = values - float(np.mean(values))
    duration = float(values.size / rate)

    analyses: dict[tuple[int, int], BandAnalysis] = {}
    result: dict[str, float] = {}
    for low, high in TRANSIENT_PERIODIC_BANDS:
        analysis = _analyse_band(centred, rate, low, high)
        analyses[(low, high)] = analysis
        prefix = _band_prefix(low, high)
        for suffix, value in _band_features(analysis, duration).items():
            result[f"{prefix}_{suffix}"] = _finite_scalar(value)

    low_band = analyses[(2000, 4000)]
    high_band = analyses[(4000, 6500)]
    periodic_peak_fraction = _periodic_peak_fraction(low_band.local_ratio)
    periodic_peak_candidate = float(
        periodic_peak_fraction >= PERIODIC_PEAK_FRACTION_THRESHOLD
    )
    result["time_bp_2000_4000_periodic_peak_gt_1p372_fraction"] = periodic_peak_fraction
    result["time_bp_2000_4000_periodic_peak_gt_1p372_fraction_ge_0p25"] = periodic_peak_candidate

    high_local_max = float(np.max(high_band.local_ratio))
    low_global_max = _safe_ratio(
        float(np.max(low_band.rms)),
        float(np.median(low_band.rms)),
        low_band.rms,
    )
    result["time_joint_4000_6500_local_2000_4000_global_min"] = _finite_scalar(
        min(high_local_max, low_global_max)
    )
    result["time_joint_4000_6500_local_2000_4000_global_product_excess"] = _finite_scalar(
        max(high_local_max - 1.0, 0.0) * max(low_global_max - 1.0, 0.0)
    )
    count = min(int(high_band.robust_z.size), int(low_band.robust_z.size))
    same_window_minimum = np.minimum(
        high_band.robust_z[:count],
        low_band.robust_z[:count],
    )
    result["time_joint_4000_6500_2000_4000_same_window_robust_z_min_max"] = _finite_scalar(
        float(np.max(same_window_minimum)) if same_window_minimum.size else 0.0
    )
    result["time_joint_4000_6500_2000_4000_energy_series_spearman"] = _spearman_finite(
        high_band.rms,
        low_band.rms,
    )
    result[
        "time_joint_rule_4000_6500_local_ge_1p372_and_2000_4000_global_ge_1p496"
    ] = float(
        high_local_max >= PERIODIC_PEAK_RATIO_THRESHOLD
        and low_global_max >= JOINT_GLOBAL_RATIO_THRESHOLD
    )
    result[
        "time_joint_rule_4000_6500_local_ge_1p372_and_2000_4000_peak_fraction_ge_0p25"
    ] = float(
        high_local_max >= PERIODIC_PEAK_RATIO_THRESHOLD
        and periodic_peak_candidate >= 1.0
    )

    expected = expected_feature_names()
    if tuple(result.keys()) != expected:
        missing = sorted(set(expected) - set(result))
        extra = sorted(set(result) - set(expected))
        raise RuntimeError(f"特征schema不一致，missing={missing}, extra={extra}")
    if len(result) != EXPECTED_FEATURE_COUNT:
        raise RuntimeError(
            f"特征数量异常: {len(result)} != {EXPECTED_FEATURE_COUNT}"
        )
    for name, value in result.items():
        if not math.isfinite(float(value)):
            raise RuntimeError(f"特征{name}不是有限数: {value!r}")
    return result


def add_transient_periodic_indicators(
    data: np.ndarray,
    sample_rate: int,
    out: MutableMapping[str, float],
) -> None:
    """Append this module's features to an existing indicator dictionary."""

    features = extract_transient_periodic_indicators(data, sample_rate)
    collisions = sorted(set(out).intersection(features))
    if collisions:
        raise KeyError(f"新增特征名与现有特征冲突: {collisions[:5]}")
    out.update(features)


__all__ = [
    "ACF_LAG_RANGES_MS",
    "BAND_FEATURE_SUFFIXES",
    "EXPECTED_FEATURE_COUNT",
    "HOP_S",
    "JOINT_GLOBAL_RATIO_THRESHOLD",
    "LOCAL_BACKGROUND_FRAMES",
    "PERIODIC_PEAK_FRACTION_THRESHOLD",
    "PERIODIC_PEAK_RATIO_THRESHOLD",
    "SPECIAL_FEATURE_NAMES",
    "TRANSIENT_PERIODIC_BANDS",
    "WINDOW_S",
    "add_transient_periodic_indicators",
    "expected_feature_names",
    "extract_transient_periodic_indicators",
]
