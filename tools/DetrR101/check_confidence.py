"""Exercise production box filtering and direction aggregation with controlled model outputs."""
from pathlib import Path
import sys
import tempfile
import numpy as np
import torch
from PIL import Image

source = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(source / "build/confidence_v64/native/inspection/source"))
import detr_r101_service as service

class Scores:
    def __init__(self, values): self.values = values
    def softmax(self, axis): return self
    def __getitem__(self, key): return self
    def cpu(self): return self
    def numpy(self): return self.values

with tempfile.TemporaryDirectory() as temp:
    root = Path(temp)
    model = root / "placeholder.pth"
    model.write_bytes(b"filter test only")
    service.MODEL = model
    service.prepare = lambda _: (Image.new("RGB", (599, 257)), np.zeros((3,257,599), dtype=np.float32))
    runtime = service.Runtime.__new__(service.Runtime)
    runtime.device = torch.device("cpu")
    runtime.sha256 = "filter-test"
    runtime.model_stamp = (model.stat().st_size, model.stat().st_mtime_ns)
    assert service.CONFIDENCE == 0.4
    cases = [([0.3999, 0.4], [0.4, 0.1], "OK", "OK"),
             ([0.4001, 0.45], [0.4, 0.1], "NG", "OK"),
             ([0.1, 0.2], [0.49, 0.3], "OK", "NG")]
    for i, (forward, reverse, f_expected, r_expected) in enumerate(cases):
        boxes = torch.tensor([[[.5,.5,.2,.2],[.5,.5,.2,.2]]]*2)
        runtime.model = lambda _, f=forward,r=reverse: {"pred_logits": Scores(np.array([f,r])), "pred_boxes": boxes}
        result = runtime.infer_pair(root/"f", root/"r", root/str(i))
        assert result["forward_result"] == f_expected and result["reverse_result"] == r_expected, result
        assert result["result"] == ("NG" if "NG" in (f_expected,r_expected) else "OK")
        assert result["confidence_threshold"] == 0.4
    print("PASS: <=0.4 rejected; 0.4001/0.45/0.49 retained; either direction NG propagates; reported threshold 0.4")
    boxes = torch.zeros((2,2,4))
    runtime.model = lambda _: {"pred_logits": Scores(np.full((2,2),0.9)), "pred_boxes": boxes}
    assert runtime.infer_pair(root/"f",root/"r",root/"invalid")["result"] == "OK"
    print("PASS: invalid boxes still rejected")
