"""Read-only R101 evaluation using the deployed 0.4 decision rule.

Preparation is CPU-only and may run during training. GPU inference runs after
training. No deployment weights or source labels are changed.
"""
from __future__ import annotations
import argparse
import contextlib
import hashlib
import io
import json
import math
import re
import shutil
import sys
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[2]
CONFIDENCE = 0.4


def write_json(path, value):
    Path(path).write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def image_hash(image):
    array = np.asarray(image.convert('RGB'))
    return hashlib.sha256(array.tobytes()).hexdigest()


def nominal_label(relative):
    # A filename/directory label is evidence of the old assignment, not truth.
    labels = set(re.findall(r'(?<![A-Z])(OK|NG)(?![A-Z])', str(relative).upper()))
    return next(iter(labels)) if len(labels) == 1 else 'UNKNOWN'


def pair_identity(relative):
    p = Path(relative)
    directions = [d for d in ('正转', '反转') if d in p.stem]
    if len(directions) != 1:
        return None, None
    direction = directions[0]
    stem = p.stem.replace(direction, '{direction}')
    stem = re.sub(r'_卡$', '', stem)
    return str(p.parent / stem), direction


def normalized_image(values, rate):
    """Exact production geometry; unsupported recordings are explicitly logged."""
    from scipy.signal import stft
    from matplotlib import colormaps
    values = np.asarray(values, dtype=np.float64).reshape(-1)
    if rate != 51200 or len(values) != 153600:
        raise ValueError(f'production_input_unsupported: {rate} Hz, {len(values)} samples')
    if not np.isfinite(values).all():
        raise ValueError('nonfinite_signal')
    _, _, z = stft(values, fs=rate, window='hann', nperseg=512,
                   noverlap=256, boundary=None, padded=False)
    strength = np.abs(z).astype(np.float32, copy=False)
    median = np.median(strength, axis=1).astype(np.float32, copy=False)
    positive = median[median > 0]
    eps = float(max(np.finfo(np.float32).eps, np.min(positive)*1e-6 if positive.size else 1e-12))
    denominator = np.where(median > eps, median, eps).astype(np.float32, copy=False)
    ratio = np.nan_to_num(strength/denominator[:, None], nan=0., posinf=5., neginf=0.).astype(np.float32, copy=False)
    rgb = colormaps['jet'](np.flipud(np.clip(ratio/5., 0., 1.)), bytes=True)[:, :, :3]
    return Image.fromarray(rgb)


def prepare_raw(task):
    i, path, cache = task
    import tdms_reader
    relative = path.relative_to(ROOT/'data')
    key, direction = pair_identity(relative)
    row = dict(id=f'raw_{i:05d}', source=str(path), relative=str(relative),
               collection=relative.parts[0], nominal_label=nominal_label(relative),
               pair_key=key, direction=direction, source_sha256=sha(path))
    try:
        # tdms_reader prints compatibility diagnostics; preserve them in a log
        # instead of globally redirecting stdout inside concurrent threads.
        with tdms_reader.open_tdms_compatible(path) as td:
            channels = [(g,c) for g in td.groups() for c in g.channels() if len(c)>0]
            if not channels:
                raise ValueError('no_nonempty_channel')
            explicit = [(g,c) for g,c in channels if c.name.strip().lower()=='ch1']
            group, channel = (explicit or channels)[0]
            rate = (tdms_reader.sample_rate_from_properties(channel.properties)
                    or tdms_reader.sample_rate_from_properties(group.properties)
                    or tdms_reader.sample_rate_from_properties(td.properties))
            if rate is None:
                raise ValueError('missing_sample_rate')
            # Production helper accepts integral rates within numerical tolerance.
            integer_rate = round(rate)
            if abs(rate-integer_rate)>1e-5:
                raise ValueError(f'non_integral_sample_rate: {rate}')
            values = np.asarray(channel[:], dtype=np.float64).reshape(-1)
            row.update(rate=integer_rate, samples=len(values), channel=group.name+'/'+channel.name,
                       channel_fallback=not bool(explicit),
                       wave_hash=hashlib.sha256(values.astype('<f8').tobytes()+str(float(integer_rate)).encode()).hexdigest())
        image = normalized_image(values, integer_rate)
        dest = cache/(row['id']+'.png')
        image.save(dest, compress_level=1)
        row.update(image=str(dest), image_hash=image_hash(image), status='ready')
    except Exception as exc:
        row.update(status='unsupported' if str(exc).startswith('production_input_unsupported:') else 'error',
                   error=f'{type(exc).__name__}: {exc}')
    return row


