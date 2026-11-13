"""Independent format validation for RuntimeCheck --write-fixture. Test-only dependencies: nptdms, Pillow."""
import json
import sys
from pathlib import Path
from nptdms import TdmsFile
from PIL import Image

root = Path(sys.argv[1])
manifest = json.loads((root / "capture.json").read_text(encoding="utf-8"))
assert manifest["complete"] is True
assert manifest["passed"] is False
tdms = TdmsFile.read(root / "recording.tdms")
channels = [channel for group in tdms.groups() for channel in group.channels()]
assert len(channels) == 1
assert list(channels[0][:]) == [1, -2, 3, -4, 5, -6]
assert channels[0].properties["wf_increment"] == 0.5
assert channels[0].properties["wf_start_offset"] == 1.5
assert channels[0].properties["unit_string"] == "g"
for name in [manifest["original"], manifest["overlay"]]:
    with Image.open(root / name) as image:
        assert image.size == (2, 2)
        rgba = image.convert("RGBA")
        assert [rgba.getpixel((x, y)) for y in range(2) for x in range(2)] == [(255,0,0,255), (0,255,0,255), (0,0,255,255), (255,255,255,255)]
frames = [json.loads(line) for line in (root / "frames.jsonl").read_text(encoding="utf-8").splitlines()]
assert len(frames) == 4
assert frames[0]["sample_count"] == 6
print("PASS: independent TDMS samples/rate/time/unit, PNG pixels/stride and manifest/frame metadata")
