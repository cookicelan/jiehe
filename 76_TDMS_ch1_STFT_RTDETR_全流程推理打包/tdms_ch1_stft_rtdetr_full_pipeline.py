#!/usr/bin/env python
from __future__ import annotations

import argparse
import json
from pathlib import Path

import matplotlib

matplotlib.use("Agg")

import matplotlib.pyplot as plt
import numpy as np
from PIL import Image, ImageDraw, ImageFont
from scipy.signal import stft
from ultralytics import RTDETR

import tdms_to_wav as tdms_base


SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_MODEL_PATH = SCRIPT_DIR / "models" / "best.pt"

WINDOW_LENGTH = 512
HOP_LENGTH = 256
DISPLAY_RATIO_MAX = 5.0
LABEL_NAME = "NG"
DEFAULT_CONF = 0.25
DEFAULT_IOU = 0.70
DEFAULT_CONTAINMENT = 0.70


def safe_name(text: str, fallback: str = "tdms") -> str:
    invalid = '<>:"/\\|?*'
    cleaned = "".join("_" if char in invalid or ord(char) < 32 else char for char in text).strip()
    cleaned = cleaned.strip(". ")
    return cleaned or fallback


def read_tdms_ch1(tdms_path: Path) -> tuple[np.ndarray, int]:
    with tdms_base.open_tdms_compatible(tdms_path) as tdms:
        for group in tdms.groups():
            for channel in group.channels():
                if channel.name.strip().lower() != "ch1":
                    continue
                rate = tdms_base.sample_rate_from_properties(channel.properties)
                if rate is None:
                    raise RuntimeError(f"sample rate not found: {tdms_path}")
                sample_rate = tdms_base.wav_sample_rate(rate, tdms_path, group.name, channel.name)
                data = np.asarray(channel[:], dtype=np.float64)
                return np.ravel(data), int(sample_rate)
    raise RuntimeError(f"ch1 not found: {tdms_path}")


def stft_strength_matrix(data: np.ndarray, sample_rate: int) -> np.ndarray:
    if data.size < WINDOW_LENGTH:
        raise ValueError(f"too few samples for window length {WINDOW_LENGTH}: {data.size}")
    _, _, zxx = stft(
        data,
        fs=sample_rate,
        window="hann",
        nperseg=WINDOW_LENGTH,
        noverlap=WINDOW_LENGTH - HOP_LENGTH,
        boundary=None,
        padded=False,
    )
    return np.abs(zxx).astype(np.float32, copy=False)


def normalize_by_frequency_time_median(strength: np.ndarray) -> tuple[np.ndarray, np.ndarray, float]:
    median_vector = np.median(strength, axis=1).astype(np.float32, copy=False)
    positive = median_vector[median_vector > 0]
    eps = float(max(np.finfo(np.float32).eps, np.min(positive) * 1e-6 if positive.size else 1e-12))
    denominator = np.where(median_vector > eps, median_vector, eps).astype(np.float32, copy=False)
    ratio = strength / denominator[:, None]
    ratio = np.nan_to_num(ratio, nan=0.0, posinf=DISPLAY_RATIO_MAX, neginf=0.0).astype(np.float32, copy=False)
    return ratio, median_vector, eps


def save_jet_image(ratio: np.ndarray, output_png: Path) -> None:
    display = np.clip(ratio / DISPLAY_RATIO_MAX, 0.0, 1.0)
    display = np.flipud(display)
    rgba = plt.get_cmap("jet")(display, bytes=True)
    rgb = rgba[:, :, :3]
    output_png.parent.mkdir(parents=True, exist_ok=True)
    Image.fromarray(rgb, mode="RGB").save(output_png)


def box_area(box: dict[str, float]) -> float:
    return max(0.0, box["x2"] - box["x1"]) * max(0.0, box["y2"] - box["y1"])


