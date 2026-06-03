#!/usr/bin/env python
"""Analyze three-class ch1 WAVs with whole-audio spectrum indicators.

Each WAV is one independent sample. Labels are read only from the parent
folder name: OK, NG, or 模糊.
"""

from __future__ import annotations

import argparse
import csv
import math
from dataclasses import dataclass
from pathlib import Path

import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
from matplotlib import font_manager
import numpy as np
import soundfile as sf
from scipy import signal, stats
from sklearn.ensemble import RandomForestClassifier
from sklearn.feature_selection import f_classif
from sklearn.impute import SimpleImputer
from sklearn.metrics import balanced_accuracy_score, confusion_matrix
from sklearn.model_selection import StratifiedKFold, cross_val_predict
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import StandardScaler
from sklearn.svm import SVC


LABELS = ["OK", "NG", "模糊"]
LABEL_TO_ID = {label: idx for idx, label in enumerate(LABELS)}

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


@dataclass(frozen=True)
class WavRecord:
    path: Path
    label: str


@dataclass(frozen=True)
class FeatureRecord:
    file: str
    relative_path: str
    label: str
    sample_rate: int
    duration_s: float
    features: dict[str, float]


def configure_fonts() -> None:
    for path in [
        Path(r"C:\Windows\Fonts\msyh.ttc"),
        Path(r"C:\Windows\Fonts\simhei.ttf"),
        Path(r"C:\Windows\Fonts\simsun.ttc"),
    ]:
        if path.is_file():
            font_manager.fontManager.addfont(str(path))
            font = font_manager.FontProperties(fname=str(path))
            plt.rcParams["font.sans-serif"] = [font.get_name(), "DejaVu Sans"]
            break
    plt.rcParams["axes.unicode_minus"] = False


def find_wavs(root: Path) -> list[WavRecord]:
    records: list[WavRecord] = []
    for label in LABELS:
        folder = root / label
        if not folder.is_dir():
            continue
        for path in sorted(folder.rglob("*.wav")):
            if "ch1" in path.name.lower():
                records.append(WavRecord(path=path, label=label))
    return records


def read_wav_mono(path: Path) -> tuple[np.ndarray, int]:
    data, sample_rate = sf.read(path, always_2d=True)
    if data.size == 0:
        raise ValueError(f"empty WAV file: {path}")
    mono = data[:, 0].astype(np.float64, copy=False)
    mono = np.nan_to_num(mono, copy=False)
    return mono, int(sample_rate)


def whole_spectrum(data: np.ndarray, sample_rate: int) -> tuple[np.ndarray, np.ndarray]:
    centered = data - np.mean(data)
    window = np.hanning(centered.size)
    coherent_gain = float(window.mean())
    freqs = np.fft.rfftfreq(centered.size, d=1.0 / sample_rate)
    amp = np.abs(np.fft.rfft(centered * window)) / (centered.size * coherent_gain)
    if amp.size > 2:
        amp[1:-1] *= 2.0
    return freqs, amp


def band_values(freqs: np.ndarray, values: np.ndarray, low: float, high: float) -> np.ndarray:
    mask = (freqs >= low) & (freqs < high)
    return values[mask]


def add_band_features(freqs: np.ndarray, amp: np.ndarray, out: dict[str, float]) -> None:
    for low, high in BANDS:
        band = band_values(freqs, amp, low, high)
        if band.size == 0:
            continue
        power = band**2
        name = f"band_{int(low)}_{int(high)}"
        out[f"{name}_median"] = float(np.median(band))
        out[f"{name}_mean"] = float(np.mean(band))
        out[f"{name}_rms"] = float(np.sqrt(np.mean(power)))
        out[f"{name}_p90"] = float(np.percentile(band, 90))
        out[f"{name}_p95"] = float(np.percentile(band, 95))
        out[f"{name}_peak"] = float(np.max(band))
        out[f"{name}_energy"] = float(np.sum(power))
        median = float(np.median(band))
        out[f"{name}_peak_div_median"] = float(np.max(band) / median) if median > 0 else math.nan


