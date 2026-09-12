"""TDMS preprocessing matching NI R101 tools/infer_tdms_r101_0824.py."""
from pathlib import Path

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
from PIL import Image
from scipy.signal import stft
import tdms_to_wav as tdms_base
from utils.utils import preprocess_input


def prepare(tdms_path: Path) -> tuple[Image.Image, np.ndarray]:
    with tdms_base.open_tdms_compatible(tdms_path) as tdms:
        available = [(g, c) for g in tdms.groups() for c in g.channels() if len(c) > 0]
        if not available:
            raise ValueError("No nonempty TDMS channel")
        explicit = [(g, c) for g, c in available if c.name.strip().lower() == "ch1"]
        group, channel = (explicit or available)[0]
        rate = tdms_base.sample_rate_from_properties(channel.properties)
        if rate is None:
            rate = tdms_base.sample_rate_from_properties(group.properties)
        if rate is None:
            rate = tdms_base.sample_rate_from_properties(tdms.properties)
        if rate is None:
            raise ValueError("TDMS sample rate missing")
        rate = tdms_base.wav_sample_rate(rate, tdms_path, group.name, channel.name)
        data = np.asarray(channel[:], dtype=np.float64).reshape(-1)
    if rate != 51200 or len(data) != 153600:
        raise ValueError(f"R101 requires 51200 Hz, 3 seconds; got {rate} Hz, {len(data)} samples")
    if not np.isfinite(data).all():
        raise ValueError("TDMS contains NaN or Inf")

    _, _, zxx = stft(data, fs=rate, window="hann", nperseg=512,
                     noverlap=256, boundary=None, padded=False)
    strength = np.abs(zxx).astype(np.float32, copy=False)
    median = np.median(strength, axis=1).astype(np.float32, copy=False)
    positive = median[median > 0]
    eps = float(max(np.finfo(np.float32).eps, np.min(positive) * 1e-6 if positive.size else 1e-12))
    denominator = np.where(median > eps, median, eps).astype(np.float32, copy=False)
    ratio = np.nan_to_num(strength / denominator[:, None], nan=0.0, posinf=5.0, neginf=0.0).astype(np.float32, copy=False)
    if ratio.shape != (257, 599):
        raise ValueError("Spectrogram shape mismatch: " + str(ratio.shape))
    rgb = plt.get_cmap("jet")(np.flipud(np.clip(ratio / 5.0, 0.0, 1.0)), bytes=True)[:, :, :3]
    image = Image.fromarray(rgb, mode="RGB")
    tensor = np.transpose(preprocess_input(np.asarray(image, dtype=np.float32)), (2, 0, 1)).astype(np.float32)
    return image, tensor