def prepare(run):
    destination = run/'evaluation'
    destination.mkdir(exist_ok=True)
    manifest_path = destination/'manifest.json'
    if manifest_path.exists():
        raise FileExistsError(manifest_path)
    cache = destination/'raw_images'
    cache.mkdir(exist_ok=True)
    sys.path.insert(0, str(ROOT/'train/推理包/增加时域参数推理包'))
    # Preload once before worker threads import matplotlib/scipy.
    normalized_image(np.zeros(153600), 51200)
    files = sorted((ROOT/'data').rglob('*.tdms'))
    rows = []
    with ThreadPoolExecutor(max_workers=2) as pool:
        for row in pool.map(prepare_raw, ((i,p,cache) for i,p in enumerate(files))):
            rows.append(row)
            if len(rows)%100==0:
                write_json(destination/'prepare_status.json', dict(done=len(rows), total=len(files), states=dict(Counter(r['status'] for r in rows))))
    annotations = []
    training_cache=destination/'training_images'
    training_cache.mkdir(exist_ok=True)
    for folder in sorted((ROOT/'train/detr').iterdir()):
        if not folder.is_dir():
            continue
        for path in sorted(folder.glob('*.png')):
            row = dict(id=f'image_{len(annotations):05d}', source=str(path), dataset=folder.name)
            try:
                obj = json.loads(path.with_suffix('.json').read_text('utf-8-sig'))
                with Image.open(path) as im:
                    width, height = im.size
                    row.update(image_hash=image_hash(im), size=[width,height])
                if (width,height)!=(599,257):
                    raise ValueError('non_native_training_image_size')
                boxes=[]
                for shape in obj['shapes']:
                    if shape['label']!='NG':
                        raise ValueError('unexpected_class: '+shape['label'])
                    pts=np.asarray(shape['points'],dtype=float)
                    x1,y1=pts.min(axis=0);x2,y2=pts.max(axis=0)
                    boxes.append([max(0.,x1),max(0.,y1),min(float(width),x2),min(float(height),y2)])
                target=training_cache/(row['image_hash']+'.png')
                if not target.exists():shutil.copy2(path,target)
                row.update(image=str(target), boxes=boxes, label='NG' if boxes else 'OK', status='ready')
            except Exception as exc:
                row.update(status='error',error=str(exc))
            annotations.append(row)
    # Newest V3 labels supersede historical labels for raw-data accounting.
    v3=defaultdict(list)
    all_training_hashes=set()
    for row in annotations:
        if row['status']=='ready':
            all_training_hashes.add(row['image_hash'])
            if row['dataset']=='训练集V3-针对0909漏检':
                v3[row['image_hash']].append(row)
    from prepare_v3_benchmark import FOCUS
    for row in rows:
        if row['status']!='ready':
            continue
        known=v3.get(row['image_hash'],[])
        labels={r['label'] for r in known}
        row['known_label']=next(iter(labels)) if len(labels)==1 else ('CONFLICT' if labels else None)
        row['effective_label']=row['known_label'] or row['nominal_label']
        row['matches_training_image']=row['image_hash'] in all_training_hashes
        row['focus']=any(any(Path(r['source']).stem==f or Path(r['source']).stem.startswith(f+' - ') for f in FOCUS) for r in known)
    payload=dict(raw=rows, annotations=annotations, confidence=CONFIDENCE,
                 input_policy='Production only: 51200 Hz, 153600 samples, ch1 first, same STFT and normalization; other inputs logged without resampling.',
                 summary=dict(raw_total=len(rows),raw_states=dict(Counter(r['status'] for r in rows)),
                              training_total=len(annotations),training_states=dict(Counter(r['status'] for r in annotations))))
    write_json(manifest_path,payload)
    write_json(destination/'prepare_status.json',dict(done=len(rows),total=len(rows),completed=True,**payload['summary']))
    print(json.dumps(payload['summary'],ensure_ascii=False),flush=True)


def decode(scores, coordinates, threshold=CONFIDENCE):
    scores=np.asarray(scores);coordinates=np.asarray(coordinates)
    if not np.isfinite(scores).all() or not np.isfinite(coordinates).all():
        raise ValueError('nonfinite_prediction')
    kept=[]
    for score,(cx,cy,w,h) in zip(scores,coordinates):
        if score<=threshold:
            continue
        box=[max(0.,(cx-w/2)*599),max(0.,(cy-h/2)*257),min(599.,(cx+w/2)*599),min(257.,(cy+h/2)*257)]
        if box[2]>box[0] and box[3]>box[1]:
            kept.append(dict(box=list(map(float,box)),confidence=float(score)))
    return dict(result='NG' if kept else 'OK', max_ng_score=float(scores.max()), boxes=kept)


