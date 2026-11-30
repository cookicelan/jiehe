"""单张/批量时频图推理：支持本项目 R101 PTH 和 raw-RGB ONNX。

RGB、NCHW、float32、原始 0~255；PTH 在 Python 端做 ImageNet 标准化，
raw-RGB ONNX 在图内做标准化，不能两处重复处理。无 NMS、无上位机二次规则。
"""
import argparse
import json
from pathlib import Path
import numpy as np
from PIL import Image, ImageDraw


def decode(logits, boxes, width, height, confidence=.4):
    """末列为 no-object；仅保留严格大于阈值的 NG 框，坐标裁剪至原图边界。"""
    logits, boxes = np.asarray(logits), np.asarray(boxes)
    if logits.shape != (1, 100, 2) or boxes.shape != (1, 100, 4):
        raise ValueError(f'Expected one foreground class/100 queries: {logits.shape}, {boxes.shape}')
    if not np.isfinite(logits).all() or not np.isfinite(boxes).all():
        raise ValueError('Nonfinite model output')
    x = logits.astype(np.float32) - logits.max(-1, keepdims=True)
    p = np.exp(x); scores = (p / p.sum(-1, keepdims=True))[0, :, 0]
    results = []
    for i, (score, (cx, cy, w, h)) in enumerate(zip(scores, boxes[0])):
        if score <= np.float32(confidence):
            continue
        xy = [float(np.clip((cx-w/2)*width, 0, width)), float(np.clip((cy-h/2)*height, 0, height)),
              float(np.clip((cx+w/2)*width, 0, width)), float(np.clip((cy+h/2)*height, 0, height))]
        if xy[2] > xy[0] and xy[3] > xy[1]:
            results.append(dict(query=i, label='NG', confidence=float(score), xyxy=xy))
    return sorted(results, key=lambda item: item['confidence'], reverse=True)


def load_pth(weights, device):
    """严格加载架构匹配的权重；R50 或类别数不符会报错，不跳过不匹配参数。"""
    import torch
    from nets.detr import DETR
    model = DETR('resnet101', 'sine', 256, 1, 100, pretrained=False)
    state = torch.load(weights, map_location='cpu', weights_only=True)
    model.load_state_dict(state.get('model', state), strict=True)
    return model.to(device).eval()


def pth_outputs(model, raw, device):
    import torch
    from nets.ops import NestedTensor
    mean = np.array([.485, .456, .406], dtype=np.float32)[None, :, None, None]
    std = np.array([.229, .224, .225], dtype=np.float32)[None, :, None, None]
    x = torch.from_numpy((raw/np.float32(255.)-mean)/std).to(device)
    mask = torch.zeros((1, x.shape[2], x.shape[3]), dtype=torch.bool, device=device)
    with torch.inference_mode():
        outputs = model(NestedTensor(x, mask))
    return outputs['pred_logits'].cpu().numpy(), outputs['pred_boxes'].cpu().numpy()


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument('--model', type=Path, required=True)
    ap.add_argument('--input', type=Path, required=True, help='PNG/JPG文件，或图片目录（递归）')
    ap.add_argument('--output', type=Path, required=True, help='全新输出目录')
    ap.add_argument('--confidence', type=float, default=.4)
    ap.add_argument('--device', choices=['auto', 'cpu', 'cuda'], default='auto')
    ap.add_argument('--height', type=int); ap.add_argument('--width', type=int)
    a = ap.parse_args()
    if not a.model.is_file(): ap.error('Model file not found')
    if not 0 <= a.confidence <= 1: ap.error('Confidence must be in [0,1]')
    if (a.height is None) != (a.width is None) or (a.height is not None and min(a.height,a.width)<1): ap.error('Specify positive height and width together')
    files = [a.input] if a.input.is_file() else sorted(p for p in a.input.rglob('*') if p.suffix.lower() in {'.png','.jpg','.jpeg','.bmp'})
    if not files: ap.error('No input images')
    backend = a.model.suffix.lower()
    if backend == '.pth':
        import torch
        torch.set_num_threads(4)
        device = 'cuda' if a.device == 'auto' and torch.cuda.is_available() else 'cpu' if a.device == 'auto' else a.device
        model = load_pth(a.model, device)
    elif backend == '.onnx':
        import onnxruntime as ort
        providers = ['CUDAExecutionProvider','CPUExecutionProvider'] if a.device == 'cuda' else ['CPUExecutionProvider']
        if a.device == 'cuda' and 'CUDAExecutionProvider' not in ort.get_available_providers(): raise RuntimeError('CUDA provider unavailable')
        session = ort.InferenceSession(str(a.model), providers=providers)
        spec = session.get_inputs()
        if len(spec)!=1 or spec[0].name!='images_raw' or spec[0].type!='tensor(float)': raise ValueError('Only the field raw-RGB images_raw ONNX contract is supported')
        device = ','.join(session.get_providers())
    else:
        ap.error('Model must be .pth or field raw-RGB .onnx')
    a.output.mkdir(parents=True, exist_ok=False)
    rows=[]
    for index,path in enumerate(files):
        try:
            with Image.open(path) as source: image=source.convert('RGB')
            if a.height is not None: image=image.resize((a.width,a.height),Image.Resampling.BICUBIC)
            raw=np.asarray(image,dtype=np.float32).transpose(2,0,1)[None].copy()
            logits,boxes = pth_outputs(model,raw,device) if backend=='.pth' else session.run(['pred_logits','pred_boxes'],{'images_raw':raw})
            kept=decode(logits,boxes,*image.size,a.confidence)
            result=dict(source=str(path.resolve()),model=str(a.model.resolve()),device=device,confidence=a.confidence,
                        image_size_wh=list(image.size),result='NG' if kept else 'OK',box_count=len(kept),boxes=kept)
            stem=f'{index:05d}_{path.stem}'
            np.savez(a.output/(stem+'_raw_outputs.npz'),pred_logits=logits,pred_boxes=boxes)
            (a.output/(stem+'.json')).write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
            marked=image.copy();draw=ImageDraw.Draw(marked)
            for box in kept: draw.rectangle(box['xyxy'],outline='red',width=2)
            x=max(0,marked.width-45);draw.rectangle((x,0,marked.width,min(22,marked.height)),fill='red' if kept else 'green');draw.text((x+5,3),result['result'],fill='white')
            marked.save(a.output/(stem+'_检测.png')); rows.append(result)
        except Exception as ex:
            rows.append(dict(source=str(path),error=f'{type(ex).__name__}: {ex}'))
    (a.output/'results.json').write_text(json.dumps(rows,ensure_ascii=False,indent=2),encoding='utf-8')
    errors=sum('error' in row for row in rows)
    print(json.dumps(dict(total=len(rows),success=len(rows)-errors,failed=errors,output=str(a.output.resolve())),ensure_ascii=False))
    return 1 if errors else 0


if __name__ == '__main__':
    raise SystemExit(main())
