"""Resident DETR R101 inference; independent of the six-band SVM service."""
import argparse
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import sys

import numpy as np
import torch
from PIL import ImageDraw
from nets.detr import DETR
from detr_preprocessing import prepare

ROOT = Path(__file__).resolve().parent
MODEL = ROOT / "models" / "best_epoch_weights.pth"
EXPECTED_SHA256 = "6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227"
MODEL_NAME = "突变异音检测模型 20260905"
CONFIDENCE = 0.4


class Runtime:
    def __init__(self, device="auto"):
        torch.set_num_threads(min(4, os.cpu_count() or 1))
        self.device = torch.device("cuda:0" if device == "auto" and torch.cuda.is_available() else ("cpu" if device == "auto" else device))
        content = MODEL.read_bytes()
        self.sha256 = hashlib.sha256(content).hexdigest().upper()
        if self.sha256 != EXPECTED_SHA256:
            raise ValueError("DETR checkpoint SHA256 mismatch; use the complete R101 release package")
        self.model = DETR("resnet101", "sine", 256, 1, 100, pretrained=False)
        weights = torch.load(io.BytesIO(content), map_location="cpu", weights_only=True)
        self.model.load_state_dict(weights, strict=True)
        del content, weights
        self.model.to(self.device).eval()
        self.model_stamp = (MODEL.stat().st_size, MODEL.stat().st_mtime_ns)
        with torch.inference_mode():
            self.model(torch.zeros((1, 3, 257, 599), device=self.device))

    def identity(self):
        return {"model_file": str(MODEL.resolve()), "model_sha256": self.sha256,
                "model_name": MODEL_NAME, "device": str(self.device), "confidence_threshold": CONFIDENCE}

    def infer_pair(self, forward: Path, reverse: Path, output: Path):
        if (MODEL.stat().st_size, MODEL.stat().st_mtime_ns) != self.model_stamp:
            raise ValueError("DETR checkpoint changed while service was running; restart the application")
        images, tensors = zip(*(prepare(path) for path in (forward, reverse)))
        batch = torch.from_numpy(np.stack(tensors)).to(self.device)
        with torch.inference_mode():
            prediction = self.model(batch)
            scores = prediction["pred_logits"].softmax(-1)[..., 0].cpu().numpy()
            coordinates = prediction["pred_boxes"].cpu().numpy()
        results = []
        output.mkdir(parents=True, exist_ok=True)
        for direction, path, image, probabilities, boxes in zip(("正转", "反转"), (forward, reverse), images, scores, coordinates):
            if not np.isfinite(probabilities).all() or not np.isfinite(boxes).all():
                raise ValueError("DETR returned non-finite predictions")
            kept = []
            for score, (cx, cy, width, height) in zip(probabilities, boxes):
                if score <= CONFIDENCE:
                    continue
                x1, y1 = max(0.0, (cx - width / 2) * 599), max(0.0, (cy - height / 2) * 257)
                x2, y2 = min(599.0, (cx + width / 2) * 599), min(257.0, (cy + height / 2) * 257)
                if x2 > x1 and y2 > y1:
                    kept.append({"x1": float(x1), "y1": float(y1), "x2": float(x2), "y2": float(y2), "confidence": float(score), "class_id": 0})
            # The host supplies one motor/sample folder for both directions.
            original = output / (direction + "_时频图.png")
            marked = output / (direction + "_检测结果.png")
            image.save(original)
            annotated = image.copy()
            draw = ImageDraw.Draw(annotated)
            for box in kept:
                draw.rectangle([box["x1"], box["y1"], box["x2"], box["y2"]], outline="red", width=2)
                draw.text((box["x1"], max(0, box["y1"] - 12)), f"NG {box['confidence']:.3f}", fill="red")
            annotated.save(marked)
            item = {"source": str(path), "result": "NG" if kept else "OK", "ng_confidence": float(probabilities.max()),
                    "box_count": len(kept), "boxes": kept, "image_png": str(marked), "spectrogram_png": str(original), **self.identity()}
            (output / (direction + "_结果.json")).write_text(json.dumps(item, ensure_ascii=False, indent=2), encoding="utf-8")
            results.append(item)
        first, second = results
        response = {"result": "NG" if any(r["result"] == "NG" for r in results) else "OK",
                    "forward_result": first["result"], "reverse_result": second["result"],
                    "forward_confidence": first["ng_confidence"], "reverse_confidence": second["ng_confidence"],
                    "forward_image": first["image_png"], "reverse_image": second["image_png"], **self.identity()}
        # The host saves both models together in 推理结果.xlsx after receiving this response.
        return response


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--device", default="auto", choices=("auto", "cpu", "cuda:0"))
    args = parser.parse_args()
    with contextlib.redirect_stdout(sys.stderr):
        runtime = Runtime(args.device)
    print(json.dumps({"ready": True, **runtime.identity()}), flush=True)
    for line in sys.stdin:
        if not line.strip():
            continue
        try:
            request = json.loads(line)
            if request.get("command") == "quit":
                break
            if request.get("expected_model_sha256") != EXPECTED_SHA256:
                raise ValueError("DETR requested model identity does not match this service")
            with contextlib.redirect_stdout(sys.stderr):
                response = runtime.infer_pair(Path(request["forward_tdms"]), Path(request["reverse_tdms"]), Path(request["output_dir"]))
        except Exception as exc:
            response = {"error": str(exc)}
        print(json.dumps(response), flush=True)


if __name__ == "__main__":
    main()
