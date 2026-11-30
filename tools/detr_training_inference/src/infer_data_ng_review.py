"""Explicit on-demand inference and review of NG recordings in a date range."""
import argparse
import html
import json
import sys
from collections import Counter,defaultdict
from concurrent.futures import ThreadPoolExecutor
from datetime import date
from pathlib import Path

from PIL import Image,ImageDraw
from evaluate_v3 import ROOT,Predictor,prepare_raw,sha,write_json,image_hash,nominal_label
from scoped_v3_followthrough import recording_date
from report_v3_evaluation import table,link


def ng_groups(rows):
    groups={}
    for row in rows:
        if row.get('prediction',{}).get('result')!='NG':continue
        groups.setdefault(row['wave_hash'],[]).append(row)
    return list(groups.values())


def summary_for(rows):
    ready=[r for r in rows if r['status']=='ready']
    unique={r['wave_hash']:r for r in ready}
    return dict(files=len(rows),states=dict(Counter(r['status'] for r in rows)),
                file_predictions=dict(Counter(r['prediction']['result'] for r in ready)),
                unique_waveforms=len(unique),unique_predictions=dict(Counter(r['prediction']['result'] for r in unique.values())),
                by_collection={c:dict(files=len(g),ng=sum(r.get('prediction',{}).get('result')=='NG' for r in g),
                                      ok=sum(r.get('prediction',{}).get('result')=='OK' for r in g))
                               for c in sorted({r['collection'] for r in rows}) for g in [[r for r in rows if r['collection']==c]]})


def render(out,rows,summary,metadata):
    groups=ng_groups(rows)
    groups.sort(key=lambda g:(not any(r.get('original',{}).get('result')=='OK' for r in g),not any(r['nominal_label']=='OK' for r in g),-g[0]['prediction']['max_ng_score']))
    gallery=out/'NG图片';gallery.mkdir(exist_ok=True)
    cards=[];review=[]
    for i,group in enumerate(groups,1):
        row=group[0];overlay=gallery/f'{i:04d}_预测.png';clean=gallery/f'{i:04d}_原图.png'
        with Image.open(row['image']) as im:
            im=im.convert('RGB');im.save(clean)
            draw=ImageDraw.Draw(im)
            for b in row['prediction']['boxes']:
                draw.rectangle(b['box'],outline='red',width=2)
                draw.text((b['box'][0],max(0,b['box'][1]-12)),f'{b["confidence"]:.3f}',fill='red')
            im.save(overlay)
        new=any(r.get('original',{}).get('result')=='OK' for r in group)
        marked_ok=any(r['nominal_label']=='OK' for r in group)
        dates=sorted({r['collection'] for r in group})
        desc=f'{i:04d} '+Path(row['source']).name+f' · NG {row["prediction"]["max_ng_score"]:.3f}'
        if new:desc+=' · 原模型本方向通过→本模型拦截'
        record=dict(index=i,wave_hash=row['wave_hash'],image_hash=row['image_hash'],prediction=row['prediction'],
                    sources=[r['source'] for r in group],collections=dates,original_model_passed=new,nominal_ok=marked_ok,
                    clean_image=str(clean),prediction_image=str(overlay))
        review.append(record)
        cards.append('<section class="item" data-new="'+str(int(new))+'" data-ok="'+str(int(marked_ok))+'" data-date="'+html.escape('|'.join(dates),quote=True)+'"><h3>'+html.escape(desc)+'</h3><div class="image-pair"><figure><figcaption>无框原图</figcaption><img loading="lazy" width="599" height="257" alt="无框归一化原图" src="'+clean.relative_to(out).as_posix()+'"></figure><figure><figcaption>预测结果（红框）</figcaption><img loading="lazy" width="599" height="257" alt="模型预测图" src="'+overlay.relative_to(out).as_posix()+'"></figure></div><p>'+link(clean,'查看原图大图')+' · '+link(overlay,'查看预测大图')+' · '+' · '.join(link(r['source'],'原始TDMS '+str(j+1)) for j,r in enumerate(group))+'</p></section>')
    write_json(out/'NG清单.json',review)
    rows_table=[[html.escape(k),v['files'],v['ng'],v['ok']] for k,v in summary['by_collection'].items()]
    dates=''.join('<option>'+html.escape(c)+'</option>' for c in sorted(summary['by_collection']))
    header=f'<h1>data 0810—0909：第310轮模型NG筛选</h1><p>采集日期 {metadata["date_from"]} 至 {metadata["date_to"]}（含两端）；置信度&gt;0.4。有至少一个有效NG预测框即判该条录音NG。</p><p>共 {summary["files"]} 个TDMS文件：NG {summary["file_predictions"].get("NG",0)} 个，OK {summary["file_predictions"].get("OK",0)} 个。按相同录音内容去重后，NG {len(groups)} 条，以下全部提供预测图、无框原图和每个来源文件链接。</p><p>红框为模型预测，不是人工确认。原文件名OK不代表实际正常。模型四条重点样本精确框命中13/17，本次为用户明确要求的样本筛选，不宣称已达全框命中。</p><p>'+link(metadata['model'],'本次模型权重')+'</p>'
    controls='<p><label>批次 <select id="date" onchange="filter()"><option value="">全部</option>'+dates+'</select></label> <label><input id="new" type="checkbox" onchange="filter()">仅看原模型通过、本模型拦截</label> <label><input id="ok" type="checkbox" onchange="filter()">仅看文件原标OK</label> <span id="count"></span></p>'
    script='<script>function filter(){let count=0;document.querySelectorAll(".item").forEach(x=>{x.hidden=(document.getElementById("new").checked&&x.dataset.new!=="1")||(document.getElementById("ok").checked&&x.dataset.ok!=="1")||(document.getElementById("date").value&&!x.dataset.date.split("|").includes(document.getElementById("date").value));if(!x.hidden)count++});document.getElementById("count").textContent="显示 "+count+" 条"}filter()</script>'
    controls=controls.replace('仅看原模型通过、本模型拦截','仅看原模型本方向通过、本模型拦截')
    header+='<p>排序说明：优先展示旧模型本方向放行、新模型拦截的录音。这是按单条方向筛选；上位机任一方向拦截就判整组NG。</p>'
    if (out/'人工复判音频.html').exists():
        header+='<p><a href="人工复判音频.html">打开人工复判音频及模型核验</a></p>'
    exclusions=[r for r in rows if r['status']!='ready']
    excluded='<h2>未推理项</h2>'+('无。' if not exclusions else ''.join('<p>'+html.escape(r['source']+': '+r.get('error',''))+'</p>' for r in exclusions))
    page='<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>data NG筛选</title><style>body{max-width:1500px;margin:30px auto;padding:0 20px;font:16px/1.7 Microsoft YaHei;color:#19334b;background:#f3f6f9}table{border-collapse:collapse;width:100%;background:white}th,td{border:1px solid #cdd6df;padding:8px}.item{background:white;padding:16px;margin:16px 0}.item h3{font-size:17px;margin:0 0 12px;overflow-wrap:anywhere}.image-pair{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:16px}figure{margin:0;min-width:0}figcaption{font-weight:600;margin-bottom:6px}img{display:block;width:100%;height:auto}select{padding:6px;margin:5px}a{color:#0763b7}@media(max-width:850px){.image-pair{grid-template-columns:1fr}}</style>'+header+table(['批次','文件数','判NG','判OK'],rows_table)+'<h2>判NG的全部录音</h2>'+controls+''.join(cards)+excluded+script+'</html>'
    (out/'NG筛选报告.html').write_text(page,encoding='utf-8')