def matching(predicted, ground_truth, min_iou=.5):
    """Greedy score-ordered one-to-one matching; one prediction cannot hit two GTs."""
    available=set(range(len(ground_truth)));pairs=[]
    for pred in sorted(predicted,key=lambda b:b['confidence'],reverse=True):
        a=pred['box'];best=None;best_iou=min_iou
        for i in available:
            b=ground_truth[i]
            intersection=max(0.,min(a[2],b[2])-max(a[0],b[0]))*max(0.,min(a[3],b[3])-max(a[1],b[1]))
            union=(a[2]-a[0])*(a[3]-a[1])+(b[2]-b[0])*(b[3]-b[1])-intersection
            iou=intersection/union if union>0 else 0.
            if iou>=best_iou:
                best,best_iou=i,iou
        if best is not None:
            available.remove(best);pairs.append(dict(gt=best,iou=best_iou,confidence=pred['confidence']))
    return dict(gt_count=len(ground_truth),matched_gt=len(pairs),matches=pairs)


class Predictor:
    def __init__(self, device='cuda'):
        import torch
        from nets.detr import DETR
        torch.set_num_threads(4)
        self.torch=torch
        self.device=torch.device(device)
        self.model=DETR('resnet101','sine',256,1,100,pretrained=False).to(self.device).eval()

    def load(self,path):
        state=self.torch.load(path,map_location='cpu',weights_only=True)
        if not all(self.torch.isfinite(v).all() for v in state.values()):
            raise ValueError('nonfinite_weights')
        self.model.load_state_dict(state,strict=True)

    def predict(self,paths):
        from utils.utils import preprocess_input
        tensors=[]
        for path in paths:
            with Image.open(path) as im:
                im=im.convert('RGB')
                if im.size!=(599,257):
                    raise ValueError('incorrect_input_size')
                tensors.append(np.transpose(preprocess_input(np.asarray(im,dtype=np.float32)),(2,0,1)))
        with self.torch.inference_mode():
            output=self.model(self.torch.from_numpy(np.stack(tensors)).to(self.device))
            scores=output['pred_logits'].softmax(-1)[...,0].cpu().numpy()
            boxes=output['pred_boxes'].cpu().numpy()
        return [decode(s,b) for s,b in zip(scores,boxes)]


def focus(run):
    data=json.loads((run/'dataset/manifest.json').read_text('utf-8'))
    rows=[r for r in data['images'] if r['focus']]
    config=json.loads((run/'config.json').read_text('utf-8'))
    training=run/'training'
    log=next(training.glob('loss_*'))
    val_losses=[float(v) for v in (log/'epoch_val_loss.txt').read_text().splitlines()]
    best_epoch=int(np.argmin(val_losses))+1
    candidates=[(Path(config['model_path']),'original',0),
                (training/'best_epoch_weights.pth','best_validation',best_epoch),
                (training/'last_epoch_weights.pth','last',len(val_losses))]
    candidates += [(p,'periodic',int(p.name[2:5])) for p in sorted(training.glob('ep*.pth'))]
    predictor=Predictor();results=[];seen={}
    for path,kind,epoch in candidates:
        digest=sha(path)
        if digest in seen:
            continue
        seen[digest]=True
        predictor.load(path)
        predictions=predictor.predict([r['image'] for r in rows])
        cases=[]
        for row,pred in zip(rows,predictions):
            gt=[b[:4] for b in row['boxes']]
            cases.append(dict(source=row['files'][0],image=row['image'],image_hash=row['hash'],
                              **pred,**matching(pred['boxes'],gt),ground_truth=gt))
        result=dict(path=str(path),sha256=digest,kind=kind,epoch=epoch,
                    val_loss=val_losses[epoch-1] if epoch else None,cases=cases,
                    all_ng=all(c['result']=='NG' for c in cases),
                    all_localized=all(c['matched_gt']>0 for c in cases))
        results.append(result)
        print(json.dumps({k:v for k,v in result.items() if k!='cases'},ensure_ascii=False),flush=True)
    trained=[r for r in results if r['epoch']]
    qualifying=[r for r in trained if r['all_localized']]
    # Prefer actual anomaly localization; no raw OK evaluation is used for selection.
    pool=qualifying or [r for r in trained if r['all_ng']]
    selected=min(pool,key=lambda r:r['val_loss']) if pool else None
    payload=dict(confidence=CONFIDENCE,iou=.5,selection_rule='Lowest historical-validation loss among saved checkpoints localizing at least one GT in each focus image; fallback to all four NG with localization limitation.',
                 results=results,selected=selected,production_gate=bool(selected),localization_gate=bool(qualifying))
    out=run/'evaluation';out.mkdir(exist_ok=True)
    write_json(out/'focus_results.json',payload)
    for result in [results[0]]+([selected] if selected else [min(trained,key=lambda r:r['val_loss'])]):
        dest=out/('focus_original' if result['kind']=='original' else 'focus_selected')
        dest.mkdir(exist_ok=True)
        for i,case in enumerate(result['cases']):
            with Image.open(case['image']) as image:
                image=image.convert('RGB');draw=ImageDraw.Draw(image)
                for gt in case['ground_truth']:draw.rectangle(gt,outline='lime',width=1)
                for box in case['boxes']:
                    draw.rectangle(box['box'],outline='red',width=2)
                    draw.text((box['box'][0],max(0,box['box'][1]-12)),f"{box['confidence']:.3f}",fill='red')
                image.save(dest/f'{i+1:02d}.png')
    return payload


