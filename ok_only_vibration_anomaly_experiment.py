#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
OK-only vibration anomaly experiment for paired forward/reverse TDMS motor data.

The experiment unit is one motor sample. Forward and reverse TDMS files that
belong to the same motor are merged before scoring, reporting, and plotting.
"""

from __future__ import annotations

import math
import io
import os
import re
import sys
import traceback
import warnings
from contextlib import contextmanager
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Tuple


import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from scipy import signal, stats
from sklearn.covariance import MinCovDet
from sklearn.decomposition import PCA
from sklearn.metrics import roc_auc_score
from sklearn.neighbors import NearestNeighbors
from sklearn.preprocessing import RobustScaler
from tqdm import tqdm


SCRIPT_DIR = Path(__file__).resolve().parent


def add_local_vendor_paths() -> None:
    for vendor in [
        SCRIPT_DIR / "84_TDMS_ch1_正反转六段阈值_便携推理包_V1" / "vendor",
        SCRIPT_DIR / "84_TDMS_ch1_正反转六段阈值_便携推理包_V2" / "vendor",
        SCRIPT_DIR / "84_TDMS_ch1_正反转六段阈值_便携推理包_V3" / "vendor",
    ]:
        if vendor.exists() and str(vendor) not in sys.path:
            sys.path.append(str(vendor))


try:
    from nptdms import TdmsFile
except ModuleNotFoundError:
    add_local_vendor_paths()
    from nptdms import TdmsFile


# =============================================================================
# Configuration
# =============================================================================

DATA_ROOT = r"E:\李\BRC公司记录\公司安排\捷和电机测试\PCA_OK测试样本"
OUTPUT_DIR = "./ok_only_anomaly_results"
FALLBACK_SAMPLE_RATE = 51200

ALLOW_LABEL_CONFLICT = False
RANDOM_STATE = 42

WINDOW_SEC = 0.25
HOP_SEC = 0.125
HIGHPASS_HZ: Optional[float] = 20.0
KNN_K = 5
PCA_VARIANCE = 0.95
PCA_MAX_COMPONENTS = 20
MIN_TRAIN_OK_SAMPLES = 1
MIN_CHANNEL_SAMPLES = 32
TOP_WINDOWS_PER_SAMPLE = 5

TDMS_SIGNATURE = b"TDSm"
TDMS_BIG_ENDIAN_TOC_FLAG = 0x40
KNOWN_TDMS_VERSIONS = {4712, 4713}

THRESHOLD_PERCENTILES = {
    "P95": 95.0,
    "P97_5": 97.5,
    "P99": 99.0,
    "P99_5": 99.5,
}

BAND_RANGES = [
    ("band_energy_0_200", 0, 200),
    ("band_energy_200_500", 200, 500),
    ("band_energy_500_1000", 500, 1000),
    ("band_energy_700_950", 700, 950),
    ("band_energy_1000_3000", 1000, 3000),
    ("band_energy_3000_6000", 3000, 6000),
    ("band_energy_6000_12000", 6000, 12000),
    ("band_energy_12000_20000", 12000, 20000),
]

SAMPLE_SCORE_COLUMNS = [
    "sample_id",
    "label",
    "batch",
    "final_score",
    "forward_score",
    "reverse_score",
    "final_score_source_direction",
    "has_forward",
    "has_reverse",
    "missing_direction",
    "forward_file",
    "reverse_file",
    "forward_used_group",
    "forward_used_channel",
    "reverse_used_group",
    "reverse_used_channel",
    "forward_window_count",
    "reverse_window_count",
    "score_mean",
    "score_median",
    "score_p95",
    "score_p99",
    "score_max",
    "score_top5_mean",
    "score_top10_mean",
    "threshold_P95_pred",
    "threshold_P97_5_pred",
    "threshold_P99_pred",
    "threshold_P99_5_pred",
]

WINDOW_SCORE_COLUMNS = [
    "sample_id",
    "label",
    "batch",
    "direction",
    "source_file",
    "window_start_sec",
    "window_end_sec",
    "window_score",
    "knn_score",
    "mahalanobis_score",
    "top_contributing_features",
]

BAD_FILE_COLUMNS = ["file", "sample_id", "direction", "reason", "traceback"]
DUPLICATE_FILE_COLUMNS = ["sample_id", "direction", "selected_file", "duplicate_file"]
LABEL_CONFLICT_COLUMNS = ["sample_id", "labels", "files"]


@dataclass
class ParsedFilename:
    file_path: str
    label: str
    sample_id: str
    direction: str
    date: str = ""
    time: str = ""
    uncertain_direction: bool = False


@dataclass
class MotorSample:
    sample_id: str
    label: str
    batch: str
    forward_file: str = ""
    reverse_file: str = ""
    unknown_direction_files: List[str] = field(default_factory=list)
    all_files: List[str] = field(default_factory=list)
    has_forward: bool = False
    has_reverse: bool = False
    missing_direction: bool = False
    uncertain_direction: bool = False
    parsed_files: List[ParsedFilename] = field(default_factory=list)


@dataclass
class ChannelReadResult:
    signal: np.ndarray
    fs: float
    used_group: str
    used_channel: str
    channel_index: int


@dataclass
class DirectionScore:
    direction: str
    score: float
    stats: Dict[str, float]
    used_group: str = ""
    used_channel: str = ""
    window_count: int = 0
    window_rows: List[Dict[str, object]] = field(default_factory=list)
    error: str = ""


def safe_float(value: object, default: float = np.nan) -> float:
    try:
        out = float(value)
        if np.isfinite(out):
            return out
    except Exception:
        pass
    return default


def clean_numeric_array(values: object) -> np.ndarray:
    arr = np.asarray(values)
    if arr.ndim == 0:
        arr = arr.reshape(1)
    if not np.issubdtype(arr.dtype, np.number):
        arr = arr.astype(float)
    arr = arr.astype(np.float64, copy=False).ravel()
    return arr[np.isfinite(arr)]


def finite_or_zero(value: object) -> float:
    return safe_float(value, 0.0)


def percentile_or_nan(values: Sequence[float], q: float) -> float:
    arr = np.asarray(values, dtype=float)
    arr = arr[np.isfinite(arr)]
    if arr.size == 0:
        return np.nan
    return float(np.percentile(arr, q))


def top_mean(values: Sequence[float], ratio: float) -> float:
    arr = np.asarray(values, dtype=float)
    arr = arr[np.isfinite(arr)]
    if arr.size == 0:
        return np.nan
    n = max(1, int(math.ceil(arr.size * ratio)))
    return float(np.mean(np.sort(arr)[-n:]))


def file_sort_key(file_path: str, parsed: Optional[ParsedFilename] = None) -> Tuple[str, float, str]:
    if parsed is not None and parsed.date and parsed.time:
        return parsed.date, safe_float(parsed.time, 0.0), file_path
    try:
        mtime = Path(file_path).stat().st_mtime
    except Exception:
        mtime = 0.0
    return "", mtime, file_path


def find_tdms_files(data_root: str) -> List[str]:
    root = Path(data_root)
    if not root.exists():
        return []
    return sorted(str(p) for p in root.rglob("*.tdms") if p.is_file())


def detect_direction(text: str) -> Tuple[str, bool]:
    lower = text.lower()
    if "反转" in text or "reverse" in lower or "ccw" in lower:
        return "reverse", False
    if "正转" in text or "forward" in lower or re.search(r"(?<!c)cw", lower):
        return "forward", False
    return "unknown", True


def detect_label(file_path: str, tokens: Sequence[str]) -> str:
    first = tokens[0].upper() if tokens else ""
    if first in {"OK", "NG"}:
        return first

    stem = Path(file_path).stem
    m_num = re.match(r"^\s*(\d+)", stem)
    if m_num:
        number = int(m_num.group(1))
        return "OK" if number <= 100 else "NG"

    path_text = str(file_path).upper()
    parts = [p.upper() for p in re.split(r"[_\-\s\\/]+", path_text) if p]
    if "OK" in parts:
        return "OK"
    if "NG" in parts:
        return "NG"
    if re.search(r"(^|[_\-\s\\/])OK[A-Z0-9]", path_text):
        return "OK"
    if re.search(r"(^|[_\-\s\\/])NG[A-Z0-9]", path_text):
        return "NG"
    return "UNKNOWN"


def strip_non_id_suffixes(token: str) -> str:
    token = re.sub(r"\.tdms$", "", token, flags=re.IGNORECASE)
    token = re.sub(r"(正转|反转|forward|reverse|ccw|cw)", "", token, flags=re.IGNORECASE)
    token = re.sub(r"20\d{6}", "", token)
    token = re.sub(r"(?<!\d)\d{6}(?!\d)", "", token)
    token = token.strip("_- .")
    return token


def extract_sample_id(file_path: str, tokens: Sequence[str]) -> str:
    stem = Path(file_path).stem

    if tokens and tokens[0].upper() in {"OK", "NG"} and len(tokens) >= 2:
        candidate = strip_non_id_suffixes(tokens[1])
        if candidate:
            return candidate

    for token in tokens:
        candidate = strip_non_id_suffixes(token)
        if not candidate or candidate.upper() in {"OK", "NG"}:
            continue
        if re.fullmatch(r"20\d{6}", candidate) or re.fullmatch(r"\d{6}", candidate):
            continue
        if re.search(r"(OK|NG)[A-Z0-9]", candidate, flags=re.IGNORECASE):
            return candidate

    m = re.search(r"\b((?:OK|NG)[A-Z0-9]+(?:-\d+)?(?:\([^)]*\))?)\b", stem, re.IGNORECASE)
    if m:
        return strip_non_id_suffixes(m.group(1))

    m = re.match(r"^\s*(\d+)", stem)
    if m:
        return m.group(1)

    cleaned = strip_non_id_suffixes(stem)
    cleaned = re.sub(r"[_\-\s]+$", "", cleaned)
    return cleaned or stem


def parse_tdms_filename(file_path: str) -> ParsedFilename:
    stem = Path(file_path).stem
    tokens = [t for t in stem.split("_") if t]
    direction, uncertain_direction = detect_direction(stem)
    label = detect_label(file_path, tokens)
    sample_id = extract_sample_id(file_path, tokens)

    date = ""
    time = ""
    m_date = re.search(r"(20\d{6})", stem)
    if m_date:
        date = m_date.group(1)
    all_six_digit = re.findall(r"(?<!\d)(\d{6})(?!\d)", stem)
    for candidate in reversed(all_six_digit):
        if candidate != date:
            time = candidate
            break

    return ParsedFilename(
        file_path=str(file_path),
        label=label,
        sample_id=sample_id,
        direction=direction,
        date=date,
        time=time,
        uncertain_direction=uncertain_direction,
    )


def infer_batch(file_path: str, sample_id: str) -> str:
    """Configurable batch inference rule. Edit this function for local batches."""
    text = f"{file_path} {sample_id}".lower()
    if "batch1" in text or "批次1" in text or "第一批" in text:
        return "batch1"
    if "batch2" in text or "批次2" in text or "第二批" in text:
        return "batch2"
    if "batch3" in text or "批次3" in text or "第三批" in text:
        return "batch3"
    return "unknown_batch"


def build_motor_samples(
    tdms_files: Sequence[str],
    allow_label_conflict: bool = ALLOW_LABEL_CONFLICT,
) -> Tuple[List[MotorSample], List[Dict[str, object]], List[Dict[str, object]]]:
    grouped: Dict[str, List[ParsedFilename]] = {}
    for file_path in tdms_files:
        parsed = parse_tdms_filename(file_path)
        grouped.setdefault(parsed.sample_id, []).append(parsed)

    samples: List[MotorSample] = []
    duplicate_rows: List[Dict[str, object]] = []
    conflict_rows: List[Dict[str, object]] = []

    for sample_id, parsed_list in sorted(grouped.items(), key=lambda kv: kv[0]):
        labels = sorted({p.label for p in parsed_list if p.label in {"OK", "NG"}})
        if len(labels) > 1:
            conflict_rows.append(
                {
                    "sample_id": sample_id,
                    "labels": "|".join(labels),
                    "files": "|".join(p.file_path for p in parsed_list),
                }
            )
            if not allow_label_conflict:
                continue

        label = labels[0] if labels else "UNKNOWN"
        all_files = sorted(p.file_path for p in parsed_list)
        batch = infer_batch(all_files[0] if all_files else "", sample_id)
        sample = MotorSample(sample_id=sample_id, label=label, batch=batch, all_files=all_files, parsed_files=parsed_list)

        for direction in ["forward", "reverse"]:
            candidates = [p for p in parsed_list if p.direction == direction]
            if not candidates:
                continue
            candidates = sorted(candidates, key=lambda p: file_sort_key(p.file_path, p))
            selected = candidates[-1]
            if direction == "forward":
                sample.forward_file = selected.file_path
            else:
                sample.reverse_file = selected.file_path
            for dup in candidates[:-1]:
                duplicate_rows.append(
                    {
                        "sample_id": sample_id,
                        "direction": direction,
                        "selected_file": selected.file_path,
                        "duplicate_file": dup.file_path,
                    }
                )

        unknowns = sorted([p.file_path for p in parsed_list if p.direction == "unknown"])
        sample.unknown_direction_files = unknowns
        if unknowns:
            sample.uncertain_direction = True
            if not sample.forward_file:
                sample.forward_file = unknowns[0]
            if len(unknowns) > 1 and not sample.reverse_file:
                sample.reverse_file = unknowns[1]

        sample.has_forward = bool(sample.forward_file)
        sample.has_reverse = bool(sample.reverse_file)
        sample.missing_direction = not (sample.has_forward and sample.has_reverse)
        samples.append(sample)

    return samples, duplicate_rows, conflict_rows


def read_sample_rate_from_properties(*property_dicts: Dict[str, object]) -> float:
    keys = ["wf_increment", "dt", "sampling_rate", "sample_rate", "fs", "rate"]
    for props in property_dicts:
        if not props:
            continue
        lower_props = {str(k).lower(): v for k, v in props.items()}
        for key in keys:
            if key not in lower_props:
                continue
            value = safe_float(lower_props[key], np.nan)
            if not np.isfinite(value) or value <= 0:
                continue
            if key in {"wf_increment", "dt"}:
                return float(1.0 / value)
            return float(value)
    return float(FALLBACK_SAMPLE_RATE)


def has_mislabeled_big_endian_flag(source: Path) -> bool:
    with source.open("rb") as fh:
        header = fh.read(12)
    if len(header) < 12 or header[:4] != TDMS_SIGNATURE:
        return False
    if not (header[4] & TDMS_BIG_ENDIAN_TOC_FLAG):
        return False
    little_version = int.from_bytes(header[8:12], "little")
    big_version = int.from_bytes(header[8:12], "big")
    return little_version in KNOWN_TDMS_VERSIONS and big_version not in KNOWN_TDMS_VERSIONS


def tdms_bytes_with_little_endian_toc(source: Path) -> io.BytesIO:
    data = bytearray(source.read_bytes())
    offset = 0
    while True:
        offset = data.find(TDMS_SIGNATURE, offset)
        if offset < 0:
            break
        if offset + 12 <= len(data):
            little_version = int.from_bytes(data[offset + 8 : offset + 12], "little")
            big_version = int.from_bytes(data[offset + 8 : offset + 12], "big")
            if (
                data[offset + 4] & TDMS_BIG_ENDIAN_TOC_FLAG
                and little_version in KNOWN_TDMS_VERSIONS
                and big_version not in KNOWN_TDMS_VERSIONS
            ):
                data[offset + 4] &= ~TDMS_BIG_ENDIAN_TOC_FLAG
        offset += len(TDMS_SIGNATURE)
    stream = io.BytesIO(data)
    stream.name = str(source)
    return stream


@contextmanager
def open_tdms_compatible(file_path: str):
    source = Path(file_path)
    stream = None
    try:
        if has_mislabeled_big_endian_flag(source):
            stream = tdms_bytes_with_little_endian_toc(source)
            with TdmsFile.open(stream) as tdms:
                yield tdms
        else:
            with TdmsFile.open(source) as tdms:
                yield tdms
    finally:
        if stream is not None:
            stream.close()


def read_first_numeric_tdms_channel(file_path: str) -> ChannelReadResult:
    with open_tdms_compatible(file_path) as tdms:
        file_props = getattr(tdms, "properties", {})
        channel_index = 0
        errors: List[str] = []

        for group in tdms.groups():
            group_name = getattr(group, "name", "")
            group_props = getattr(group, "properties", {})
            for channel in group.channels():
                channel_name = getattr(channel, "name", "")
                channel_props = getattr(channel, "properties", {})
                try:
                    values = clean_numeric_array(channel[:])
                    if values.size < MIN_CHANNEL_SAMPLES:
                        errors.append(f"{group_name}/{channel_name}: too short ({values.size})")
                        channel_index += 1
                        continue
                    if not np.any(np.isfinite(values)):
                        errors.append(f"{group_name}/{channel_name}: no finite values")
                        channel_index += 1
                        continue
                    fs = read_sample_rate_from_properties(channel_props, group_props, file_props)
                    return ChannelReadResult(
                        signal=values,
                        fs=fs,
                        used_group=str(group_name),
                        used_channel=str(channel_name),
                        channel_index=channel_index,
                    )
                except Exception as exc:
                    errors.append(f"{group_name}/{channel_name}: {exc}")
                channel_index += 1

    raise ValueError("No usable numeric TDMS channel. " + " | ".join(errors[:10]))


def preprocess_signal(values: np.ndarray, fs: float, highpass_hz: Optional[float] = HIGHPASS_HZ) -> np.ndarray:
    x = clean_numeric_array(values)
    if x.size == 0:
        return x
    x = x - np.mean(x)
    if highpass_hz and highpass_hz > 0 and fs > highpass_hz * 4 and x.size > 64:
        try:
            sos = signal.butter(4, highpass_hz, btype="highpass", fs=fs, output="sos")
            padlen = min(x.size - 1, 3 * (2 * len(sos) + 1))
            if padlen > 0:
                x = signal.sosfiltfilt(sos, x, padlen=padlen)
            else:
                x = signal.sosfilt(sos, x)
        except Exception:
            x = x - np.mean(x)
    return np.nan_to_num(x, nan=0.0, posinf=0.0, neginf=0.0)


def frame_signal(values: np.ndarray, fs: float, window_sec: float = WINDOW_SEC, hop_sec: float = HOP_SEC) -> List[Tuple[float, float, np.ndarray]]:
    window_len = max(1, int(round(window_sec * fs)))
    hop_len = max(1, int(round(hop_sec * fs)))
    if values.size < window_len:
        return []
    frames: List[Tuple[float, float, np.ndarray]] = []
    for start in range(0, values.size - window_len + 1, hop_len):
        end = start + window_len
        frames.append((start / fs, end / fs, values[start:end]))
    return frames


def spectral_features(frame: np.ndarray, fs: float) -> Dict[str, float]:
    x = np.asarray(frame, dtype=float)
    n = x.size
    if n == 0:
        return {}
    win = np.hanning(n)
    spectrum = np.fft.rfft(x * win)
    freqs = np.fft.rfftfreq(n, d=1.0 / fs)
    power = np.abs(spectrum) ** 2
    power = np.nan_to_num(power, nan=0.0, posinf=0.0, neginf=0.0)
    total_power = float(np.sum(power))
    eps = 1e-12
    if total_power <= eps:
        total_power = eps

    prob = power / total_power
    centroid = float(np.sum(freqs * prob))
    bandwidth = float(np.sqrt(np.sum(((freqs - centroid) ** 2) * prob)))
    entropy = float(-np.sum(prob * np.log2(prob + eps)) / max(np.log2(prob.size + eps), eps))
    flatness = float(np.exp(np.mean(np.log(power + eps))) / (np.mean(power) + eps))
    peak_idx = int(np.argmax(power)) if power.size else 0

    out = {
        "spectral_centroid": centroid,
        "spectral_bandwidth": bandwidth,
        "spectral_entropy": entropy,
        "spectral_flatness": flatness,
        "peak_freq": float(freqs[peak_idx]) if freqs.size else 0.0,
        "peak_amp": float(np.sqrt(power[peak_idx])) if power.size else 0.0,
    }
    for name, low, high in BAND_RANGES:
        mask = (freqs >= low) & (freqs < high)
        out[name] = float(np.sum(power[mask]) / total_power) if np.any(mask) else 0.0
    return out


def extract_window_features(frame: np.ndarray, fs: float) -> Dict[str, float]:
    x = np.asarray(frame, dtype=float)
    x = np.nan_to_num(x, nan=0.0, posinf=0.0, neginf=0.0)
    eps = 1e-12
    abs_x = np.abs(x)
    rms = float(np.sqrt(np.mean(x * x))) if x.size else 0.0
    std = float(np.std(x)) if x.size else 0.0
    mean_abs = float(np.mean(abs_x)) if x.size else 0.0
    peak_abs = float(np.max(abs_x)) if x.size else 0.0
    peak_to_peak = float(np.ptp(x)) if x.size else 0.0
    zcr = float(np.mean(np.diff(np.signbit(x)) != 0)) if x.size > 1 else 0.0

    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        skewness = safe_float(stats.skew(x, bias=False), 0.0) if x.size > 2 else 0.0
        kurtosis = safe_float(stats.kurtosis(x, fisher=False, bias=False), 0.0) if x.size > 3 else 0.0

    features = {
        "rms": rms,
        "std": std,
        "mean_abs": mean_abs,
        "peak_abs": peak_abs,
        "peak_to_peak": peak_to_peak,
        "crest_factor": peak_abs / (rms + eps),
        "skewness": skewness,
        "kurtosis": kurtosis,
        "impulse_factor": peak_abs / (mean_abs + eps),
        "shape_factor": rms / (mean_abs + eps),
        "zero_crossing_rate": zcr,
    }
    features.update(spectral_features(x, fs))

    try:
        envelope = np.abs(signal.hilbert(x))
    except Exception:
        envelope = abs_x
    env_rms = float(np.sqrt(np.mean(envelope * envelope))) if envelope.size else 0.0
    env_peak = float(np.max(envelope)) if envelope.size else 0.0
    with warnings.catch_warnings():
        warnings.simplefilter("ignore")
        env_kurtosis = safe_float(stats.kurtosis(envelope, fisher=False, bias=False), 0.0) if envelope.size > 3 else 0.0
    features.update(
        {
            "envelope_rms": env_rms,
            "envelope_kurtosis": env_kurtosis,
            "envelope_peak": env_peak,
            "envelope_crest_factor": env_peak / (env_rms + eps),
        }
    )

    return {k: finite_or_zero(v) for k, v in features.items()}


def extract_features_for_signal(values: np.ndarray, fs: float) -> Tuple[pd.DataFrame, List[Tuple[float, float]]]:
    frames = frame_signal(values, fs)
    feature_rows: List[Dict[str, float]] = []
    windows: List[Tuple[float, float]] = []
    for start_sec, end_sec, frame in frames:
        feature_rows.append(extract_window_features(frame, fs))
        windows.append((start_sec, end_sec))
    return pd.DataFrame(feature_rows), windows


class SegmentWiseOKReferenceAnomalyDetector:
    def __init__(
        self,
        knn_k: int = KNN_K,
        pca_variance: float = PCA_VARIANCE,
        pca_max_components: int = PCA_MAX_COMPONENTS,
        random_state: int = RANDOM_STATE,
    ):
        self.knn_k = knn_k
        self.pca_variance = pca_variance
        self.pca_max_components = pca_max_components
        self.random_state = random_state
        self.feature_names: List[str] = []
        self.scaler: Optional[RobustScaler] = None
        self.pca: Optional[PCA] = None
        self.nn: Optional[NearestNeighbors] = None
        self.mahalanobis_model: Optional[MinCovDet] = None
        self.train_feature_median: Optional[pd.Series] = None
        self.train_feature_iqr: Optional[pd.Series] = None
        self.reference_vectors: Optional[np.ndarray] = None

    def fit(self, feature_df: pd.DataFrame) -> "SegmentWiseOKReferenceAnomalyDetector":
        if feature_df.empty:
            raise ValueError("No training windows were extracted from OK samples.")

        clean_df = feature_df.replace([np.inf, -np.inf], np.nan).fillna(0.0)
        self.feature_names = list(clean_df.columns)
        self.train_feature_median = clean_df.median(axis=0)
        q75 = clean_df.quantile(0.75)
        q25 = clean_df.quantile(0.25)
        self.train_feature_iqr = (q75 - q25).replace(0.0, 1e-12).fillna(1e-12)

        self.scaler = RobustScaler()
        x_scaled = self.scaler.fit_transform(clean_df.values)
        x_scaled = np.nan_to_num(x_scaled, nan=0.0, posinf=0.0, neginf=0.0)

        max_components = max(1, min(self.pca_max_components, x_scaled.shape[0], x_scaled.shape[1]))
        preliminary = PCA(n_components=max_components, random_state=self.random_state)
        preliminary.fit(x_scaled)
        cumulative = np.cumsum(preliminary.explained_variance_ratio_)
        keep = int(np.searchsorted(cumulative, self.pca_variance) + 1)
        keep = max(1, min(keep, max_components))
        self.pca = PCA(n_components=keep, random_state=self.random_state)
        x_pca = self.pca.fit_transform(x_scaled)
        x_pca = np.nan_to_num(x_pca, nan=0.0, posinf=0.0, neginf=0.0)
        self.reference_vectors = x_pca

        n_neighbors = max(1, min(self.knn_k, x_pca.shape[0]))
        self.nn = NearestNeighbors(n_neighbors=n_neighbors, metric="euclidean")
        self.nn.fit(x_pca)

        self.mahalanobis_model = None
        if x_pca.shape[0] >= max(8, x_pca.shape[1] * 2):
            try:
                cov = MinCovDet(random_state=self.random_state, support_fraction=None)
                cov.fit(x_pca)
                test_dist = cov.mahalanobis(x_pca[: min(5, x_pca.shape[0])])
                if np.all(np.isfinite(test_dist)):
                    self.mahalanobis_model = cov
            except Exception:
                self.mahalanobis_model = None
        return self

    def transform_features(self, feature_df: pd.DataFrame) -> Tuple[pd.DataFrame, np.ndarray]:
        if self.scaler is None or self.pca is None:
            raise RuntimeError("Detector is not fitted.")
        aligned = feature_df.reindex(columns=self.feature_names, fill_value=0.0)
        aligned = aligned.replace([np.inf, -np.inf], np.nan).fillna(0.0)
        x_scaled = self.scaler.transform(aligned.values)
        x_scaled = np.nan_to_num(x_scaled, nan=0.0, posinf=0.0, neginf=0.0)
        x_pca = self.pca.transform(x_scaled)
        x_pca = np.nan_to_num(x_pca, nan=0.0, posinf=0.0, neginf=0.0)
        return aligned, x_pca

    def score_windows(self, feature_df: pd.DataFrame) -> pd.DataFrame:
        if self.nn is None:
            raise RuntimeError("Detector is not fitted.")
        aligned, x_pca = self.transform_features(feature_df)
        distances, _ = self.nn.kneighbors(x_pca)
        knn_scores = np.mean(distances, axis=1)

        if self.mahalanobis_model is not None:
            try:
                mahalanobis_scores = self.mahalanobis_model.mahalanobis(x_pca)
                mahalanobis_scores = np.sqrt(np.maximum(mahalanobis_scores, 0.0))
            except Exception:
                mahalanobis_scores = np.full(x_pca.shape[0], np.nan)
        else:
            mahalanobis_scores = np.full(x_pca.shape[0], np.nan)

        final_scores = knn_scores
        return pd.DataFrame(
            {
                "window_score": np.nan_to_num(final_scores, nan=0.0, posinf=0.0, neginf=0.0),
                "knn_score": np.nan_to_num(knn_scores, nan=0.0, posinf=0.0, neginf=0.0),
                "mahalanobis_score": mahalanobis_scores,
            },
            index=aligned.index,
        )

    def top_contributing_features(self, feature_row: pd.Series, top_n: int = 5) -> str:
        if self.train_feature_median is None or self.train_feature_iqr is None:
            return ""
        aligned = feature_row.reindex(self.feature_names).replace([np.inf, -np.inf], np.nan).fillna(0.0)
        robust_z = (aligned - self.train_feature_median).abs() / self.train_feature_iqr
        robust_z = robust_z.replace([np.inf, -np.inf], np.nan).fillna(0.0)
        top = robust_z.sort_values(ascending=False).head(top_n)
        return ";".join(f"{name}:{value:.3g}" for name, value in top.items())


def collect_training_windows(
    samples: Sequence[MotorSample],
    train_sample_ids: Sequence[str],
    bad_rows: List[Dict[str, object]],
) -> pd.DataFrame:
    train_set = set(train_sample_ids)
    rows: List[pd.DataFrame] = []
    for sample in tqdm([s for s in samples if s.sample_id in train_set], desc="Extract train OK windows"):
        for direction, file_path in [("forward", sample.forward_file), ("reverse", sample.reverse_file)]:
            if not file_path:
                continue
            try:
                read_result = read_first_numeric_tdms_channel(file_path)
                x = preprocess_signal(read_result.signal, read_result.fs)
                feature_df, windows = extract_features_for_signal(x, read_result.fs)
                if feature_df.empty:
                    bad_rows.append(
                        {
                            "file": file_path,
                            "sample_id": sample.sample_id,
                            "direction": direction,
                            "reason": "signal shorter than one analysis window",
                        }
                    )
                    continue
                rows.append(feature_df)
            except Exception as exc:
                bad_rows.append(
                    {
                        "file": file_path,
                        "sample_id": sample.sample_id,
                        "direction": direction,
                        "reason": str(exc),
                    }
                )
    if not rows:
        return pd.DataFrame()
    return pd.concat(rows, ignore_index=True)


def aggregate_window_scores(scores: Sequence[float]) -> Dict[str, float]:
    arr = np.asarray(scores, dtype=float)
    arr = arr[np.isfinite(arr)]
    if arr.size == 0:
        return {
            "score_mean": np.nan,
            "score_median": np.nan,
            "score_p95": np.nan,
            "score_p99": np.nan,
            "score_max": np.nan,
            "score_top5_mean": np.nan,
            "score_top10_mean": np.nan,
        }
    return {
        "score_mean": float(np.mean(arr)),
        "score_median": float(np.median(arr)),
        "score_p95": float(np.percentile(arr, 95)),
        "score_p99": float(np.percentile(arr, 99)),
        "score_max": float(np.max(arr)),
        "score_top5_mean": top_mean(arr, 0.05),
        "score_top10_mean": top_mean(arr, 0.10),
    }


def score_direction(
    detector: SegmentWiseOKReferenceAnomalyDetector,
    sample: MotorSample,
    direction: str,
    file_path: str,
    bad_rows: List[Dict[str, object]],
) -> DirectionScore:
    try:
        read_result = read_first_numeric_tdms_channel(file_path)
        x = preprocess_signal(read_result.signal, read_result.fs)
        feature_df, windows = extract_features_for_signal(x, read_result.fs)
        if feature_df.empty:
            reason = "signal shorter than one analysis window"
            bad_rows.append({"file": file_path, "sample_id": sample.sample_id, "direction": direction, "reason": reason})
            return DirectionScore(direction=direction, score=np.nan, stats=aggregate_window_scores([]), error=reason)

        score_df = detector.score_windows(feature_df)
        window_rows: List[Dict[str, object]] = []
        for i, (start_sec, end_sec) in enumerate(windows):
            feature_row = feature_df.iloc[i]
            row = {
                "sample_id": sample.sample_id,
                "label": sample.label,
                "batch": sample.batch,
                "direction": direction,
                "source_file": file_path,
                "window_start_sec": float(start_sec),
                "window_end_sec": float(end_sec),
                "window_score": float(score_df.iloc[i]["window_score"]),
                "knn_score": float(score_df.iloc[i]["knn_score"]),
                "mahalanobis_score": safe_float(score_df.iloc[i]["mahalanobis_score"], np.nan),
                "top_contributing_features": detector.top_contributing_features(feature_row),
            }
            window_rows.append(row)

        scores = [float(r["window_score"]) for r in window_rows]
        stats_row = aggregate_window_scores(scores)
        direction_score = 0.6 * stats_row["score_top5_mean"] + 0.4 * stats_row["score_p95"]
        return DirectionScore(
            direction=direction,
            score=float(direction_score),
            stats=stats_row,
            used_group=read_result.used_group,
            used_channel=read_result.used_channel,
            window_count=len(window_rows),
            window_rows=window_rows,
        )
    except Exception as exc:
        bad_rows.append(
            {
                "file": file_path,
                "sample_id": sample.sample_id,
                "direction": direction,
                "reason": str(exc),
                "traceback": traceback.format_exc(limit=3),
            }
        )
        return DirectionScore(direction=direction, score=np.nan, stats=aggregate_window_scores([]), error=str(exc))


def score_motor_samples(
    detector: SegmentWiseOKReferenceAnomalyDetector,
    samples: Sequence[MotorSample],
    bad_rows: List[Dict[str, object]],
) -> Tuple[pd.DataFrame, pd.DataFrame]:
    sample_rows: List[Dict[str, object]] = []
    window_rows: List[Dict[str, object]] = []

    for sample in tqdm(samples, desc="Score motor samples"):
        forward = score_direction(detector, sample, "forward", sample.forward_file, bad_rows) if sample.forward_file else None
        reverse = score_direction(detector, sample, "reverse", sample.reverse_file, bad_rows) if sample.reverse_file else None

        direction_scores = {
            "forward": forward.score if forward is not None else np.nan,
            "reverse": reverse.score if reverse is not None else np.nan,
        }
        available = {k: v for k, v in direction_scores.items() if np.isfinite(v)}
        if available:
            source_direction, final_score = max(available.items(), key=lambda kv: kv[1])
        else:
            source_direction, final_score = "", np.nan

        all_direction_window_scores: List[float] = []
        for ds in [forward, reverse]:
            if ds is None:
                continue
            window_rows.extend(ds.window_rows)
            all_direction_window_scores.extend(float(r["window_score"]) for r in ds.window_rows)

        stats_row = aggregate_window_scores(all_direction_window_scores)
        row = {
            "sample_id": sample.sample_id,
            "label": sample.label,
            "batch": sample.batch,
            "final_score": final_score,
            "forward_score": direction_scores["forward"],
            "reverse_score": direction_scores["reverse"],
            "final_score_source_direction": source_direction,
            "has_forward": sample.has_forward,
            "has_reverse": sample.has_reverse,
            "missing_direction": sample.missing_direction,
            "forward_file": sample.forward_file,
            "reverse_file": sample.reverse_file,
            "forward_used_group": forward.used_group if forward is not None else "",
            "forward_used_channel": forward.used_channel if forward is not None else "",
            "reverse_used_group": reverse.used_group if reverse is not None else "",
            "reverse_used_channel": reverse.used_channel if reverse is not None else "",
            "forward_window_count": forward.window_count if forward is not None else 0,
            "reverse_window_count": reverse.window_count if reverse is not None else 0,
        }
        row.update(stats_row)
        sample_rows.append(row)

    sample_df = pd.DataFrame(sample_rows)
    window_df = pd.DataFrame(window_rows)
    for col in SAMPLE_SCORE_COLUMNS:
        if col not in sample_df.columns:
            sample_df[col] = np.nan if "score" in col or "count" in col else ""
    for col in WINDOW_SCORE_COLUMNS:
        if col not in window_df.columns:
            window_df[col] = np.nan if "score" in col or "sec" in col else ""
    return sample_df[SAMPLE_SCORE_COLUMNS], window_df[WINDOW_SCORE_COLUMNS]


def choose_training_samples(samples: Sequence[MotorSample]) -> Tuple[List[str], str]:
    batch1_ok = sorted([s.sample_id for s in samples if s.label == "OK" and s.batch == "batch1"])
    if batch1_ok:
        if len(batch1_ok) < MIN_TRAIN_OK_SAMPLES:
            raise ValueError(f"batch1 OK sample count is insufficient: {len(batch1_ok)}")
        return batch1_ok, "batch1_ok"

    unknown_ok = sorted([s.sample_id for s in samples if s.label == "OK" and s.batch == "unknown_batch"])
    if not unknown_ok:
        raise ValueError("No batch1 OK samples and no unknown_batch OK samples are available for fallback training.")
    split_n = max(1, int(math.ceil(len(unknown_ok) * 0.60)))
    return unknown_ok[:split_n], "unknown_batch_ok_first_60_percent"


def build_thresholds(sample_df: pd.DataFrame, train_sample_ids: Sequence[str]) -> Dict[str, float]:
    train_scores = sample_df[sample_df["sample_id"].isin(train_sample_ids)]["final_score"].dropna().astype(float).values
    if train_scores.size == 0:
        raise ValueError("No valid final_score for training OK samples; cannot build thresholds.")
    return {name: float(np.percentile(train_scores, pct)) for name, pct in THRESHOLD_PERCENTILES.items()}


def evaluate_thresholds(sample_df: pd.DataFrame, thresholds: Dict[str, float]) -> pd.DataFrame:
    rows: List[Dict[str, object]] = []
    eval_df = sample_df[sample_df["final_score"].notna()].copy()
    labels = eval_df["label"].astype(str).values

    auc = np.nan
    if {"OK", "NG"}.issubset(set(labels)):
        try:
            y_true = (eval_df["label"].values == "NG").astype(int)
            auc = float(roc_auc_score(y_true, eval_df["final_score"].astype(float).values))
        except Exception:
            auc = np.nan

    for name, value in thresholds.items():
        pred_ng = eval_df["final_score"].astype(float).values > value
        is_ok = eval_df["label"].values == "OK"
        is_ng = eval_df["label"].values == "NG"
        row = {
            "threshold_name": name,
            "threshold_value": value,
            "batch1_ok_false_reject_rate": rate_for_mask(pred_ng, is_ok & (eval_df["batch"].values == "batch1")),
            "batch2_ok_false_reject_rate": rate_for_mask(pred_ng, is_ok & (eval_df["batch"].values == "batch2")),
            "batch3_ok_false_reject_rate": rate_for_mask(pred_ng, is_ok & (eval_df["batch"].values == "batch3")),
            "unknown_batch_ok_false_reject_rate": rate_for_mask(pred_ng, is_ok & (eval_df["batch"].values == "unknown_batch")),
            "all_ok_false_reject_rate": rate_for_mask(pred_ng, is_ok),
            "ng_detection_rate": rate_for_mask(pred_ng, is_ng),
            "ok_pred_ok": int(np.sum(is_ok & ~pred_ng)),
            "ok_pred_ng": int(np.sum(is_ok & pred_ng)),
            "ng_pred_ok": int(np.sum(is_ng & ~pred_ng)),
            "ng_pred_ng": int(np.sum(is_ng & pred_ng)),
            "auc": auc,
        }
        rows.append(row)
    return pd.DataFrame(rows)


def rate_for_mask(pred_positive: np.ndarray, mask: np.ndarray) -> float:
    if int(np.sum(mask)) == 0:
        return np.nan
    return float(np.mean(pred_positive[mask]))


def add_threshold_predictions(sample_df: pd.DataFrame, thresholds: Dict[str, float]) -> pd.DataFrame:
    out = sample_df.copy()
    for name, value in thresholds.items():
        out[f"threshold_{name}_pred"] = np.where(out["final_score"].astype(float) > value, "NG", "OK")
    for col in ["threshold_P95_pred", "threshold_P97_5_pred", "threshold_P99_pred", "threshold_P99_5_pred"]:
        if col not in out.columns:
            out[col] = ""
    return out[SAMPLE_SCORE_COLUMNS]


def write_csv(path: Path, df: pd.DataFrame, columns: Optional[Sequence[str]] = None) -> None:
    if columns is not None:
        for col in columns:
            if col not in df.columns:
                df[col] = ""
        df = df[list(columns)]
    df.to_csv(path, index=False, encoding="utf-8-sig")


def make_placeholder_plot(path: Path, title: str, message: str = "No data") -> None:
    fig, ax = plt.subplots(figsize=(8, 4))
    ax.axis("off")
    ax.text(0.5, 0.55, title, ha="center", va="center", fontsize=14)
    ax.text(0.5, 0.4, message, ha="center", va="center", fontsize=10)
    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def boxplot_with_labels(ax: plt.Axes, data: Sequence[np.ndarray], labels: Sequence[str]) -> None:
    try:
        ax.boxplot(data, tick_labels=labels, showfliers=True)
    except TypeError:
        ax.boxplot(data, labels=labels, showfliers=True)


def plot_sample_score_distribution_by_label(sample_df: pd.DataFrame, output_dir: Path) -> None:
    path = output_dir / "sample_score_distribution_by_label.png"
    df = sample_df[sample_df["final_score"].notna()].copy()
    if df.empty:
        make_placeholder_plot(path, "Sample score by label")
        return
    labels = [label for label in ["OK", "NG", "UNKNOWN"] if label in set(df["label"])]
    data = [df[df["label"] == label]["final_score"].astype(float).values for label in labels]
    fig, ax = plt.subplots(figsize=(8, 5))
    boxplot_with_labels(ax, data, labels)
    for i, values in enumerate(data, start=1):
        ax.scatter(np.full(len(values), i) + np.random.default_rng(RANDOM_STATE).normal(0, 0.025, len(values)), values, s=16, alpha=0.7)
    ax.set_xlabel("label")
    ax.set_ylabel("final_score")
    ax.set_title("Sample final_score distribution by label")
    ax.grid(True, axis="y", alpha=0.3)
    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def plot_sample_score_distribution_by_batch(sample_df: pd.DataFrame, output_dir: Path) -> None:
    path = output_dir / "sample_score_distribution_by_batch.png"
    df = sample_df[(sample_df["label"] == "OK") & sample_df["final_score"].notna()].copy()
    if df.empty:
        make_placeholder_plot(path, "OK sample score by batch")
        return
    batches = [b for b in ["batch1", "batch2", "batch3", "unknown_batch"] if b in set(df["batch"])]
    data = [df[df["batch"] == batch]["final_score"].astype(float).values for batch in batches]
    fig, ax = plt.subplots(figsize=(9, 5))
    boxplot_with_labels(ax, data, batches)
    for i, values in enumerate(data, start=1):
        ax.scatter(np.full(len(values), i) + np.random.default_rng(RANDOM_STATE + i).normal(0, 0.025, len(values)), values, s=16, alpha=0.7)
    ax.set_xlabel("batch")
    ax.set_ylabel("final_score")
    ax.set_title("OK final_score distribution by batch")
    ax.grid(True, axis="y", alpha=0.3)
    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def plot_threshold_tradeoff(threshold_report: pd.DataFrame, output_dir: Path) -> None:
    path = output_dir / "threshold_tradeoff.png"
    if threshold_report.empty:
        make_placeholder_plot(path, "Threshold tradeoff")
        return
    x = np.arange(len(threshold_report))
    fig, ax = plt.subplots(figsize=(8, 5))
    ax.plot(x, threshold_report["all_ok_false_reject_rate"].astype(float), marker="o", label="OK false reject rate")
    ax.plot(x, threshold_report["ng_detection_rate"].astype(float), marker="o", label="NG detection rate")
    ax.set_xticks(x)
    ax.set_xticklabels(threshold_report["threshold_name"].astype(str).values)
    ax.set_ylim(-0.02, 1.02)
    ax.set_ylabel("rate")
    ax.set_title("Threshold tradeoff")
    ax.grid(True, axis="y", alpha=0.3)
    ax.legend()
    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def plot_per_motor_score_bar(sample_df: pd.DataFrame, thresholds: Dict[str, float], output_dir: Path) -> None:
    path = output_dir / "per_motor_score_bar.png"
    df = sample_df[sample_df["final_score"].notna()].sort_values("final_score").copy()
    if df.empty:
        make_placeholder_plot(path, "Per motor score bar")
        return
    fig_width = max(10, min(28, 0.25 * len(df) + 6))
    fig, ax = plt.subplots(figsize=(fig_width, 6))
    colors = np.where(df["label"].values == "NG", "#d62728", "#1f77b4")
    ax.bar(np.arange(len(df)), df["final_score"].astype(float).values, color=colors, alpha=0.85)
    for name, value in thresholds.items():
        ax.axhline(value, linestyle="--", linewidth=1.2, label=name)
    ax.set_xticks(np.arange(len(df)))
    ax.set_xticklabels(df["sample_id"].astype(str).values, rotation=90, fontsize=7)
    ax.set_ylabel("final_score")
    ax.set_title("Per motor final_score")
    ax.grid(True, axis="y", alpha=0.25)
    ax.legend(loc="upper left")
    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def plot_forward_reverse_score_compare(sample_df: pd.DataFrame, output_dir: Path) -> None:
    path = output_dir / "forward_reverse_score_compare.png"
    df = sample_df[(sample_df["forward_score"].notna()) | (sample_df["reverse_score"].notna())].copy()
    if df.empty:
        make_placeholder_plot(path, "Forward/reverse score compare")
        return
    df = df.sort_values("final_score")
    x = np.arange(len(df))
    fig_width = max(10, min(28, 0.25 * len(df) + 6))
    fig, ax = plt.subplots(figsize=(fig_width, 6))
    ax.scatter(x, df["forward_score"].astype(float).values, s=25, label="forward_score", alpha=0.8)
    ax.scatter(x, df["reverse_score"].astype(float).values, s=25, label="reverse_score", alpha=0.8)
    for i in range(len(df)):
        f = safe_float(df.iloc[i]["forward_score"], np.nan)
        r = safe_float(df.iloc[i]["reverse_score"], np.nan)
        if np.isfinite(f) and np.isfinite(r):
            ax.plot([i, i], [f, r], color="#999999", linewidth=0.7, alpha=0.6)
    ax.set_xticks(x)
    ax.set_xticklabels(df["sample_id"].astype(str).values, rotation=90, fontsize=7)
    ax.set_ylabel("direction_score")
    ax.set_title("Forward vs reverse anomaly score")
    ax.grid(True, axis="y", alpha=0.25)
    ax.legend()
    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def plot_top_anomaly_window_examples(window_df: pd.DataFrame, output_dir: Path) -> None:
    path = output_dir / "top_anomaly_window_examples.png"
    df = window_df[window_df["window_score"].notna()].sort_values("window_score", ascending=False).head(4)
    if df.empty:
        make_placeholder_plot(path, "Top anomaly window examples")
        return

    fig, axes = plt.subplots(len(df), 2, figsize=(12, max(3, 2.8 * len(df))))
    if len(df) == 1:
        axes = np.asarray([axes])

    for row_idx, (_, row) in enumerate(df.iterrows()):
        file_path = str(row["source_file"])
        start_sec = safe_float(row["window_start_sec"], 0.0)
        end_sec = safe_float(row["window_end_sec"], start_sec + WINDOW_SEC)
        try:
            read_result = read_first_numeric_tdms_channel(file_path)
            x = preprocess_signal(read_result.signal, read_result.fs)
            start = max(0, int(round(start_sec * read_result.fs)))
            end = min(x.size, int(round(end_sec * read_result.fs)))
            segment = x[start:end]
            t = np.arange(segment.size) / read_result.fs + start_sec
            axes[row_idx, 0].plot(t, segment, linewidth=0.8)
            axes[row_idx, 0].set_title(f"{row['sample_id']} {row['direction']} {start_sec:.2f}s score={safe_float(row['window_score'], 0):.3g}")
            axes[row_idx, 0].set_xlabel("sec")
            axes[row_idx, 0].set_ylabel("amplitude")
            if segment.size > 4:
                freqs, psd = signal.welch(segment, fs=read_result.fs, nperseg=min(2048, segment.size))
                axes[row_idx, 1].semilogy(freqs, psd + 1e-18, linewidth=0.8)
                axes[row_idx, 1].set_xlim(0, min(20000, read_result.fs / 2))
            axes[row_idx, 1].set_title("Spectrum")
            axes[row_idx, 1].set_xlabel("Hz")
            axes[row_idx, 1].set_ylabel("PSD")
        except Exception as exc:
            axes[row_idx, 0].text(0.5, 0.5, f"Failed to read window: {exc}", ha="center", va="center")
            axes[row_idx, 0].axis("off")
            axes[row_idx, 1].axis("off")

    fig.tight_layout()
    fig.savefig(path, dpi=150)
    plt.close(fig)


def create_plots(sample_df: pd.DataFrame, window_df: pd.DataFrame, threshold_report: pd.DataFrame, thresholds: Dict[str, float], output_dir: Path) -> None:
    plot_sample_score_distribution_by_label(sample_df, output_dir)
    plot_sample_score_distribution_by_batch(sample_df, output_dir)
    plot_threshold_tradeoff(threshold_report, output_dir)
    plot_per_motor_score_bar(sample_df, thresholds, output_dir)
    plot_forward_reverse_score_compare(sample_df, output_dir)
    plot_top_anomaly_window_examples(window_df, output_dir)


def batch_drift_sentence(sample_df: pd.DataFrame) -> str:
    ok_df = sample_df[(sample_df["label"] == "OK") & sample_df["final_score"].notna()]
    batch1 = ok_df[ok_df["batch"] == "batch1"]["final_score"].astype(float)
    if batch1.empty:
        return "No batch1 OK score distribution is available for drift comparison."
    base_median = float(batch1.median())
    parts = []
    for batch in ["batch2", "batch3", "unknown_batch"]:
        scores = ok_df[ok_df["batch"] == batch]["final_score"].astype(float)
        if scores.empty:
            parts.append(f"{batch}: no OK samples")
        else:
            ratio = float(scores.median() / base_median) if base_median > 0 else np.nan
            parts.append(f"{batch}: median={scores.median():.6g}, ratio_to_batch1={ratio:.3g}")
    return "; ".join(parts)


def recommended_threshold(threshold_report: pd.DataFrame) -> str:
    if threshold_report.empty:
        return ""
    df = threshold_report.copy()
    score = df["ng_detection_rate"].fillna(0.0) - df["all_ok_false_reject_rate"].fillna(0.0)
    idx = int(score.idxmax())
    return str(df.loc[idx, "threshold_name"])


def generate_experiment_summary(
    output_path: Path,
    sample_df: pd.DataFrame,
    window_df: pd.DataFrame,
    threshold_report: pd.DataFrame,
    thresholds: Dict[str, float],
    train_sample_ids: Sequence[str],
    split_mode: str,
    detector: SegmentWiseOKReferenceAnomalyDetector,
) -> None:
    valid_scores = sample_df[sample_df["final_score"].notna()]
    ok_count = int(np.sum(sample_df["label"].values == "OK"))
    ng_count = int(np.sum(sample_df["label"].values == "NG"))
    train_count = len(train_sample_ids)
    test_ok_count = max(0, ok_count - train_count)
    top10 = valid_scores.sort_values("final_score", ascending=False).head(10)

    ok_median = sample_df[(sample_df["label"] == "OK") & sample_df["final_score"].notna()]["final_score"].astype(float).median()
    ng_median = sample_df[(sample_df["label"] == "NG") & sample_df["final_score"].notna()]["final_score"].astype(float).median()
    separation = "Cannot judge because OK or NG scores are missing."
    if np.isfinite(ok_median) and np.isfinite(ng_median):
        separation = "NG median is higher than OK median." if ng_median > ok_median else "NG median is not higher than OK median."

    lines = [
        "# OK-only vibration anomaly experiment summary",
        "",
        "## Experiment design",
        "",
        "- This experiment uses the motor sample as the unit, not the individual TDMS file.",
        "- Forward and reverse TDMS files are treated as two directions of the same motor.",
        "- Training uses only OK motor samples from batch1 when batch1 exists.",
        "- If batch1 is absent, unknown_batch OK samples are sorted by sample_id and the first 60% are used as a temporary training split.",
        "- Forward and reverse windows from training OK motors both enter the OK reference library.",
        "- During inference, forward and reverse anomaly scores are calculated separately.",
        "- The final motor score is max(forward_score, reverse_score).",
        "- This max rule is used because an abnormal sound in either direction should mark the motor as risky; averaging could dilute one-direction anomalies.",
        "- The script reads the first usable numeric TDMS channel and records the used group/channel for inspection.",
        "",
        "## Counts",
        "",
        f"- Split mode: {split_mode}",
        f"- Training OK motor count: {train_count}",
        f"- Test/generalization OK motor count: {test_ok_count}",
        f"- NG motor count: {ng_count}",
        f"- Scored motor count: {len(valid_scores)}",
        f"- Scored window count: {len(window_df)}",
        f"- PCA components: {detector.pca.n_components_ if detector.pca is not None else 'N/A'}",
        f"- Mahalanobis enabled: {detector.mahalanobis_model is not None}",
        "",
        "## Thresholds",
        "",
    ]
    for name, value in thresholds.items():
        lines.append(f"- {name}: {value:.8g}")

    lines.extend(["", "## Threshold performance", ""])
    if threshold_report.empty:
        lines.append("No threshold report was generated.")
    else:
        for _, row in threshold_report.iterrows():
            lines.append(
                "- {name}: OK_false_reject={okfr:.3g}, NG_detection={ngdr:.3g}, "
                "confusion OK->OK/OK->NG/NG->OK/NG->NG = {ok_ok}/{ok_ng}/{ng_ok}/{ng_ng}, AUC={auc}".format(
                    name=row["threshold_name"],
                    okfr=safe_float(row["all_ok_false_reject_rate"], np.nan),
                    ngdr=safe_float(row["ng_detection_rate"], np.nan),
                    ok_ok=int(row["ok_pred_ok"]),
                    ok_ng=int(row["ok_pred_ng"]),
                    ng_ok=int(row["ng_pred_ok"]),
                    ng_ng=int(row["ng_pred_ng"]),
                    auc="N/A" if not np.isfinite(safe_float(row["auc"], np.nan)) else f"{safe_float(row['auc']):.4f}",
                )
            )

    lines.extend(
        [
            "",
            "## Main observations",
            "",
            f"- OK median final_score: {'N/A' if not np.isfinite(safe_float(ok_median, np.nan)) else f'{ok_median:.8g}'}",
            f"- NG median final_score: {'N/A' if not np.isfinite(safe_float(ng_median, np.nan)) else f'{ng_median:.8g}'}",
            f"- NG vs OK: {separation}",
            f"- OK batch drift check: {batch_drift_sentence(sample_df)}",
            f"- Recommended threshold: {recommended_threshold(threshold_report) or 'N/A'}",
            "",
            "## Top 10 highest scoring motors",
            "",
        ]
    )

    if top10.empty:
        lines.append("No scored motors.")
    else:
        for _, row in top10.iterrows():
            lines.append(
                f"- {row['sample_id']} label={row['label']} batch={row['batch']} "
                f"final_score={safe_float(row['final_score'], 0):.8g} source={row['final_score_source_direction']}"
            )

    lines.extend(["", "## Main anomalous windows for high-score motors", ""])
    if window_df.empty:
        lines.append("No window scores.")
    else:
        high_ids = list(top10["sample_id"].astype(str).values)
        top_windows = (
            window_df[window_df["sample_id"].astype(str).isin(high_ids)]
            .sort_values("window_score", ascending=False)
            .head(20)
        )
        for _, row in top_windows.iterrows():
            lines.append(
                f"- {row['sample_id']} {row['direction']} {safe_float(row['window_start_sec'], 0):.3f}-"
                f"{safe_float(row['window_end_sec'], 0):.3f}s score={safe_float(row['window_score'], 0):.8g} "
                f"features={row['top_contributing_features']}"
            )

    output_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def ensure_output_dir(path: str) -> Path:
    out = Path(path)
    out.mkdir(parents=True, exist_ok=True)
    return out


def main() -> None:
    output_dir = ensure_output_dir(OUTPUT_DIR)
    bad_rows: List[Dict[str, object]] = []

    tdms_files = find_tdms_files(DATA_ROOT)
    if not tdms_files:
        bad_df = pd.DataFrame(
            [
                {
                    "file": "",
                    "sample_id": "",
                    "direction": "",
                    "reason": f"No TDMS files found under DATA_ROOT: {DATA_ROOT}",
                }
            ]
        )
        write_csv(output_dir / "bad_files.csv", bad_df, BAD_FILE_COLUMNS)
        write_csv(output_dir / "duplicate_files.csv", pd.DataFrame(columns=DUPLICATE_FILE_COLUMNS), DUPLICATE_FILE_COLUMNS)
        write_csv(output_dir / "label_conflict.csv", pd.DataFrame(columns=LABEL_CONFLICT_COLUMNS), LABEL_CONFLICT_COLUMNS)
        write_csv(output_dir / "sample_scores.csv", pd.DataFrame(columns=SAMPLE_SCORE_COLUMNS), SAMPLE_SCORE_COLUMNS)
        write_csv(output_dir / "window_scores.csv", pd.DataFrame(columns=WINDOW_SCORE_COLUMNS), WINDOW_SCORE_COLUMNS)
        write_csv(output_dir / "top_anomaly_windows.csv", pd.DataFrame(columns=WINDOW_SCORE_COLUMNS), WINDOW_SCORE_COLUMNS)
        write_csv(output_dir / "threshold_report.csv", pd.DataFrame())
        create_plots(pd.DataFrame(columns=SAMPLE_SCORE_COLUMNS), pd.DataFrame(columns=WINDOW_SCORE_COLUMNS), pd.DataFrame(), {}, output_dir)
        (output_dir / "experiment_summary.md").write_text(
            f"# OK-only vibration anomaly experiment summary\n\nNo TDMS files found under `{DATA_ROOT}`.\n",
            encoding="utf-8",
        )
        raise SystemExit(f"No TDMS files found under DATA_ROOT: {DATA_ROOT}")

    samples, duplicate_rows, conflict_rows = build_motor_samples(tdms_files)
    write_csv(output_dir / "duplicate_files.csv", pd.DataFrame(duplicate_rows), DUPLICATE_FILE_COLUMNS)
    write_csv(output_dir / "label_conflict.csv", pd.DataFrame(conflict_rows), LABEL_CONFLICT_COLUMNS)

    train_sample_ids, split_mode = choose_training_samples(samples)
    train_features = collect_training_windows(samples, train_sample_ids, bad_rows)
    if train_features.empty:
        write_csv(output_dir / "bad_files.csv", pd.DataFrame(bad_rows), BAD_FILE_COLUMNS)
        raise SystemExit("No training windows extracted from selected OK samples. Check bad_files.csv.")

    detector = SegmentWiseOKReferenceAnomalyDetector().fit(train_features)
    sample_df, window_df = score_motor_samples(detector, samples, bad_rows)
    thresholds = build_thresholds(sample_df, train_sample_ids)
    sample_df = add_threshold_predictions(sample_df, thresholds)
    threshold_report = evaluate_thresholds(sample_df, thresholds)
    top_df = (
        window_df[window_df["window_score"].notna()]
        .sort_values(["sample_id", "window_score"], ascending=[True, False])
        .groupby("sample_id", as_index=False, group_keys=False)
        .head(TOP_WINDOWS_PER_SAMPLE)
    )

    write_csv(output_dir / "sample_scores.csv", sample_df, SAMPLE_SCORE_COLUMNS)
    write_csv(output_dir / "window_scores.csv", window_df, WINDOW_SCORE_COLUMNS)
    write_csv(output_dir / "top_anomaly_windows.csv", top_df, WINDOW_SCORE_COLUMNS)
    write_csv(output_dir / "threshold_report.csv", threshold_report)
    write_csv(output_dir / "bad_files.csv", pd.DataFrame(bad_rows), BAD_FILE_COLUMNS)

    create_plots(sample_df, window_df, threshold_report, thresholds, output_dir)
    generate_experiment_summary(
        output_path=output_dir / "experiment_summary.md",
        sample_df=sample_df,
        window_df=window_df,
        threshold_report=threshold_report,
        thresholds=thresholds,
        train_sample_ids=train_sample_ids,
        split_mode=split_mode,
        detector=detector,
    )

    print("OK-only anomaly experiment finished.")
    print(f"TDMS files: {len(tdms_files)}")
    print(f"Motor samples: {len(samples)}")
    print(f"Training OK samples: {len(train_sample_ids)}")
    print(f"Output directory: {Path(OUTPUT_DIR).resolve()}")


if __name__ == "__main__":
    main()
