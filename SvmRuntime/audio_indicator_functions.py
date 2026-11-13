# -*- coding: utf-8 -*-
"""Audio time-domain and frequency-domain indicator functions.

指标列表：
1. 基础时域指标
   - duration_s
   - time_mean / time_median / time_std / time_rms
   - time_abs_mean / time_abs_median / time_abs_p90 / time_abs_p95 / time_abs_p99
   - time_abs_peak / time_peak_to_peak / time_zero_crossing_rate
   - time_crest_factor / time_shape_factor / time_impulse_factor / time_clearance_factor
   - time_kurtosis / time_skew

2. 差分、包络、短时帧指标
   - time_diff1_*：一阶差分的基础统计指标
   - time_diff2_*：二阶差分的基础统计指标
   - envelope_*：Hilbert 包络去均值后的基础统计指标
   - time_frame_{rms,abs_mean,peak,zcr}_{mean,std,cv,median,p90,p95,max,max_div_median}
   - time_diff1_frame_{rms,abs_mean,peak,zcr}_{mean,std,cv,median,p90,p95,max,max_div_median}
   - envelope_frame_{rms,abs_mean,peak,zcr}_{mean,std,cv,median,p90,p95,max,max_div_median}
   - *_frame_peak_div_rms_median / *_frame_peak_div_rms_p95

3. 带通时域与包络调制指标
   - time_bp_{low}_{high}_*：带通后信号的基础统计指标
   - time_bp_{low}_{high}_env_*：带通后包络的基础统计指标
   - time_bp_{low}_{high}_env_modulation_index
   - 使用频带：20-200, 200-800, 800-2000, 2000-5000, 5000-10000, 10000-20000 Hz

4. 整体频谱指标，FFT 与 Welch 各一套
   - spec_*：整段 FFT 单边幅值谱
   - welch_*：Welch 幅值谱
   - *_median_all / *_mean_all / *_rms_all / *_p90_all / *_p95_all / *_p99_all
   - *_peak_all / *_power_total
   - *_top1_amp / *_top5_amp_mean / *_top10_amp_mean
   - *_power_top5_share / *_power_top10_share / *_power_top20_share
   - *_centroid_hz / *_bandwidth_hz
   - *_rolloff50_hz / *_rolloff85_hz / *_rolloff95_hz
   - *_entropy / *_flatness / *_skew_power / *_kurtosis_power / *_peak_frequency_hz

5. 频带指标，FFT 与 Welch 各一套
   - band_{low}_{high}_{median,mean,rms,p90,p95,peak,energy,peak_div_median}
   - welch_band_{low}_{high}_{median,mean,rms,p90,p95,peak,energy,peak_div_median}
   - 使用频带：
     0-100, 0-200, 100-300, 200-500, 300-450, 450-600,
     500-1000, 550-650, 600-850, 850-900, 900-950, 950-1000,
     1000-1500, 1000-2000, 1500-2500, 2000-3000, 2000-4000,
     2000-12000, 2300-2600, 3000-3600, 3400-3900,
     4000-6000, 4000-8000, 4800-5600, 5600-6500, 6500-8000,
     8000-10000, 8000-12000, 8500-8700, 9000-9800,
     10000-12000, 12000-16000, 12000-18000, 16000-20000,
     18000-25600 Hz

6. 频带比值指标
   - ratio_band_{high_band}_{stat}_div_band_{low_band}_{stat}
   - 包括 2-4k/0-2k、4-8k/0-2k、8-12k/0-2k、12-18k/0-2k、
     18-25.6k/0-2k、900-950/500-1000、2300-2600/2000-4000、
     3400-3900/2000-4000、8500-8700/8000-12000、9000-9800/8000-12000

7. STFT 时频动态指标
   - stft_{low}_{high}_power_{mean,std,cv,median,p90,p95,max,max_div_median,temporal_entropy}
   - ratio_stft_{high_band}_power_mean_div_0_200
   - ratio_stft_{high_band}_power_mean_div_200_800
   - 使用频带：0-200, 200-800, 800-2000, 2000-4000, 4000-6000,
     6000-8000, 8000-12000, 12000-18000, 18000-24000 Hz

8. 自相关指标
   - acf_{low}_{high}ms_peak
   - acf_{low}_{high}ms_peak_lag_ms
   - acf_{low}_{high}ms_mean
   - acf_{low}_{high}ms_std
   - 使用延迟范围：1-5ms, 5-20ms, 20-80ms, 80-200ms
"""