def run(source_run,out,model,start,end):
    out.mkdir(parents=True,exist_ok=False)
    metadata=dict(model=str(model),sha256=sha(model),date_from=start.isoformat(),date_to=end.isoformat(),confidence=.4,
                  authorization='用户明确要求对日期范围内data推理并展示NG，未要求全部框命中作为本次前提。')
    write_json(out/'run.json',metadata)
    cached=json.loads((source_run/'evaluation/manifest.json').read_text('utf-8'))['raw']
    by_path={r['source']:r for r in cached}
    files=[]
    for p in sorted((ROOT/'data').rglob('*.tdms')):
        rel=p.relative_to(ROOT/'data');row=dict(source=str(p),collection=rel.parts[0])
        d=recording_date(row)
        if d is not None and start<=d<=end:files.append(p)
    sys.path.insert(0,str(ROOT/'train/推理包/增加时域参数推理包'))
    cache=out/'转换图片';cache.mkdir()
    def prepare(item):
        i,p=item;r=by_path.get(str(p))
        if r and r['source_sha256']==sha(p) and r['status']=='ready' and Path(r['image']).exists():
            with Image.open(r['image']) as im:
                if image_hash(im)==r['image_hash']:return dict(r)
        return prepare_raw((i,p,cache))
    with ThreadPoolExecutor(max_workers=2) as pool:rows=list(pool.map(prepare,enumerate(files)))
    write_json(out/'manifest.json',rows)
    old=json.loads((source_run/'evaluation/predictions_original.json').read_text('utf-8'))
    images={r['image_hash']:r['image'] for r in rows if r['status']=='ready'}
    items=list(images.items());predictions={}
    predictor=Predictor();predictor.load(model)
    for start_index in range(0,len(items),8):
        batch=items[start_index:start_index+8]
        for (key,_),p in zip(batch,predictor.predict([path for _,path in batch])):predictions[key]=p
        if start_index%80==0:
            write_json(out/'status.json',dict(stage='inference',done=len(predictions),total=len(items)))
    for row in rows:
        row['prediction']=predictions.get(row.get('image_hash'),{})
        row['original']=old['predictions'].get(row.get('image_hash'),{})
    write_json(out/'全部推理结果.json',rows)
    summary=summary_for(rows);write_json(out/'summary.json',summary)
    write_json(out/'status.json',dict(stage='exporting_images'))
    render(out,rows,summary,metadata)
    write_json(out/'status.json',dict(stage='completed',report=str(out/'NG筛选报告.html'),summary=summary))


if __name__=='__main__':
    parser=argparse.ArgumentParser();parser.add_argument('--source-run',type=Path,required=True);parser.add_argument('--out',type=Path,required=True);parser.add_argument('--model',type=Path,required=True)
    parser.add_argument('--start',type=date.fromisoformat,required=True);parser.add_argument('--end',type=date.fromisoformat,required=True)
    a=parser.parse_args();run(a.source_run.resolve(),a.out.resolve(),a.model.resolve(),a.start,a.end)
