"""Compare the packaged DETR service with the NI training project's reference."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys

import numpy as np
from PIL import Image
from openpyxl import load_workbook
import torch

package, data, output = map(lambda p: Path(p).resolve(), sys.argv[1:4])
output.mkdir(parents=True, exist_ok=True)
ni = Path(r"E:\PyCharmMiscProject\NI模型训练")
sys.path.insert(0, str(ni))
spec = importlib.util.spec_from_file_location("ni_reference", ni / "tools" / "infer_tdms_r101_0824.py")
reference = importlib.util.module_from_spec(spec)
spec.loader.exec_module(reference)
sys.path.insert(0, str(package))
from detr_preprocessing import prepare

stamps = ("20260902_153715", "20260902_103426")
pairs = [(next(data.glob("*" + stamp + "*正转*.tdms")), next(data.glob("*" + stamp + "*反转*.tdms"))) for stamp in stamps]
device = "cuda:0" if torch.cuda.is_available() else "cpu"
torch.set_num_threads(4)
model = reference.DETR("resnet101", "sine", 256, 1, 100, pretrained=False)
model.load_state_dict(torch.load(reference.MODEL, map_location="cpu", weights_only=True), strict=True)
model.to(device).eval()
golden = []
batches = []
for index, pair in enumerate(pairs):
    tensors = []
    for direction, path in enumerate(pair):
        values, rate, _ = reference.old_pipeline.read_channel(path)
        strength = reference.old_pipeline.pipeline.stft_strength_matrix(values, rate)
        ratio, _, _ = reference.old_pipeline.pipeline.normalize_by_frequency_time_median(strength)
        png = output / f"reference_{index}_{direction}.png"
        reference.old_pipeline.pipeline.save_jet_image(ratio, png)
        rgb = np.asarray(Image.open(png).convert("RGB"), dtype=np.float32)
        tensor = np.transpose(reference.preprocess_input(rgb), (2, 0, 1)).astype(np.float32)
        packaged_image, packaged_tensor = prepare(path)
        assert np.array_equal(np.asarray(Image.open(png)), np.asarray(packaged_image)), "RGB differs from reference"
        assert np.array_equal(tensor, packaged_tensor), "Input tensor differs from reference"
        tensors.append(tensor)
    batches.append(np.stack(tensors))
    with torch.inference_mode():
        prediction = model(torch.from_numpy(np.stack(tensors)).to(device))
        probabilities = prediction["pred_logits"].softmax(-1)[..., 0].cpu().numpy()
        coordinates = prediction["pred_boxes"].cpu().numpy()
    labels = []
    for scores, boxes in zip(probabilities, coordinates):
        hits = 0
        for score, (cx, cy, width, height) in zip(scores, boxes):
            if score > 0.4 and min(599., (cx + width/2)*599) > max(0., (cx - width/2)*599) and min(257., (cy + height/2)*257) > max(0., (cy - height/2)*257):
                hits += 1
        labels.append("NG" if hits else "OK")
    golden.append({"forward": str(pair[0]), "reverse": str(pair[1]), "labels": labels, "confidence": probabilities.max(axis=1).tolist()})
del model
if torch.cuda.is_available():
    torch.cuda.empty_cache()
print("PASS: four TDMS RGB images and input tensors exactly match NI reference", flush=True)

for test_device in dict.fromkeys((device, "cpu")):
    expected_items = [dict(item) for item in golden]
    if test_device != device:
        cpu_model = reference.DETR("resnet101", "sine", 256, 1, 100, pretrained=False)
        cpu_model.load_state_dict(torch.load(reference.MODEL, map_location="cpu", weights_only=True), strict=True)
        cpu_model.eval()
        for expected_item, batch in zip(expected_items, batches):
            with torch.inference_mode():
                probs = cpu_model(torch.from_numpy(batch))["pred_logits"].softmax(-1)[..., 0].numpy()
            expected_item["confidence"] = probs.max(axis=1).tolist()
        del cpu_model
    destination = output / test_device.replace(":", "_")
    requests = [{"expected_model_sha256": "wrong", "forward_tdms": "missing", "reverse_tdms": "missing", "output_dir": str(destination)}]
    for item in golden + golden[:1]:
        requests.append({"expected_model_sha256": "6BB9ABA4D6888932CAC4F2B414E5A69816F5E6D4E41C5DA2322326129E03A227",
                         "forward_tdms": item["forward"], "reverse_tdms": item["reverse"], "output_dir": str(destination / "DETR_R101")})
    requests.append({"command": "quit"})
    run = subprocess.run([sys.executable, "-u", str(package / "detr_r101_service.pyc"), "--device", test_device],
                         input="\n".join(json.dumps(item) for item in requests) + "\n", capture_output=True,
                         text=True, encoding="utf-8", env=dict(os.environ, PYTHONIOENCODING="utf-8"), cwd=package, timeout=180)
    assert run.returncode == 0, run.stderr
    messages = [json.loads(line) for line in run.stdout.splitlines()]
    assert messages[0]["ready"] and messages[0]["device"] == test_device
    assert "error" in messages[1]
    for item, actual in zip(expected_items + expected_items[:1], messages[2:]):
        assert "error" not in actual, actual
        assert [actual["forward_result"], actual["reverse_result"]] == item["labels"], (actual, item)
        assert np.allclose([actual["forward_confidence"], actual["reverse_confidence"]], item["confidence"], atol=1e-4, rtol=1e-4), (actual, item)
        assert actual["model_sha256"] == requests[1]["expected_model_sha256"]
        assert "warning" not in actual, actual
        for key in ("forward_image", "reverse_image"):
            with Image.open(actual[key]) as image:
                assert image.size == (599, 257)
    book = load_workbook(destination / "DETR推理结果.xlsx")
    assert book.active.max_row == 4 and book.active.cell(1, 1).value == "时间"
    assert book.active.cell(2, 12).value == requests[1]["expected_model_sha256"]
    book.close()
    print("PASS: " + test_device + " inference matches reference; wrong model rejected; workbook appends", flush=True)
    (destination / "responses.json").write_text(json.dumps(messages, ensure_ascii=False, indent=2), encoding="utf-8")
(output / "golden.json").write_text(json.dumps(golden, ensure_ascii=False, indent=2), encoding="utf-8")
