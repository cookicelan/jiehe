"""Persistent pair-SVM adapter. Receives calibrated g arrays, never reads a live TDMS."""
import base64
import argparse
import contextlib
import json
from pathlib import Path
import sys
import joblib
import numpy as np

with contextlib.redirect_stdout(sys.stderr):
    from audio_indicator_functions import extract_all_indicators


def classify(payload, forward, reverse, sample_rate):
    if not np.isfinite(sample_rate) or sample_rate < 1000 or sample_rate > 192000:
        raise ValueError("Invalid sample rate")
    for values in (forward, reverse):
        if values.size != round(sample_rate * 3) or not np.isfinite(values).all():
            raise ValueError("A complete finite three-second signal is required")
    with contextlib.redirect_stdout(sys.stderr):
        features = [extract_all_indicators(values, int(sample_rate)) for values in (forward, reverse)]
    base = payload.get("base_features") or payload.get("selected_base_features")
    if not base:
        raise ValueError("Missing model feature order")
    row = []
    for feature in base:
        for values in features:
            key = feature if feature in values else feature.replace("正转_", "").replace("反转_", "")
            value = float(values[key])
            row.append(value if np.isfinite(value) else 0.0)
    matrix = np.asarray([row], dtype=np.float64)[:, payload["selected_columns"]]
    score = float(payload["model"].decision_function(matrix)[0])
    if not np.isfinite(score):
        raise ValueError("Non-finite model score")
    thresholds = np.asarray(payload["six_band_thresholds"], dtype=float)
    if thresholds.size != 5 or not np.isfinite(thresholds).all() or np.any(np.diff(thresholds) < 0):
        raise ValueError("Invalid model thresholds")
    band = int(np.searchsorted(thresholds, score, side="left"))
    return {"ok": True, "result": "OK" if band < 3 else "NG", "score": score,
            "band": ["高置信OK", "倾向OK", "弱倾向OK", "弱倾向NG", "倾向NG", "高置信NG"][band],
            "thresholds": thresholds.tolist()}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--model", type=Path, default=Path(__file__).parent / "models" / "model.joblib")
    args = parser.parse_args()
    with contextlib.redirect_stdout(sys.stderr):
        payload = joblib.load(args.model)
    print(json.dumps({"ready": True}), flush=True)
    for line in sys.stdin:
        request_id = None
        try:
            request = json.loads(line)
            request_id = request["id"]
            forward = np.frombuffer(base64.b64decode(request["forward"], validate=True), dtype="<f8")
            reverse = np.frombuffer(base64.b64decode(request["reverse"], validate=True), dtype="<f8")
            response = classify(payload, forward, reverse, float(request["sample_rate"]))
        except Exception as error:
            response = {"ok": False, "error": str(error)}
        response["id"] = request_id
        print(json.dumps(response, ensure_ascii=False, allow_nan=False), flush=True)


if __name__ == "__main__":
    main()