def add_ratio_features(out: dict[str, float]) -> None:
    eps = np.finfo(np.float64).tiny
    for numerator, denominator in RATIO_PAIRS:
        if numerator in out and denominator in out:
            out[f"ratio_{numerator}_div_{denominator}"] = out[numerator] / (out[denominator] + eps)


def add_distribution_features(prefix: str, values: np.ndarray, out: dict[str, float]) -> None:
    values = np.asarray(values, dtype=np.float64)
    values = values[np.isfinite(values)]
    if values.size == 0:
        return
    eps = np.finfo(np.float64).tiny
    mean = float(np.mean(values))
    median = float(np.median(values))
    rms = float(np.sqrt(np.mean(values**2)))
    std = float(np.std(values))
    peak = float(np.max(np.abs(values)))
    abs_values = np.abs(values)
    abs_mean = float(np.mean(abs_values))
    sqrt_abs_mean = float(np.mean(np.sqrt(abs_values + eps)))
    out[f"{prefix}_mean"] = mean
    out[f"{prefix}_median"] = median
    out[f"{prefix}_std"] = std
    out[f"{prefix}_rms"] = rms
    out[f"{prefix}_abs_mean"] = abs_mean
    out[f"{prefix}_abs_median"] = float(np.median(abs_values))
    out[f"{prefix}_abs_p90"] = float(np.percentile(abs_values, 90))
    out[f"{prefix}_abs_p95"] = float(np.percentile(abs_values, 95))
    out[f"{prefix}_abs_p99"] = float(np.percentile(abs_values, 99))
    out[f"{prefix}_abs_peak"] = peak
    out[f"{prefix}_crest_factor"] = peak / (rms + eps)
    out[f"{prefix}_shape_factor"] = rms / (abs_mean + eps)
    out[f"{prefix}_impulse_factor"] = peak / (abs_mean + eps)
    out[f"{prefix}_clearance_factor"] = peak / ((sqrt_abs_mean + eps) ** 2)
    out[f"{prefix}_kurtosis"] = float(stats.kurtosis(values, fisher=False, bias=False))
    out[f"{prefix}_skew"] = float(stats.skew(values, bias=False))


def frame_values(values: np.ndarray, sample_rate: int, frame_s: float, hop_s: float) -> np.ndarray:
    frame_size = max(8, int(round(frame_s * sample_rate)))
    hop = max(1, int(round(hop_s * sample_rate)))
    if values.size < frame_size:
        return values.reshape(1, -1)
    starts = np.arange(0, values.size - frame_size + 1, hop)
    return np.stack([values[start : start + frame_size] for start in starts])


