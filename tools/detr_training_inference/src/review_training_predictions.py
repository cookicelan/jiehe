"""Infer and visualize every training image, including passed OK and missed NG."""
import html
import json
from collections import defaultdict
from pathlib import Path

from PIL import Image, ImageDraw
from evaluate_v3 import Predictor, matching, write_json, sha
from report_v3_evaluation import table, link


def render_training_report(run, rows, selected, strict_gate, during_training=False):
    out=run/'evaluation';gallery=out/'训练集全部预测';gallery.mkdir(exist_ok=True)
    groups={}
    for row in rows:
        if row['status']!='ready':continue
        key=(row['dataset'],row['image_hash'],json.dumps(row['boxes'],sort_keys=True))
        group=groups.setdefault(key,dict(row,sources=[]))
        group['sources'].append(row['source'])
    counts=defaultdict(lambda:dict(images=0,ok=0,ok_passed=0,ng=0,ng_detected=0,gt=0,matched=0))
    cards=[]
    for i,row in enumerate(groups.values(),1):
        pred=row['prediction'];m=row['matching'];s=counts[row['dataset']]
        s['images']+=1;s['gt']+=m['gt_count'];s['matched']+=m['matched_gt']
        s['ok']+=not bool(row['boxes']);s['ok_passed']+=not row['boxes'] and pred['result']=='OK'
        s['ng']+=bool(row['boxes']);s['ng_detected']+=bool(row['boxes']) and pred['result']=='NG'
        target=gallery/f'{i:04d}.png'
        with Image.open(row['image']) as image:
            image=image.convert('RGB');draw=ImageDraw.Draw(image)
            for box in row['boxes']:draw.rectangle(box[:4],outline='lime',width=1)
            for box in pred['boxes']:
                draw.rectangle(box['box'],outline='red',width=2)
                draw.text((box['box'][0],max(0,box['box'][1]-12)),f'{box["confidence"]:.3f}',fill='red')
            image.save(target)
        row['review_image']=str(target)
        issue=m['matched_gt']<m['gt_count'] or (not row['boxes'] and pred['result']=='NG')
        v3=row['dataset']=='训练集V3-针对0909漏检'
        cards.append(f'<details class="item" data-v3="{int(v3)}" data-issue="{int(issue)}"><summary>'+html.escape(row['dataset']+' / '+Path(row['source']).name)+f'：{pred["result"]}，框命中{m["matched_gt"]}/{m["gt_count"]}（同图同标注{len(row["sources"])}份）</summary><img loading="lazy" src="'+target.relative_to(run).as_posix()+'"><p>'+link(row['image'],'无框原图')+' · '+' · '.join(link(s,'原文件') for s in row['sources'])+'</p></details>')
    stats=[]
    for dataset,s in counts.items():
        stats.append([html.escape(dataset),s['images'],f'{s["ok_passed"]}/{s["ok"]}',f'{s["ng_detected"]}/{s["ng"]}',f'{s["matched"]}/{s["gt"]}',f'{s["matched"]/s["gt"]:.1%}' if s['gt'] else '—'])
    excluded=[r for r in rows if r['status']!='ready']
    gate_note='四条全部人工框已命中，按条件提前停止。' if strict_gate else '已达训练轮数上限，四条全部框命中条件仍未满足；以下使用已保存检查点中最低单条命中率最高、再按总命中数排序的模型供复核。'
    if during_training:
        gate_note='训练进行中的阶段检查，尚未达到四条全部人工框命中条件；此次推理不停止训练。'
    datasets='、'.join(sorted({r['dataset'] for r in rows if 'dataset' in r}))
    header=f'<h1>训练集全部图片推理对照</h1><p>本轮第{selected["epoch"]}轮，累计第{selected["cumulative_epoch"]}轮。{gate_note}</p><p>绿色是人工框，红色是预测框。阈值&gt;0.4，IoU≥0.5，一对一匹配；命中率按人工框计。空标注不一定代表真实正常，整图判NG也不等于框命中。</p><p>覆盖{html.escape(datasets)}的全部{len(rows)}个文件；相同版本同图同标注合并展示，共{len(groups)}项；规格不支持{len(excluded)}项单独列出。本轮训练使用V3，默认显示V3，可切换查看本报告纳入的全部版本。</p>'
    controls='<p><label><input id="v3" type="checkbox" checked onchange="filter()">仅看V3</label> <label><input id="issue" type="checkbox" onchange="filter()">仅看漏框或空标注被拦截</label></p>'
    script='<script>function filter(){document.querySelectorAll(".item").forEach(x=>x.hidden=(document.getElementById("v3").checked&&x.dataset.v3!=="1")||(document.getElementById("issue").checked&&x.dataset.issue!=="1"))}filter()</script>'
    exclusions='<h2>未推理项</h2>'+''.join('<p>'+html.escape(r['source']+'：'+r.get('error','unsupported'))+'</p>' for r in excluded)
    (run/'训练集推理报告.html').write_text('<!doctype html><meta charset="utf-8"><title>训练集推理对照</title><style>body{max-width:1200px;margin:30px auto;font:16px/1.7 Microsoft YaHei;background:#f4f7fa}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccc;padding:8px}details{background:white;margin:10px 0;padding:12px}img{max-width:100%}summary{cursor:pointer}</style>'+header+table(['版本','去重图','空标注OK通过','标注NG整图检出','人工框命中','人工框命中率'],stats)+controls+''.join(cards)+exclusions+script,encoding='utf-8')
    write_json(out/'training_review_summary.json',dict(total_files=len(rows),unique_review_items=len(groups),excluded=len(excluded),datasets=dict(counts),strict_gate=strict_gate,selected=selected['path']))
    write_json(out/'training_review_images.json',list(groups.values()))


def evaluate_training(run, selected, strict_gate, device='cuda', during_training=False):
    out=run/'evaluation'
    manifest=json.loads((out/'manifest.json').read_text('utf-8'))
    rows=manifest['annotations']
    images={r['image_hash']:r['image'] for r in rows if r['status']=='ready'}
    predictor=Predictor(device=device);predictor.load(selected['path']);predictions={}
    items=list(images.items())
    for start in range(0,len(items),8):
        batch=items[start:start+8]
        for (key,_),pred in zip(batch,predictor.predict([p for _,p in batch])):predictions[key]=pred
        if start%40==0:
            write_json(out/'training_inference_status.json',dict(done=len(predictions),total=len(items),device=device))
    results=[]
    for row in rows:
        r=dict(row)
        if r['status']=='ready':
            r['prediction']=predictions[r['image_hash']]
            r['matching']=matching(r['prediction']['boxes'],[b[:4] for b in r['boxes']])
        results.append(r)
    write_json(out/'training_all_predictions.json',dict(model=selected['path'],sha256=sha(selected['path']),confidence=.4,iou=.5,device=device,rows=results))
    render_training_report(run,results,selected,strict_gate,during_training=during_training)
    write_json(out/'training_inference_status.json',dict(done=len(predictions),total=len(items),device=device,status='completed'))
    del predictor