def pass_stats(rows, predictions, unique=False):
    seen=set();ok=[];missing=0
    for r in rows:
        key=r.get('wave_hash',r.get('image_hash'))
        if unique and key in seen:
            continue
        seen.add(key)
        prediction=predictions.get(r['image_hash'])
        if prediction is None:
            missing+=1
        else:
            ok.append(prediction['result']=='OK')
    return dict(evaluated=len(ok),passed=sum(ok),rejected=len(ok)-sum(ok),missing=missing,
                pass_rate=sum(ok)/len(ok) if ok else None)


def pair_pass_stats(pairs, model, unique=False):
    subset=[];seen=set()
    for row in pairs:
        if not row['ready'] or not row['nominal_ok']:
            continue
        if unique and row['wave_pair_key'] in seen:
            continue
        seen.add(row['wave_pair_key']);subset.append(row)
    passed=sum(r[model]=='OK' for r in subset)
    return dict(evaluated=len(subset),passed=passed,rejected=len(subset)-passed,
                pass_rate=passed/len(subset) if subset else None)


def training_ok_rows(annotations, dataset):
    known_ng={r['image_hash'] for r in annotations if r['status']=='ready' and r['label']=='NG'
              and r['dataset'] in (dataset,'训练集V3-针对0909漏检')}
    historical=[r for r in annotations if r['status']=='ready' and r['dataset']==dataset and r['label']=='OK']
    return historical,[r for r in historical if r['image_hash'] not in known_ng]