from __future__ import annotations

import argparse
import csv
import math
from pathlib import Path

import numpy as np
import soundfile as sf
from scipy import signal, stats

import transient_periodic_features


BANDS = [
    (0, 100),
    (0, 200),
    (100, 300),
    (200, 500),
    (300, 450),
    (450, 600),
    (500, 1000),
    (550, 650),
    (600, 850),
    (850, 900),
    (900, 950),
    (950, 1000),
    (1000, 1500),
    (1000, 2000),
    (1500, 2500),
    (2000, 3000),
    (2000, 4000),
    (2000, 12000),
    (2300, 2600),
    (3000, 3600),
    (3400, 3900),
    (4000, 6000),
    (4000, 8000),
    (4800, 5600),
    (5600, 6500),
    (6500, 8000),
    (8000, 10000),
    (8000, 12000),
    (8500, 8700),
    (9000, 9800),
    (10000, 12000),
    (12000, 16000),
    (12000, 18000),
    (16000, 20000),
    (18000, 25600),
]

TIME_BANDS = [
    (20, 200),
    (200, 800),
    (800, 2000),
    (2000, 5000),
    (5000, 10000),
    (10000, 20000),
]

STFT_BANDS = [
    (0, 200),
    (200, 800),
    (800, 2000),
    (2000, 4000),
    (4000, 6000),
    (6000, 8000),
    (8000, 12000),
    (12000, 18000),
    (18000, 24000),
]

RATIO_PAIRS = [
    ("band_2000_4000_median", "band_0_2000_median"),
    ("band_4000_8000_median", "band_0_2000_median"),
    ("band_8000_12000_median", "band_0_2000_median"),
    ("band_12000_18000_median", "band_0_2000_median"),
    ("band_18000_25600_median", "band_0_2000_median"),
    ("band_2000_4000_energy", "band_0_2000_energy"),
    ("band_4000_8000_energy", "band_0_2000_energy"),
    ("band_8000_12000_energy", "band_0_2000_energy"),
    ("band_12000_18000_energy", "band_0_2000_energy"),
    ("band_18000_25600_energy", "band_0_2000_energy"),
    ("band_900_950_median", "band_500_1000_median"),
    ("band_2300_2600_peak", "band_2000_4000_median"),
    ("band_3400_3900_peak", "band_2000_4000_median"),
    ("band_8500_8700_peak", "band_8000_12000_median"),
    ("band_9000_9800_peak", "band_8000_12000_median"),
]


def safe_divide(numerator: float, denominator: float) -> float:
    return float(numerator / (denominator + np.finfo(np.float64).tiny))


def finite_1d(values: np.ndarray) -> np.ndarray:
    values = np.asarray(values, dtype=np.float64).reshape(-1)
    return values[np.isfinite(values)]


def read_wav_mono(path: Path) -> tuple[np.ndarray, int]:
    data, sample_rate = sf.read(path, always_2d=True)
    if data.size == 0:
        raise ValueError(f"empty WAV file: {path}")
    mono = data[:, 0].astype(np.float64, copy=False)
    return np.nan_to_num(mono, copy=False), int(sample_rate)


def centered_signal(data: np.ndarray) -> np.ndarray:
    data = finite_1d(data)
    return data - np.mean(data)


def duration_s(data: np.ndarray, sample_rate: int) -> float:
    return float(len(data) / sample_rate)


def mean_value(data: np.ndarray) -> float:
    return float(np.mean(finite_1d(data)))


def std_value(values: np.ndarray) -> float:
    return float(np.std(finite_1d(values)))


def rms_value(values: np.ndarray) -> float:
    values = finite_1d(values)
    return float(np.sqrt(np.mean(values**2)))


def abs_mean(values: np.ndarray) -> float:
    return float(np.mean(np.abs(finite_1d(values))))