def intersection_area(a: dict[str, float], b: dict[str, float]) -> float:
    x1 = max(a["x1"], b["x1"])
    y1 = max(a["y1"], b["y1"])
    x2 = min(a["x2"], b["x2"])
    y2 = min(a["y2"], b["y2"])
    return max(0.0, x2 - x1) * max(0.0, y2 - y1)


def containment_nms(boxes: list[dict[str, float]], threshold: float) -> list[dict[str, float]]:
    keep = [True] * len(boxes)
    areas = [box_area(box) for box in boxes]
    for i in range(len(boxes)):
        if not keep[i] or areas[i] <= 0:
            continue
        for j in range(i + 1, len(boxes)):
            if not keep[j] or areas[j] <= 0:
                continue
            inter = intersection_area(boxes[i], boxes[j])
            if inter <= 0:
                continue
            i_inside_j = inter / areas[i] > threshold
            j_inside_i = inter / areas[j] > threshold
            if i_inside_j and j_inside_i:
                if areas[i] < areas[j]:
                    keep[i] = False
                    break
                if areas[j] < areas[i]:
                    keep[j] = False
                    continue
                if boxes[i]["confidence"] >= boxes[j]["confidence"]:
                    keep[j] = False
                else:
                    keep[i] = False
                    break
            elif i_inside_j:
                keep[i] = False
                break
            elif j_inside_i:
                keep[j] = False
    return [box for box, is_kept in zip(boxes, keep) if is_kept]


def predictions_from_result(result, width: int, height: int) -> list[dict[str, float]]:
    predictions: list[dict[str, float]] = []
    for box in result.boxes:
        x1, y1, x2, y2 = box.xyxy[0].detach().cpu().numpy().tolist()
        x1 = max(0.0, min(float(width), float(x1)))
        y1 = max(0.0, min(float(height), float(y1)))
        x2 = max(0.0, min(float(width), float(x2)))
        y2 = max(0.0, min(float(height), float(y2)))
        if x2 <= x1 or y2 <= y1:
            continue
        predictions.append(
            {
                "x1": x1,
                "y1": y1,
                "x2": x2,
                "y2": y2,
                "confidence": float(box.conf[0].detach().cpu().item()),
                "class_id": int(box.cls[0].detach().cpu().item()),
            }
        )
    return predictions


def labelme_data(image_path: Path, width: int, height: int, boxes: list[dict[str, float]]) -> dict:
    shapes = []
    for box in boxes:
        shapes.append(
            {
                "label": LABEL_NAME,
                "points": [[box["x1"], box["y1"]], [box["x2"], box["y2"]]],
                "group_id": None,
                "description": "",
                "shape_type": "rectangle",
                "flags": {
                    "confidence": round(float(box["confidence"]), 6),
                    "class_id": int(box["class_id"]),
                },
                "mask": None,
            }
        )
    return {
        "version": "5.5.0",
        "flags": {},
        "shapes": shapes,
        "imagePath": image_path.name,
        "imageData": None,
        "imageHeight": height,
        "imageWidth": width,
    }


def save_bbox_image(input_png: Path, output_png: Path, boxes: list[dict[str, float]]) -> None:
    image = Image.open(input_png).convert("RGB")
    draw = ImageDraw.Draw(image)
    try:
        font = ImageFont.truetype("arial.ttf", 14)
    except OSError:
        font = ImageFont.load_default()
    for box in boxes:
        xy = [box["x1"], box["y1"], box["x2"], box["y2"]]
        draw.rectangle(xy, outline=(255, 0, 0), width=2)
        text = f"{LABEL_NAME} {box['confidence']:.2f}"
        text_x = float(box["x1"])
        text_y = max(0.0, float(box["y1"]) - 16.0)
        bbox = draw.textbbox((text_x, text_y), text, font=font)
        draw.rectangle(bbox, fill=(255, 0, 0))
        draw.text((text_x, text_y), text, fill=(255, 255, 255), font=font)
    output_png.parent.mkdir(parents=True, exist_ok=True)
    image.save(output_png)