def full(run):
    out=run/'evaluation'
    manifest=json.loads((out/'manifest.json').read_text('utf-8'))
    focus_result=json.loads((out/'focus_results.json').read_text('utf-8'))
    if not focus_result['production_gate']:
        raise RuntimeError('Focus samples not all NG; full OK evaluation gate not satisfied')
    config=json.loads((run/'config.json').read_text('utf-8'))
    sources=[r for r in manifest['raw']+manifest['annotations'] if r['status']=='ready']
    images={r['image_hash']:r['image'] for r in sources}
    items=list(images.items())
    predictor=Predictor();all_predictions={}
    models=[('original',Path(config.get('evaluation_baseline_model_path',config['model_path']))),('new',Path(focus_result['selected']['path']))]
    for name,path in models:
        cached_path=out/f'predictions_{name}.json'
        if cached_path.exists():
            cached=json.loads(cached_path.read_text('utf-8'))
            if cached.get('sha256')==sha(path) and cached.get('confidence')==CONFIDENCE and all(k in cached.get('predictions',{}) for k in images):
                all_predictions[name]=cached['predictions']
                continue
        predictor.load(path);predictions={}
        for start in range(0,len(items),8):
            chunk=items[start:start+8]
            for (key,_),pred in zip(chunk,predictor.predict([p for _,p in chunk])):
                predictions[key]=pred
            if start%400==0:
                write_json(out/'inference_status.json',dict(model=name,done=len(predictions),total=len(items)))
        all_predictions[name]=predictions
        write_json(out/f'predictions_{name}.json',dict(model=str(path),sha256=sha(path),confidence=CONFIDENCE,predictions=predictions))
    raw=[r for r in manifest['raw'] if r['status']=='ready']
    nominal_ok=[r for r in raw if r['nominal_label']=='OK' and r['known_label'] not in ('NG','CONFLICT')]
    labels=dict(Counter(r['effective_label'] for r in raw))
    datasets=sorted({r['dataset'] for r in manifest['annotations']})
    summaries={}
    for name,pred in all_predictions.items():
        s=dict(raw_all_files=pass_stats(raw,pred),raw_all_unique_waveforms=pass_stats(raw,pred,True),
               raw_nominal_ng_unique_waveforms=pass_stats([r for r in raw if r['effective_label']=='NG'],pred,True),
               raw_nominal_ok_files=pass_stats(nominal_ok,pred),raw_nominal_ok_unique_waveforms=pass_stats(nominal_ok,pred,True),
               raw_nominal_ok_not_matching_training=pass_stats([r for r in nominal_ok if not r['matches_training_image']],pred,True),
               training_ok={},by_collection={})
        for dataset in datasets:
            historical,subset=training_ok_rows(manifest['annotations'],dataset)
            s['training_ok'][dataset]=dict(files=pass_stats(subset,pred),unique_images=pass_stats(subset,pred,True),
                historical_empty_annotation_files=pass_stats(historical,pred),excluded_known_ng_or_conflicting_files=len(historical)-len(subset))
        for collection in sorted({r['collection'] for r in raw}):
            subset=[r for r in raw if r['collection']==collection]
            s['by_collection'][collection]=dict(all_files=pass_stats(subset,pred),nominal_ok=pass_stats([r for r in nominal_ok if r['collection']==collection],pred))
        summaries[name]=s
    rows=[]
    for r in manifest['raw']:
        row=dict(r)
        for name,pred in all_predictions.items():
            row[name]=pred.get(r.get('image_hash'))
        rows.append(row)
    write_json(out/'raw_results.json',rows)
    write_json(out/'training_results.json',[dict(r,**{name:pred.get(r.get('image_hash')) for name,pred in all_predictions.items()}) for r in manifest['annotations']])
    # Pair-level results are shown only for unambiguous complete direction pairs.
    groups=defaultdict(list)
    for r in manifest['raw']:
        if r['pair_key']:
            groups[r['pair_key']].append(r)
    pairs=[];ambiguous=0
    for key,group in groups.items():
        if len(group)!=2 or {r['direction'] for r in group}!={'正转','反转'}:
            ambiguous+=1;continue
        pair=dict(pair_key=key,sources=[r['source'] for r in group],ready=all(r['status']=='ready' for r in group))
        pair['wave_pair_key']='|'.join(r.get('wave_hash','unknown') for r in sorted(group,key=lambda r:r['direction']))
        pair['nominal_ok']=all(r.get('nominal_label')=='OK' and r.get('known_label') not in ('NG','CONFLICT') for r in group)
        for name,pred in all_predictions.items():
            pair[name]=('NG' if any(pred[r['image_hash']]['result']=='NG' for r in group) else 'OK') if pair['ready'] else None
        pairs.append(pair)
    write_json(out/'pair_results.json',pairs)
    pair_summary={}
    unique_pair_summary={}
    for name in all_predictions:
        pair_summary[name]=pair_pass_stats(pairs,name)
        unique_pair_summary[name]=pair_pass_stats(pairs,name,True)
    write_json(out/'summary.json',dict(summaries=summaries,manifest_summary=manifest['summary'],effective_raw_labels=labels,
        evaluator_sha256=sha(Path(__file__)),
        excluded_known_ng_from_nominal_ok=sum(r['nominal_label']=='OK' and r['known_label']=='NG' for r in raw),
        nominal_ok_pair_summary=pair_summary,nominal_ok_unique_pair_summary=unique_pair_summary,
        complete_pairs=len(pairs),ambiguous_or_incomplete_pair_keys=ambiguous,
        confidence=CONFIDENCE,selected=focus_result['selected']['path'],
        caveats=['Filename OK is not independently verified ground truth.','Training OK pass rate is regression on seen data, not generalization.',
                 'Unsupported production input geometries are not silently resampled.','Exact waveform duplicates are collapsed in unique statistics.',
                 'Pair statistics require unambiguous matching by same directory and direction-substituted stem.']))
    print(json.dumps(summaries,ensure_ascii=False),flush=True)


if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('stage',choices=['prepare','focus','full'])
    parser.add_argument('--run',required=True,type=Path)
    args=parser.parse_args()
    globals()[args.stage](args.run.resolve())