def abs_median(values: np.ndarray) -> float:
    return float(np.median(np.abs(finite_1d(values))))


def abs_percentile(values: np.ndarray, percentile: float) -> float:
    return float(np.percentile(np.abs(finite_1d(values)), percentile))


def abs_peak(values: np.ndarray) -> float:
    return float(np.max(np.abs(finite_1d(values))))


def peak_to_peak(data: np.ndarray) -> float:
    return float(np.ptp(finite_1d(data)))


def crest_factor(values: np.ndarray) -> float:
    return safe_divide(abs_peak(values), rms_value(values))


def shape_factor(values: np.ndarray) -> float:
    return safe_divide(rms_value(values), abs_mean(values))


def impulse_factor(values: np.ndarray) -> float:
    return safe_divide(abs_peak(values), abs_mean(values))


def clearance_factor(values: np.ndarray) -> float:
    values = finite_1d(values)
    sqrt_abs_mean = float(np.mean(np.sqrt(np.abs(values) + np.finfo(np.float64).tiny)))
    return safe_divide(abs_peak(values), sqrt_abs_mean**2)


def skewness(values: np.ndarray) -> float:
    return float(stats.skew(finite_1d(values), bias=False))


def kurtosis_value(values: np.ndarray) -> float:
    return float(stats.kurtosis(finite_1d(values), fisher=False, bias=False))


def zero_crossing_rate(values: np.ndarray) -> float:
    values = finite_1d(values)
    if values.size < 2:
        return math.nan
    return float(np.mean(np.diff(np.signbit(values)) != 0))


def whole_spectrum(data: np.ndarray, sample_rate: int) -> tuple[np.ndarray, np.ndarray]:
    centered = centered_signal(data)
    window = np.hanning(centered.size)
    coherent_gain = float(window.mean())
    freqs = np.fft.rfftfreq(centered.size, d=1.0 / sample_rate)
    amp = np.abs(np.fft.rfft(centered * window)) / (centered.size * coherent_gain)
    if amp.size > 2:
        amp[1:-1] *= 2.0
    return freqs, amp


def welch_amplitude(data: np.ndarray, sample_rate: int) -> tuple[np.ndarray, np.ndarray]:
    centered = centered_signal(data)
    nperseg = min(8192, centered.size)
    freqs, power = signal.welch(
        centered,
        fs=sample_rate,
        window="hann",
        nperseg=nperseg,
        noverlap=nperseg // 2,
        detrend=False,
        scaling="spectrum",
    )
    return freqs, np.sqrt(np.maximum(power, 0.0))