def add_frame_features(prefix: str, values: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    frames = frame_values(values, sample_rate, frame_s=0.05, hop_s=0.025)
    eps = np.finfo(np.float64).tiny
    frame_rms = np.sqrt(np.mean(frames**2, axis=1))
    frame_abs_mean = np.mean(np.abs(frames), axis=1)
    frame_peak = np.max(np.abs(frames), axis=1)
    frame_zcr = np.mean(np.diff(np.signbit(frames), axis=1), axis=1)
    for name, series in [
        ("rms", frame_rms),
        ("abs_mean", frame_abs_mean),
        ("peak", frame_peak),
        ("zcr", frame_zcr),
    ]:
        median = float(np.median(series))
        out[f"{prefix}_frame_{name}_mean"] = float(np.mean(series))
        out[f"{prefix}_frame_{name}_std"] = float(np.std(series))
        out[f"{prefix}_frame_{name}_cv"] = float(np.std(series) / (np.mean(series) + eps))
        out[f"{prefix}_frame_{name}_median"] = median
        out[f"{prefix}_frame_{name}_p90"] = float(np.percentile(series, 90))
        out[f"{prefix}_frame_{name}_p95"] = float(np.percentile(series, 95))
        out[f"{prefix}_frame_{name}_max"] = float(np.max(series))
        out[f"{prefix}_frame_{name}_max_div_median"] = float(np.max(series) / (median + eps))
    out[f"{prefix}_frame_peak_div_rms_median"] = float(np.median(frame_peak / (frame_rms + eps)))
    out[f"{prefix}_frame_peak_div_rms_p95"] = float(np.percentile(frame_peak / (frame_rms + eps), 95))


def bandpass_filter(values: np.ndarray, sample_rate: int, low: float, high: float) -> np.ndarray:
    nyq = sample_rate / 2.0
    high = min(high, nyq * 0.98)
    low = max(low, 1.0)
    if low >= high:
        return values
    sos = signal.butter(4, [low / nyq, high / nyq], btype="bandpass", output="sos")
    return signal.sosfiltfilt(sos, values)


def add_time_domain_features(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    centered = data - np.mean(data)
    add_distribution_features("time", centered, out)
    add_frame_features("time", centered, sample_rate, out)

    diff1 = np.diff(centered, prepend=centered[0])
    diff2 = np.diff(diff1, prepend=diff1[0])
    add_distribution_features("time_diff1", diff1, out)
    add_distribution_features("time_diff2", diff2, out)
    add_frame_features("time_diff1", diff1, sample_rate, out)

    analytic = signal.hilbert(centered)
    envelope = np.abs(analytic)
    envelope_centered = envelope - np.mean(envelope)
    add_distribution_features("envelope", envelope_centered, out)
    add_frame_features("envelope", envelope_centered, sample_rate, out)

    eps = np.finfo(np.float64).tiny
    for low, high in TIME_BANDS:
        filtered = bandpass_filter(centered, sample_rate, low, high)
        band_name = f"time_bp_{int(low)}_{int(high)}"
        add_distribution_features(band_name, filtered, out)
        band_env = np.abs(signal.hilbert(filtered))
        add_distribution_features(f"{band_name}_env", band_env - np.mean(band_env), out)
        out[f"{band_name}_env_modulation_index"] = float(np.std(band_env) / (np.mean(band_env) + eps))


def add_stft_dynamic_features(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    centered = data - np.mean(data)
    nperseg = min(4096, max(512, int(round(0.08 * sample_rate))))
    noverlap = nperseg // 2
    freqs, _, zxx = signal.stft(
        centered,
        fs=sample_rate,
        window="hann",
        nperseg=nperseg,
        noverlap=noverlap,
        boundary=None,
        padded=False,
    )
    mag = np.abs(zxx)
    power = mag**2
    eps = np.finfo(np.float64).tiny
    band_mean_power: dict[str, float] = {}
    for low, high in STFT_BANDS:
        mask = (freqs >= low) & (freqs < high)
        if not np.any(mask):
            continue
        series = np.sum(power[mask, :], axis=0)
        name = f"stft_{int(low)}_{int(high)}_power"
        median = float(np.median(series))
        total = float(np.sum(series))
        probs = series / (total + eps)
        out[f"{name}_mean"] = float(np.mean(series))
        out[f"{name}_std"] = float(np.std(series))
        out[f"{name}_cv"] = float(np.std(series) / (np.mean(series) + eps))
        out[f"{name}_median"] = median
        out[f"{name}_p90"] = float(np.percentile(series, 90))
        out[f"{name}_p95"] = float(np.percentile(series, 95))
        out[f"{name}_max"] = float(np.max(series))
        out[f"{name}_max_div_median"] = float(np.max(series) / (median + eps))
        out[f"{name}_temporal_entropy"] = float(-np.sum(probs * np.log(probs + eps)) / np.log(series.size))
        band_mean_power[f"{int(low)}_{int(high)}"] = float(np.mean(series))

    for high_band in ["2000_4000", "4000_6000", "6000_8000", "8000_12000", "12000_18000", "18000_24000"]:
        if high_band in band_mean_power and "0_200" in band_mean_power:
            out[f"ratio_stft_{high_band}_power_mean_div_0_200"] = band_mean_power[high_band] / (
                band_mean_power["0_200"] + eps
            )
        if high_band in band_mean_power and "200_800" in band_mean_power:
            out[f"ratio_stft_{high_band}_power_mean_div_200_800"] = band_mean_power[high_band] / (
                band_mean_power["200_800"] + eps
            )


def add_autocorr_features(data: np.ndarray, sample_rate: int, out: dict[str, float]) -> None:
    centered = data - np.mean(data)
    if centered.size < 16:
        return
    nfft = 1 << int(np.ceil(np.log2(centered.size * 2 - 1)))
    spectrum = np.fft.rfft(centered, n=nfft)
    acf = np.fft.irfft(spectrum * np.conj(spectrum), n=nfft)[: centered.size]
    acf = acf / (acf[0] + np.finfo(np.float64).tiny)
    ranges_ms = [(1, 5), (5, 20), (20, 80), (80, 200)]
    for low_ms, high_ms in ranges_ms:
        low = max(1, int(round(low_ms * sample_rate / 1000.0)))
        high = min(acf.size, int(round(high_ms * sample_rate / 1000.0)))
        if high <= low:
            continue
        segment = acf[low:high]
        peak_idx = int(np.argmax(segment))
        out[f"acf_{low_ms}_{high_ms}ms_peak"] = float(segment[peak_idx])
        out[f"acf_{low_ms}_{high_ms}ms_peak_lag_ms"] = float((low + peak_idx) * 1000.0 / sample_rate)
        out[f"acf_{low_ms}_{high_ms}ms_mean"] = float(np.mean(segment))
        out[f"acf_{low_ms}_{high_ms}ms_std"] = float(np.std(segment))


def spectrum_features(data: np.ndarray, sample_rate: int, freqs: np.ndarray, amp: np.ndarray) -> dict[str, float]:
    centered = data - np.mean(data)
    f = freqs[freqs > 0]
    a = amp[freqs > 0]
    power = a**2
    total_power = float(np.sum(power))
    eps = np.finfo(np.float64).tiny
    if total_power <= 0:
        raise ValueError("zero spectral power")
    weights = power / total_power
    cumulative = np.cumsum(weights)
    centroid = float(np.sum(f * weights))
    bandwidth = float(np.sqrt(np.sum(((f - centroid) ** 2) * weights)))
    sorted_power = np.sort(power)[::-1]
    sorted_amp = np.sort(a)[::-1]
    peak_idx = int(np.argmax(a))
    rms = float(np.sqrt(np.mean(centered**2)))
    peak = float(np.max(np.abs(centered)))

    out: dict[str, float] = {
        "time_rms": rms,
        "time_std": float(np.std(centered)),
        "time_abs_peak": peak,
        "time_peak_to_peak": float(np.ptp(data)),
        "time_crest_factor": peak / rms if rms else math.nan,
        "time_kurtosis": float(stats.kurtosis(centered, fisher=False, bias=False)),
        "spec_median_all": float(np.median(a)),
        "spec_mean_all": float(np.mean(a)),
        "spec_rms_all": float(np.sqrt(np.mean(power))),
        "spec_p90_all": float(np.percentile(a, 90)),
        "spec_p95_all": float(np.percentile(a, 95)),
        "spec_p99_all": float(np.percentile(a, 99)),
        "spec_peak_all": float(np.max(a)),
        "spec_power_total": total_power,
        "spec_top1_amp": float(sorted_amp[0]),
        "spec_top5_amp_mean": float(np.mean(sorted_amp[:5])),
        "spec_top10_amp_mean": float(np.mean(sorted_amp[:10])),
        "spec_power_top5_share": float(np.sum(sorted_power[:5]) / total_power),
        "spec_power_top10_share": float(np.sum(sorted_power[:10]) / total_power),
        "spec_power_top20_share": float(np.sum(sorted_power[:20]) / total_power),
        "spec_centroid_hz": centroid,
        "spec_bandwidth_hz": bandwidth,
        "spec_rolloff50_hz": float(f[min(np.searchsorted(cumulative, 0.50), f.size - 1)]),
        "spec_rolloff85_hz": float(f[min(np.searchsorted(cumulative, 0.85), f.size - 1)]),
        "spec_rolloff95_hz": float(f[min(np.searchsorted(cumulative, 0.95), f.size - 1)]),
        "spec_entropy": float(-np.sum(weights * np.log(weights + eps)) / np.log(weights.size)),
        "spec_flatness": float(np.exp(np.mean(np.log(a + eps))) / (np.mean(a) + eps)),
        "spec_skew_power": float(stats.skew(power, bias=False)),
        "spec_kurtosis_power": float(stats.kurtosis(power, fisher=False, bias=False)),
        "spec_peak_frequency_hz": float(f[peak_idx]),
    }
    add_time_domain_features(data, sample_rate, out)
    add_stft_dynamic_features(data, sample_rate, out)
    add_autocorr_features(data, sample_rate, out)
    add_band_features(freqs, amp, out)
    add_ratio_features(out)
    return out


def build_features(root: Path) -> list[FeatureRecord]:
    records = find_wavs(root)
    if not records:
        raise SystemExit(f"no ch1 wav files found under {root}")
    out: list[FeatureRecord] = []
    for record in records:
        data, sample_rate = read_wav_mono(record.path)
        freqs, amp = whole_spectrum(data, sample_rate)
        out.append(
            FeatureRecord(
                file=record.path.name,
                relative_path=str(record.path.relative_to(root)),
                label=record.label,
                sample_rate=sample_rate,
                duration_s=float(data.size / sample_rate),
                features=spectrum_features(data, sample_rate, freqs, amp),
            )
        )
    return out


def write_csv(path: Path, rows: list[dict[str, object]]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if not rows:
        return
    with path.open("w", newline="", encoding="utf-8-sig") as fh:
        writer = csv.DictWriter(fh, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def feature_matrix(records: list[FeatureRecord]) -> tuple[np.ndarray, np.ndarray, list[str]]:
    feature_names = sorted(set.intersection(*(set(record.features) for record in records)))
    X = np.array([[record.features[name] for name in feature_names] for record in records], dtype=np.float64)
    y = np.array([LABEL_TO_ID[record.label] for record in records], dtype=np.int64)
    return X, y, feature_names


def binary_auc(values: np.ndarray, positive: np.ndarray) -> float:
    pos = values[positive]
    neg = values[~positive]
    if pos.size == 0 or neg.size == 0:
        return math.nan
    auc = float(stats.mannwhitneyu(pos, neg, alternative="two-sided").statistic / (pos.size * neg.size))
    return max(auc, 1.0 - auc)


def rank_features(records: list[FeatureRecord], X: np.ndarray, y: np.ndarray, feature_names: list[str]) -> list[dict[str, object]]:
    f_values, p_values = f_classif(np.nan_to_num(X, nan=np.nanmedian(X, axis=0)), y)
    rows: list[dict[str, object]] = []
    for idx, name in enumerate(feature_names):
        values = X[:, idx]
        if not np.all(np.isfinite(values)):
            continue
        groups = [values[y == LABEL_TO_ID[label]] for label in LABELS]
        if any(group.size == 0 for group in groups):
            continue
        h_stat, h_p = stats.kruskal(*groups)
        total_mean = float(np.mean(values))
        ss_between = float(sum(group.size * (np.mean(group) - total_mean) ** 2 for group in groups))
        ss_total = float(np.sum((values - total_mean) ** 2))
        eta2 = ss_between / ss_total if ss_total > 0 else 0.0
        aucs = {
            f"auc_{label}_vs_rest": binary_auc(values, y == LABEL_TO_ID[label])
            for label in LABELS
        }
        class_medians = {f"{label}_median": float(np.median(values[y == LABEL_TO_ID[label]])) for label in LABELS}
        class_iqr = {
            f"{label}_iqr": float(
                np.percentile(values[y == LABEL_TO_ID[label]], 75)
                - np.percentile(values[y == LABEL_TO_ID[label]], 25)
            )
            for label in LABELS
        }
        rows.append(
            {
                "metric": name,
                "anova_f": float(f_values[idx]),
                "anova_p": float(p_values[idx]),
                "kruskal_h": float(h_stat),
                "kruskal_p": float(h_p),
                "eta_squared": eta2,
                "min_one_vs_rest_auc": float(min(aucs.values())),
                "mean_one_vs_rest_auc": float(np.mean(list(aucs.values()))),
                **aucs,
                **class_medians,
                **class_iqr,
            }
        )
    rows.sort(key=lambda row: (float(row["min_one_vs_rest_auc"]), float(row["eta_squared"])), reverse=True)
    return rows


def plot_boxplots(records: list[FeatureRecord], ranked_rows: list[dict[str, object]], output_path: Path, log_y: bool) -> None:
    metrics = [str(row["metric"]) for row in ranked_rows[:12]]
    fig, axes = plt.subplots(3, 4, figsize=(19, 12), dpi=180)
    colors = {"OK": "#1f77b4", "NG": "#d62828", "模糊": "#7a4cc2"}
    rng = np.random.default_rng(20260528)
    for ax, metric in zip(axes.ravel(), metrics):
        data = [
            np.array([record.features[metric] for record in records if record.label == label], dtype=np.float64)
            for label in LABELS
        ]
        box = ax.boxplot(
            data,
            positions=np.arange(1, len(LABELS) + 1),
            widths=0.5,
            patch_artist=True,
            showfliers=False,
            medianprops={"color": "#111111", "linewidth": 1.2},
            boxprops={"linewidth": 0.9},
            whiskerprops={"linewidth": 0.8},
            capprops={"linewidth": 0.8},
        )
        for patch, label in zip(box["boxes"], LABELS):
            patch.set_facecolor(colors[label])
            patch.set_alpha(0.18)
        for xpos, label, values in zip(np.arange(1, len(LABELS) + 1), LABELS, data):
            jitter = rng.normal(0, 0.045, values.size)
            ax.scatter(np.full(values.size, xpos) + jitter, values, s=13, color=colors[label], alpha=0.72, zorder=3)
        if log_y and all(np.all(values > 0) for values in data):
            ax.set_yscale("log")
        ax.set_title(metric, fontsize=9)
        ax.set_xticks(np.arange(1, len(LABELS) + 1), LABELS)
        ax.grid(True, axis="y", color="#cccccc", linewidth=0.35, alpha=0.65)
    title = "三分类频谱指标箱线图（log y）" if log_y else "三分类频谱指标箱线图（线性 y）"
    fig.suptitle(title, fontsize=15)
    fig.tight_layout(rect=(0, 0, 1, 0.97))
    output_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(output_path)
    plt.close(fig)


def plot_confusion(cm: np.ndarray, title: str, output_path: Path) -> None:
    fig, ax = plt.subplots(figsize=(6.5, 5.5), dpi=180)
    im = ax.imshow(cm, cmap="Blues")
    ax.set_xticks(np.arange(len(LABELS)), LABELS)
    ax.set_yticks(np.arange(len(LABELS)), LABELS)
    ax.set_xlabel("预测类别")
    ax.set_ylabel("真实类别")
    ax.set_title(title)
    for i in range(cm.shape[0]):
        for j in range(cm.shape[1]):
            ax.text(j, i, str(int(cm[i, j])), ha="center", va="center", color="#111111")
    fig.colorbar(im, ax=ax, fraction=0.046, pad=0.04)
    fig.tight_layout()
    output_path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(output_path)
    plt.close(fig)


def evaluate_classifiers(X: np.ndarray, y: np.ndarray, feature_names: list[str], output_dir: Path) -> list[dict[str, object]]:
    n_splits = min(5, int(np.min(np.bincount(y))))
    if n_splits < 2:
        return []
    cv = StratifiedKFold(n_splits=n_splits, shuffle=True, random_state=20260528)
    models = {
        "SVM_RBF": Pipeline(
            [
                ("imputer", SimpleImputer(strategy="median")),
                ("scaler", StandardScaler()),
                ("svm", SVC(kernel="rbf", C=10.0, gamma="scale", class_weight="balanced")),
            ]
        ),
        "SVM_linear": Pipeline(
            [
                ("imputer", SimpleImputer(strategy="median")),
                ("scaler", StandardScaler()),
                ("svm", SVC(kernel="linear", C=1.0, class_weight="balanced")),
            ]
        ),
        "RandomForest": Pipeline(
            [
                ("imputer", SimpleImputer(strategy="median")),
                (
                    "rf",
                    RandomForestClassifier(
                        n_estimators=500,
                        max_features="sqrt",
                        class_weight="balanced",
                        random_state=20260528,
                    ),
                ),
            ]
        ),
    }
    rows: list[dict[str, object]] = []
    for name, model in models.items():
        pred = cross_val_predict(model, X, y, cv=cv)
        cm = confusion_matrix(y, pred, labels=np.arange(len(LABELS)))
        recalls = cm.diagonal() / np.maximum(cm.sum(axis=1), 1)
        rows.append(
            {
                "model": name,
                "n_splits": n_splits,
                "accuracy": float(np.mean(pred == y)),
                "balanced_accuracy": float(balanced_accuracy_score(y, pred)),
                "OK_recall": float(recalls[LABEL_TO_ID["OK"]]),
                "NG_recall": float(recalls[LABEL_TO_ID["NG"]]),
                "模糊_recall": float(recalls[LABEL_TO_ID["模糊"]]),
                "confusion_matrix_rows_true_cols_pred": cm.tolist(),
            }
        )
        plot_confusion(cm, f"{name} 三分类交叉验证混淆矩阵", output_dir / f"三分类混淆矩阵_{name}.png")
    return rows


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Three-class ch1 spectrum analysis.")
    parser.add_argument("--wav-root", type=Path, default=Path("三分类_ch1_wav"))
    parser.add_argument("-o", "--output-dir", type=Path, default=Path("分析脚本与结果/06_三分类ch1频谱分析"))
    return parser.parse_args()


def main() -> int:
    configure_fonts()
    args = parse_args()
    wav_root = args.wav_root.resolve()
    output_dir = args.output_dir.resolve()

    records = build_features(wav_root)
    detail_rows = []
    for record in records:
        detail_rows.append(
            {
                "file": record.file,
                "relative_path": record.relative_path,
                "label": record.label,
                "sample_rate": record.sample_rate,
                "duration_s": record.duration_s,
                **record.features,
            }
        )
    write_csv(output_dir / "三分类_ch1_wav_全部指标明细.csv", detail_rows)

    X, y, feature_names = feature_matrix(records)
    ranked_rows = rank_features(records, X, y, feature_names)
    write_csv(output_dir / "三分类_ch1_wav_指标区分度排序.csv", ranked_rows)
    plot_boxplots(records, ranked_rows, output_dir / "三分类_ch1_wav_最佳指标箱线图_线性y.png", log_y=False)
    plot_boxplots(records, ranked_rows, output_dir / "三分类_ch1_wav_最佳指标箱线图_logy.png", log_y=True)

    classifier_rows = evaluate_classifiers(X, y, feature_names, output_dir)
    write_csv(output_dir / "三分类_ch1_wav_分类交叉验证结果.csv", classifier_rows)

    count_rows = [{"label": label, "count": int(np.sum(y == LABEL_TO_ID[label]))} for label in LABELS]
    write_csv(output_dir / "三分类_ch1_wav_类别数量.csv", count_rows)

    print(f"WAV root: {wav_root}")
    print(f"Output: {output_dir}")
    print("Class counts:", ", ".join(f"{row['label']}={row['count']}" for row in count_rows))
    print("Top indicators:")
    for row in ranked_rows[:8]:
        print(
            f"  {row['metric']}: minAUC={row['min_one_vs_rest_auc']:.3f}, "
            f"eta2={row['eta_squared']:.3f}, medians OK/NG/模糊="
            f"{row['OK_median']:.6g}/{row['NG_median']:.6g}/{row['模糊_median']:.6g}"
        )
    if classifier_rows:
        print("CV classifiers:")
        for row in classifier_rows:
            print(
                f"  {row['model']}: acc={row['accuracy']:.3f}, "
                f"balanced_acc={row['balanced_accuracy']:.3f}, "
                f"recall OK/NG/模糊={row['OK_recall']:.3f}/{row['NG_recall']:.3f}/{row['模糊_recall']:.3f}"
            )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