def infer_one_tdms(
    tdms_path: Path,
    output_dir: Path,
    model_path: Path,
    conf: float,
    iou: float,
    containment: float,
    device: str,
) -> dict[str, object]:
    if not tdms_path.is_file():
        raise FileNotFoundError(f"tdms not found: {tdms_path}")
    if not model_path.is_file():
        raise FileNotFoundError(f"model not found: {model_path}")

    stem = safe_name(tdms_path.stem)
    case_dir = output_dir / stem
    case_dir.mkdir(parents=True, exist_ok=True)
    stft_png = case_dir / f"{stem}_ch1_STFT_w512_h256_time_median_ratio_jet.png"
    bbox_png = case_dir / f"{stem}_bbox.png"
    json_path = case_dir / f"{stem}_ch1_STFT_w512_h256_time_median_ratio_jet.json"
    summary_path = case_dir / f"{stem}_summary.json"

    data, sample_rate = read_tdms_ch1(tdms_path)
    strength = stft_strength_matrix(data, sample_rate)
    ratio, median_vector, eps = normalize_by_frequency_time_median(strength)
    save_jet_image(ratio, stft_png)

    model = RTDETR(str(model_path))
    result = model.predict(
        source=str(stft_png),
        imgsz=640,
        conf=conf,
        iou=iou,
        device=device,
        verbose=False,
        save=False,
    )[0]

    with Image.open(stft_png) as image:
        width, height = image.size
    raw_boxes = predictions_from_result(result, width, height)
    kept_boxes = containment_nms(raw_boxes, containment)

    json_path.write_text(
        json.dumps(labelme_data(stft_png, width, height, kept_boxes), ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    save_bbox_image(stft_png, bbox_png, kept_boxes)

    judgement = "NG" if kept_boxes else "OK"
    summary = {
        "result": judgement,
        "tdms": str(tdms_path),
        "sample_rate": sample_rate,
        "samples": int(data.size),
        "duration_seconds": data.size / sample_rate,
        "window_length": WINDOW_LENGTH,
        "hop_length": HOP_LENGTH,
        "display_ratio_max": DISPLAY_RATIO_MAX,
        "frequency_bins": int(strength.shape[0]),
        "time_frames": int(strength.shape[1]),
        "median_vector_length": int(median_vector.size),
        "median_eps": eps,
        "conf": conf,
        "iou": iou,
        "containment_nms": containment,
        "raw_bbox_count": len(raw_boxes),
        "bbox_count": len(kept_boxes),
        "stft_png": str(stft_png),
        "bbox_png": str(bbox_png),
        "labelme_json": str(json_path),
        "model": str(model_path),
    }
    summary_path.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    return summary


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="TDMS ch1 STFT jet image + RT-DETR bbox inference.")
    parser.add_argument("tdms_path", type=Path, help="Input TDMS file path.")
    parser.add_argument("--output-dir", type=Path, default=SCRIPT_DIR / "outputs", help="Output folder.")
    parser.add_argument("--model", type=Path, default=DEFAULT_MODEL_PATH, help="RT-DETR model path.")
    parser.add_argument("--conf", type=float, default=DEFAULT_CONF, help="Detection confidence threshold.")
    parser.add_argument("--iou", type=float, default=DEFAULT_IOU, help="Model prediction IoU threshold.")
    parser.add_argument("--containment", type=float, default=DEFAULT_CONTAINMENT, help="Containment NMS threshold.")
    parser.add_argument("--device", default="0", help="Inference device, e.g. 0 or cpu.")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    summary = infer_one_tdms(
        tdms_path=args.tdms_path,
        output_dir=args.output_dir,
        model_path=args.model,
        conf=args.conf,
        iou=args.iou,
        containment=args.containment,
        device=str(args.device),
    )
    print(f"RESULT={summary['result']}")
    print(f"BBOX_COUNT={summary['bbox_count']}")
    print(f"STFT_PNG={summary['stft_png']}")
    print(f"BBOX_PNG={summary['bbox_png']}")
    print(f"LABELME_JSON={summary['labelme_json']}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