def spectrum_positive(freqs: np.ndarray, amp: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    mask = freqs > 0
    return freqs[mask], amp[mask]


def spectrum_power(amp: np.ndarray) -> np.ndarray:
    return np.asarray(amp, dtype=np.float64) ** 2


def spectrum_median_all(amp: np.ndarray) -> float:
    return float(np.median(amp))


def spectrum_mean_all(amp: np.ndarray) -> float:
    return float(np.mean(amp))


def spectrum_rms_all(amp: np.ndarray) -> float:
    return float(np.sqrt(np.mean(spectrum_power(amp))))


def spectrum_percentile_all(amp: np.ndarray, percentile: float) -> float:
    return float(np.percentile(amp, percentile))


def spectrum_peak_all(amp: np.ndarray) -> float:
    return float(np.max(amp))


def spectrum_power_total(amp: np.ndarray) -> float:
    return float(np.sum(spectrum_power(amp)))


def spectrum_top1_amp(amp: np.ndarray) -> float:
    return float(np.sort(amp)[::-1][0])


def spectrum_topn_amp_mean(amp: np.ndarray, n: int) -> float:
    return float(np.mean(np.sort(amp)[::-1][:n]))


def spectrum_power_topn_share(amp: np.ndarray, n: int) -> float:
    power = np.sort(spectrum_power(amp))[::-1]
    return safe_divide(float(np.sum(power[:n])), float(np.sum(power)))


def spectrum_centroid_hz(freqs: np.ndarray, amp: np.ndarray) -> float:
    f, a = spectrum_positive(freqs, amp)
    power = spectrum_power(a)
    total = float(np.sum(power))
    return safe_divide(float(np.sum(f * power)), total)


def spectrum_bandwidth_hz(freqs: np.ndarray, amp: np.ndarray) -> float:
    f, a = spectrum_positive(freqs, amp)
    power = spectrum_power(a)
    total = float(np.sum(power))
    centroid = spectrum_centroid_hz(freqs, amp)
    return float(np.sqrt(safe_divide(float(np.sum(((f - centroid) ** 2) * power)), total)))


def spectrum_rolloff_hz(freqs: np.ndarray, amp: np.ndarray, share: float) -> float:
    f, a = spectrum_positive(freqs, amp)
    power = spectrum_power(a)
    total = float(np.sum(power))
    if total <= 0:
        return math.nan
    cumulative = np.cumsum(power)
    idx = min(int(np.searchsorted(cumulative, share * total)), f.size - 1)
    return float(f[idx])


def spectrum_entropy(amp: np.ndarray) -> float:
    power = spectrum_power(amp)
    total = float(np.sum(power))
    if total <= 0:
        return math.nan
    weights = power / total
    eps = np.finfo(np.float64).tiny
    return float(-np.sum(weights * np.log(weights + eps)) / np.log(weights.size))


def spectrum_flatness(amp: np.ndarray) -> float:
    amp = np.asarray(amp, dtype=np.float64)
    eps = np.finfo(np.float64).tiny
    return float(np.exp(np.mean(np.log(amp + eps))) / (np.mean(amp) + eps))


def spectrum_skew_power(amp: np.ndarray) -> float:
    return float(stats.skew(spectrum_power(amp), bias=False))


def spectrum_kurtosis_power(amp: np.ndarray) -> float:
    return float(stats.kurtosis(spectrum_power(amp), fisher=False, bias=False))


def spectrum_peak_frequency_hz(freqs: np.ndarray, amp: np.ndarray) -> float:
    f, a = spectrum_positive(freqs, amp)
    return float(f[int(np.argmax(a))])


def band_values(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> np.ndarray:
    mask = (freqs >= low) & (freqs < high)
    return np.asarray(values, dtype=np.float64)[mask]


def band_median(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> float:
    band = band_values(freqs, values, low, high)
    return float(np.median(band)) if band.size else math.nan


def band_mean(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> float:
    band = band_values(freqs, values, low, high)
    return float(np.mean(band)) if band.size else math.nan


def band_rms(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> float:
    band = band_values(freqs, values, low, high)
    return float(np.sqrt(np.mean(band**2))) if band.size else math.nan


def band_percentile(freqs: np.ndarray, values: np.ndarray, low: float, high: float, percentile: float) -> float:
    band = band_values(freqs, values, low, high)
    return float(np.percentile(band, percentile)) if band.size else math.nan


def band_peak(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> float:
    band = band_values(freqs, values, low, high)
    return float(np.max(band)) if band.size else math.nan


def band_energy(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> float:
    band = band_values(freqs, values, low, high)
    return float(np.sum(band**2)) if band.size else math.nan


def band_peak_div_median(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> float:
    return safe_divide(band_peak(freqs, values, low, high), band_median(freqs, values, low, high))


def frame_values(values: np.ndarray, sample_rate: int, frame_s: float = 0.05, hop_s: float = 0.025) -> np.ndarray:
    values = finite_1d(values)
    frame_size = max(8, int(round(frame_s * sample_rate)))
    hop = max(1, int(round(hop_s * sample_rate)))
    if values.size < frame_size:
        return values.reshape(1, -1)
    starts = np.arange(0, values.size - frame_size + 1, hop)
    return np.stack([values[start : start + frame_size] for start in starts])


def frame_rms_series(frames: np.ndarray) -> np.ndarray:
    return np.sqrt(np.mean(frames**2, axis=1))


def frame_abs_mean_series(frames: np.ndarray) -> np.ndarray:
    return np.mean(np.abs(frames), axis=1)


def frame_peak_series(frames: np.ndarray) -> np.ndarray:
    return np.max(np.abs(frames), axis=1)


def frame_zcr_series(frames: np.ndarray) -> np.ndarray:
    return np.mean(np.diff(np.signbit(frames), axis=1), axis=1)


def series_mean(values: np.ndarray) -> float:
    return float(np.mean(finite_1d(values)))


def series_std(values: np.ndarray) -> float:
    return float(np.std(finite_1d(values)))


def series_cv(values: np.ndarray) -> float:
    return safe_divide(series_std(values), series_mean(values))


def series_median(values: np.ndarray) -> float:
    return float(np.median(finite_1d(values)))


def series_percentile(values: np.ndarray, percentile: float) -> float:
    return float(np.percentile(finite_1d(values), percentile))


def series_max(values: np.ndarray) -> float:
    return float(np.max(finite_1d(values)))


def series_max_div_median(values: np.ndarray) -> float:
    return safe_divide(series_max(values), series_median(values))


def frame_peak_div_rms_series(frames: np.ndarray) -> np.ndarray:
    return frame_peak_series(frames) / (frame_rms_series(frames) + np.finfo(np.float64).tiny)


def first_difference(values: np.ndarray) -> np.ndarray:
    values = finite_1d(values)
    return np.diff(values, prepend=values[0])


def second_difference(values: np.ndarray) -> np.ndarray:
    return first_difference(first_difference(values))


def envelope_signal(values: np.ndarray) -> np.ndarray:
    values = finite_1d(values)
    envelope = np.abs(signal.hilbert(values))
    return envelope - np.mean(envelope)


def bandpass_filter(values: np.ndarray, sample_rate: int, low: float, high: float) -> np.ndarray:
    nyq = sample_rate / 2.0
    high = min(high, nyq * 0.98)
    low = max(low, 1.0)
    if low >= high:
        return finite_1d(values)
    sos = signal.butter(4, [low / nyq, high / nyq], btype="bandpass", output="sos")
    return signal.sosfiltfilt(sos, finite_1d(values))


def envelope_modulation_index(values: np.ndarray) -> float:
    envelope = np.abs(signal.hilbert(finite_1d(values)))
    return safe_divide(float(np.std(envelope)), float(np.mean(envelope)))


def autocorr_normalized(values: np.ndarray) -> np.ndarray:
    values = finite_1d(values) - np.mean(values)
    nfft = 1 << int(np.ceil(np.log2(values.size * 2 - 1)))
    spectrum = np.fft.rfft(values, n=nfft)
    acf = np.fft.irfft(spectrum * np.conj(spectrum), n=nfft)[: values.size]
    return acf / (acf[0] + np.finfo(np.float64).tiny)


def acf_segment(values: np.ndarray, sample_rate: int, low_ms: float, high_ms: float) -> tuple[np.ndarray, int]:
    acf = autocorr_normalized(values)
    low = max(1, int(round(low_ms * sample_rate / 1000.0)))
    high = min(acf.size, int(round(high_ms * sample_rate / 1000.0)))
    return acf[low:high], low


def acf_peak(values: np.ndarray, sample_rate: int, low_ms: float, high_ms: float) -> float:
    segment, _ = acf_segment(values, sample_rate, low_ms, high_ms)
    return float(np.max(segment)) if segment.size else math.nan


def acf_peak_lag_ms(values: np.ndarray, sample_rate: int, low_ms: float, high_ms: float) -> float:
    segment, start = acf_segment(values, sample_rate, low_ms, high_ms)
    if not segment.size:
        return math.nan
    return float((start + int(np.argmax(segment))) * 1000.0 / sample_rate)


def acf_mean(values: np.ndarray, sample_rate: int, low_ms: float, high_ms: float) -> float:
    segment, _ = acf_segment(values, sample_rate, low_ms, high_ms)
    return float(np.mean(segment)) if segment.size else math.nan


def acf_std(values: np.ndarray, sample_rate: int, low_ms: float, high_ms: float) -> float:
    segment, _ = acf_segment(values, sample_rate, low_ms, high_ms)
    return float(np.std(segment)) if segment.size else math.nan


def stft_power(data: np.ndarray, sample_rate: int) -> tuple[np.ndarray, np.ndarray]:
    centered = centered_signal(data)
    nperseg = min(4096, max(512, int(round(0.08 * sample_rate))))
    freqs, _, zxx = signal.stft(
        centered,
        fs=sample_rate,
        window="hann",
        nperseg=nperseg,
        noverlap=nperseg // 2,
        boundary=None,
        padded=False,
    )
    return freqs, np.abs(zxx) ** 2


def stft_band_power_series(freqs: np.ndarray, power: np.ndarray, low: float, high: float) -> np.ndarray:
    mask = (freqs >= low) & (freqs < high)
    if not np.any(mask):
        return np.array([], dtype=np.float64)
    return np.sum(power[mask, :], axis=0)


def temporal_entropy(series: np.ndarray) -> float:
    series = finite_1d(series)
    total = float(np.sum(series))
    if total <= 0 or series.size <= 1:
        return math.nan
    eps = np.finfo(np.float64).tiny
    probs = series / (total + eps)
    return float(-np.sum(probs * np.log(probs + eps)) / np.log(series.size))


def add_distribution_indicators(prefix: str, values: np.ndarray, out: dict[str, float]) -> None:
    out[f"{prefix}_mean"] = mean_value(values)
    out[f"{prefix}_median"] = series_median(values)
    out[f"{prefix}_std"] = std_value(values)
    out[f"{prefix}_rms"] = rms_value(values)
    out[f"{prefix}_abs_mean"] = abs_mean(values)
    out[f"{prefix}_abs_median"] = abs_median(values)
    out[f"{prefix}_abs_p90"] = abs_percentile(values, 90)
    out[f"{prefix}_abs_p95"] = abs_percentile(values, 95)
    out[f"{prefix}_abs_p99"] = abs_percentile(values, 99)
    out[f"{prefix}_abs_peak"] = abs_peak(values)
    out[f"{prefix}_crest_factor"] = crest_factor(values)
    out[f"{prefix}_shape_factor"] = shape_factor(values)
    out[f"{prefix}_impulse_factor"] = impulse_factor(values)
    out[f"{prefix}_clearance_factor"] = clearance_factor(values)
    out[f"{prefix}_kurtosis"] = kurtosis_value(values)
    out[f"{prefix}_skew"] = skewness(values)


def add_frame_indicators(prefix: str, values: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    frames = frame_values(values, sample_rate)
    series_map = {
        "rms": frame_rms_series(frames),
        "abs_mean": frame_abs_mean_series(frames),
        "peak": frame_peak_series(frames),
        "zcr": frame_zcr_series(frames),
    }
    for name, series in series_map.items():
        out[f"{prefix}_frame_{name}_mean"] = series_mean(series)
        out[f"{prefix}_frame_{name}_std"] = series_std(series)
        out[f"{prefix}_frame_{name}_cv"] = series_cv(series)
        out[f"{prefix}_frame_{name}_median"] = series_median(series)
        out[f"{prefix}_frame_{name}_p90"] = series_percentile(series, 90)
        out[f"{prefix}_frame_{name}_p95"] = series_percentile(series, 95)
        out[f"{prefix}_frame_{name}_max"] = series_max(series)
        out[f"{prefix}_frame_{name}_max_div_median"] = series_max_div_median(series)
    peak_div_rms = frame_peak_div_rms_series(frames)
    out[f"{prefix}_frame_peak_div_rms_median"] = series_median(peak_div_rms)
    out[f"{prefix}_frame_peak_div_rms_p95"] = series_percentile(peak_div_rms, 95)


def add_band_indicators(prefix: str, freqs: np.ndarray, amp: np.ndarray, out: dict[str, float]) -> None:
    for low, high in BANDS:
        name = f"{prefix}_{int(low)}_{int(high)}"
        out[f"{name}_median"] = band_median(freqs, amp, low, high)
        out[f"{name}_mean"] = band_mean(freqs, amp, low, high)
        out[f"{name}_rms"] = band_rms(freqs, amp, low, high)
        out[f"{name}_p90"] = band_percentile(freqs, amp, low, high, 90)
        out[f"{name}_p95"] = band_percentile(freqs, amp, low, high, 95)
        out[f"{name}_peak"] = band_peak(freqs, amp, low, high)
        out[f"{name}_energy"] = band_energy(freqs, amp, low, high)
        out[f"{name}_peak_div_median"] = band_peak_div_median(freqs, amp, low, high)


def add_spectrum_shape_indicators(prefix: str, freqs: np.ndarray, amp: np.ndarray, out: dict[str, float]) -> None:
    f, a = spectrum_positive(freqs, amp)
    out[f"{prefix}_median_all"] = spectrum_median_all(a)
    out[f"{prefix}_mean_all"] = spectrum_mean_all(a)
    out[f"{prefix}_rms_all"] = spectrum_rms_all(a)
    out[f"{prefix}_p90_all"] = spectrum_percentile_all(a, 90)
    out[f"{prefix}_p95_all"] = spectrum_percentile_all(a, 95)
    out[f"{prefix}_p99_all"] = spectrum_percentile_all(a, 99)
    out[f"{prefix}_peak_all"] = spectrum_peak_all(a)
    out[f"{prefix}_power_total"] = spectrum_power_total(a)
    out[f"{prefix}_top1_amp"] = spectrum_top1_amp(a)
    out[f"{prefix}_top5_amp_mean"] = spectrum_topn_amp_mean(a, 5)
    out[f"{prefix}_top10_amp_mean"] = spectrum_topn_amp_mean(a, 10)
    out[f"{prefix}_power_top5_share"] = spectrum_power_topn_share(a, 5)
    out[f"{prefix}_power_top10_share"] = spectrum_power_topn_share(a, 10)
    out[f"{prefix}_power_top20_share"] = spectrum_power_topn_share(a, 20)
    out[f"{prefix}_centroid_hz"] = spectrum_centroid_hz(f, a)
    out[f"{prefix}_bandwidth_hz"] = spectrum_bandwidth_hz(f, a)
    out[f"{prefix}_rolloff50_hz"] = spectrum_rolloff_hz(f, a, 0.50)
    out[f"{prefix}_rolloff85_hz"] = spectrum_rolloff_hz(f, a, 0.85)
    out[f"{prefix}_rolloff95_hz"] = spectrum_rolloff_hz(f, a, 0.95)
    out[f"{prefix}_entropy"] = spectrum_entropy(a)
    out[f"{prefix}_flatness"] = spectrum_flatness(a)
    out[f"{prefix}_skew_power"] = spectrum_skew_power(a)
    out[f"{prefix}_kurtosis_power"] = spectrum_kurtosis_power(a)
    out[f"{prefix}_peak_frequency_hz"] = spectrum_peak_frequency_hz(f, a)


def add_ratio_indicators(out: dict[str, float]) -> None:
    for numerator, denominator in RATIO_PAIRS:
        if numerator in out and denominator in out:
            out[f"ratio_{numerator}_div_{denominator}"] = safe_divide(out[numerator], out[denominator])


def add_time_domain_indicators(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    centered = centered_signal(data)
    out["duration_s"] = duration_s(data, sample_rate)
    out["time_zero_crossing_rate"] = zero_crossing_rate(centered)
    out["time_peak_to_peak"] = peak_to_peak(data)
    add_distribution_indicators("time", centered, out)
    add_frame_indicators("time", centered, sample_rate, out)

    diff1 = first_difference(centered)
    diff2 = second_difference(centered)
    add_distribution_indicators("time_diff1", diff1, out)
    add_distribution_indicators("time_diff2", diff2, out)
    add_frame_indicators("time_diff1", diff1, sample_rate, out)

    envelope = envelope_signal(centered)
    add_distribution_indicators("envelope", envelope, out)
    add_frame_indicators("envelope", envelope, sample_rate, out)

    for low, high in TIME_BANDS:
        filtered = bandpass_filter(centered, sample_rate, low, high)
        name = f"time_bp_{int(low)}_{int(high)}"
        add_distribution_indicators(name, filtered, out)
        band_env = envelope_signal(filtered)
        add_distribution_indicators(f"{name}_env", band_env, out)
        out[f"{name}_env_modulation_index"] = envelope_modulation_index(filtered)

    # 新增的短时波动候选池只读取时域波形：20 ms窗、5 ms步长，
    # 覆盖局部突变、持续事件、周期重复、调制谱和跨频带联合波动。
    # 它不读取标签，也不直接覆盖SVM判断。
    transient_periodic_features.add_transient_periodic_indicators(
        centered,
        sample_rate,
        out,
    )


def add_autocorr_indicators(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    centered = centered_signal(data)
    for low_ms, high_ms in [(1, 5), (5, 20), (20, 80), (80, 200)]:
        name = f"acf_{low_ms}_{high_ms}ms"
        out[f"{name}_peak"] = acf_peak(centered, sample_rate, low_ms, high_ms)
        out[f"{name}_peak_lag_ms"] = acf_peak_lag_ms(centered, sample_rate, low_ms, high_ms)
        out[f"{name}_mean"] = acf_mean(centered, sample_rate, low_ms, high_ms)
        out[f"{name}_std"] = acf_std(centered, sample_rate, low_ms, high_ms)


def add_frequency_domain_indicators(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    freqs, amp = whole_spectrum(data, sample_rate)
    add_spectrum_shape_indicators("spec", freqs, amp, out)
    add_band_indicators("band", freqs, amp, out)

    welch_freqs, welch_amp = welch_amplitude(data, sample_rate)
    add_spectrum_shape_indicators("welch", welch_freqs, welch_amp, out)
    add_band_indicators("welch_band", welch_freqs, welch_amp, out)
    add_ratio_indicators(out)


def add_stft_indicators(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    freqs, power = stft_power(data, sample_rate)
    band_mean_power: dict[str, float] = {}
    for low, high in STFT_BANDS:
        series = stft_band_power_series(freqs, power, low, high)
        if series.size == 0:
            continue
        name = f"stft_{int(low)}_{int(high)}_power"
        out[f"{name}_mean"] = series_mean(series)
        out[f"{name}_std"] = series_std(series)
        out[f"{name}_cv"] = series_cv(series)
        out[f"{name}_median"] = series_median(series)
        out[f"{name}_p90"] = series_percentile(series, 90)
        out[f"{name}_p95"] = series_percentile(series, 95)
        out[f"{name}_max"] = series_max(series)
        out[f"{name}_max_div_median"] = series_max_div_median(series)
        out[f"{name}_temporal_entropy"] = temporal_entropy(series)
        band_mean_power[f"{int(low)}_{int(high)}"] = series_mean(series)

    for high_band in ["2000_4000", "4000_6000", "6000_8000", "8000_12000", "12000_18000", "18000_24000"]:
        if high_band in band_mean_power and "0_200" in band_mean_power:
            out[f"ratio_stft_{high_band}_power_mean_div_0_200"] = safe_divide(
                band_mean_power[high_band], band_mean_power["0_200"]
            )
        if high_band in band_mean_power and "200_800" in band_mean_power:
            out[f"ratio_stft_{high_band}_power_mean_div_200_800"] = safe_divide(
                band_mean_power[high_band], band_mean_power["200_800"]
            )


def extract_all_indicators(data: np.ndarray, sample_rate: int) -> dict[str, float]:
    out: dict[str, float] = {}
    add_time_domain_indicators(data, sample_rate, out)
    add_frequency_domain_indicators(data, sample_rate, out)
    add_stft_indicators(data, sample_rate, out)
    add_autocorr_indicators(data, sample_rate, out)
    return out


def extract_wav_indicators(path: Path) -> dict[str, float]:
    data, sample_rate = read_wav_mono(path)
    return extract_all_indicators(data, sample_rate)


def write_one_wav_csv(wav_path: Path, output_csv: Path) -> None:
    indicators = extract_wav_indicators(wav_path)
    output_csv.parent.mkdir(parents=True, exist_ok=True)
    with output_csv.open("w", newline="", encoding="utf-8-sig") as fh:
        writer = csv.writer(fh)
        writer.writerow(["metric", "value"])
        for name in sorted(indicators):
            writer.writerow([name, indicators[name]])


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Extract audio indicators from one WAV.")
    parser.add_argument("wav", type=Path, help="Input WAV path.")
    parser.add_argument("--output", type=Path, default=Path("audio_indicators.csv"), help="Output CSV path.")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    write_one_wav_csv(args.wav, args.output)
    print(f"wrote {args.output}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
