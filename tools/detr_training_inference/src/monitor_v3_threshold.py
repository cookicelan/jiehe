"""Inspect every DETR query and measure thresholds on the two exact targets."""
import html
import json
import shutil
from pathlib import Path

import numpy as np
from scipy.optimize import linear_sum_assignment
from PIL import Image

from evaluate_v3 import decode, image_hash, sha, write_json


def assign(predictions, ground_truth, threshold=0., min_iou=.5):
    """Maximum-cardinality one-to-one match, then favor IoU and confidence."""
    eligible=[(i,p) for i,p in enumerate(predictions) if p['confidence']>threshold]
    if not eligible or not ground_truth:
        return []
    overlaps=np.zeros((len(ground_truth),len(eligible)))
    for g,b in enumerate(ground_truth):
        for j,(_,p) in enumerate(eligible):
            a=p['box']
            inter=max(0.,min(a[2],b[2])-max(a[0],b[0]))*max(0.,min(a[3],b[3])-max(a[1],b[1]))
            union=(a[2]-a[0])*(a[3]-a[1])+(b[2]-b[0])*(b[3]-b[1])-inter
            overlaps[g,j]=inter/union if union>0 else 0.
    valid=overlaps>=min_iou
    # A bonus larger than the sum of secondary scores prioritizes cardinality.
    bonus=len(ground_truth)+1
    scores=np.asarray([p['confidence'] for _,p in eligible])
    quality=np.where(valid,bonus+.5*overlaps+.25*scores[None,:],0.)
    gs,ps=linear_sum_assignment(quality,maximize=True)
    return [dict(gt=int(g),prediction=eligible[j][0],iou=float(overlaps[g,j]),confidence=float(eligible[j][1]['confidence']))
            for g,j in zip(gs,ps) if valid[g,j]]


def analyze(predictions, ground_truth):
    all_matches=assign(predictions,ground_truth)
    boundary=None
    if len(all_matches)==len(ground_truth) and ground_truth:
        for score in sorted({p['confidence'] for p in predictions},reverse=True):
            candidates=assign(predictions,ground_truth,float(np.nextafter(score,-np.inf)))
            if len(candidates)==len(ground_truth):
                boundary=float(score)
                all_matches=candidates
                break
    table=[]
    for threshold in (0.,.0001,.001,.005,.01,.02,.05,.1,.2,.3,.4,.5,.6,.7,.8,.9):
        matches=assign(predictions,ground_truth,threshold)
        table.append(dict(threshold=threshold,matched=len(matches),gt=len(ground_truth),
                          boxes=sum(p['confidence']>threshold for p in predictions)))
    return dict(matches=all_matches,matched_gt=len(all_matches),gt_count=len(ground_truth),
                full_match_score_boundary=boundary,threshold_sweep=table)


def rank(record):
    cases=record['cases']
    return (min(c['matched_gt']/c['gt_count'] for c in cases),sum(c['matched_gt'] for c in cases),
            record['full_match_score_boundary'] or 0.,
            sum(m['confidence'] for c in cases for m in c['matches']))


class ThresholdMonitor:
    def __init__(self, config, save_dir, period):
        self.config=config
        self.out=Path(config['output_dir']);self.out.mkdir(parents=True,exist_ok=True)
        self.training=Path(save_dir);self.training.mkdir(parents=True,exist_ok=True)
        self.period=period
        self.exact=json.loads(Path(config['exact_targets']).read_text('utf-8'))
        manifest=json.loads(Path(config['manifest']).read_text('utf-8'))
        by_hash={r['hash']:r for r in manifest['images']}
        self.rows=[]
        for i,target in enumerate(self.exact['targets']):
            source=by_hash[target['image_hash']]['image']
            with Image.open(source) as im:
                assert image_hash(im)==target['image_hash']
                im.convert('RGB').save(self.out/f'target_{i}.png')
            self.rows.append(dict(source=target['tdms'],image=str(source),display_image=f'target_{i}.png',
                                  ground_truth=target['boxes']))
        assert len(self.rows)==2 and sum(len(r['ground_truth']) for r in self.rows)==5
        self.records=[];self.best=None;self.best_improved_epoch=0;self.significant_record=None
        existing=self.out/'threshold_progress.json'
        if existing.exists():
            data=json.loads(existing.read_text('utf-8'));self.records=data['results']
        self.render('waiting_for_first_checkpoint')

    def evaluate(self,model,epoch,val_loss=None):
        import torch
        from utils.utils import preprocess_input
        arrays=[]
        for row in self.rows:
            with Image.open(row['image']) as im:
                arrays.append(np.transpose(preprocess_input(np.asarray(im.convert('RGB'),dtype=np.float32)),(2,0,1)))
        was_training=model.training;model.eval()
        try:
            with torch.inference_mode():
                output=model(torch.from_numpy(np.stack(arrays)).to(next(model.parameters()).device))
                scores=output['pred_logits'].softmax(-1)[...,0].cpu().numpy()
                coordinates=output['pred_boxes'].cpu().numpy()
        finally:
            model.train(was_training)
        cases=[]
        for row,s,b in zip(self.rows,scores,coordinates):
            pred=decode(s,b,0.)
            cases.append(dict(**row,predictions=pred['boxes'],raw_query_scores=list(map(float,s)),
                              raw_query_coordinates=b.tolist(),**analyze(pred['boxes'],row['ground_truth'])))
        boundaries=[c['full_match_score_boundary'] for c in cases]
        boundary=min(boundaries) if all(x is not None for x in boundaries) else None
        return dict(epoch=epoch,val_loss=val_loss,cases=cases,
                    full_match_score_boundary=boundary,all_localized=boundary is not None)

    def check(self,model,epoch,val_loss):
        matches=list(self.training.glob(f'ep{epoch:03d}-*.pth'))
        assert len(matches)==1
        checkpoint=matches[0]
        record=self.evaluate(model,epoch,val_loss)
        record['sha256']=sha(checkpoint)
        # Fixed slots prevent growth without deleting any unrelated file.
        latest=self.training/'latest_weights.pth'
        assert checkpoint.resolve().parent==latest.resolve().parent==self.training.resolve()
        checkpoint.replace(latest)
        if self.best is None or rank(record)>rank(self.best):
            previous=self.significant_record
            self.best=record
            shutil.copy2(latest,self.training/'best_focus_weights.pth')
            # Tiny numerical jitter does not reset the plateau timer.
            if previous is None or rank(record)[:2]>rank(previous)[:2] or ((record['full_match_score_boundary'] or 0.)-(previous['full_match_score_boundary'] or 0.)>=.001):
                self.best_improved_epoch=epoch
                self.significant_record=record
        self.records.append(record)
        stop=bool(self.best['all_localized'] and epoch>=self.config.get('minimum_epochs',50)
                  and epoch-self.best_improved_epoch>=self.config.get('plateau_epochs',50))
        self.render('plateau_completed' if stop else 'training')
        print('THRESHOLD_CHECK',epoch,[c['matched_gt'] for c in record['cases']],record['full_match_score_boundary'],flush=True)
        return stop

    def render(self,state):
        payload=dict(state=state,display_confidence=0.,iou=.5,strict_threshold=True,
                     results=self.records,best=self.best,best_improved_epoch=self.best_improved_epoch,
                     stop_rule='最多500轮；每10轮检查。两条共5框全命中后，可用阈值连续50轮无明显提升时停训，最少训练50轮。',
                     interpretation='score_boundary表示保持5/5框命中的阈值上界，实际阈值必须严格小于该值。阈值0的无关框不计命中。',
                     best_weights=str(self.training/'best_focus_weights.pth'),latest_weights=str(self.training/'latest_weights.pth'))
        write_json(self.out/'threshold_progress.json',payload)
        encoded=json.dumps(payload,ensure_ascii=False).replace('</','<\/')
        page='''<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>漏检样本训练与置信度</title><style>body{max-width:1500px;margin:24px auto;padding:0 20px;background:#f3f6f9;color:#19334b;font:16px/1.6 Microsoft YaHei}.card{background:white;padding:16px;margin:16px 0}canvas{width:100%;height:auto}table{border-collapse:collapse;width:100%;font-size:14px}td,th{border:1px solid #bbcbd8;padding:6px}input,select{font:inherit;padding:5px}.pair{display:grid;grid-template-columns:1fr 1fr;gap:16px}h2{font-size:18px;overflow-wrap:anywhere}.tools{position:sticky;top:0;background:#e2ebf5;padding:12px;z-index:1}@media(max-width:950px){.pair{grid-template-columns:1fr}}</style>
<h1>两个漏检样本：训练与置信度检查</h1><p>展示阈值最低为0，完整保留每张图100个候选的原始输出。绿色是最新人工框，红色是预测。默认展示一对一匹配的预测以便读分数，也可切换全部候选。命中要求IoU≥0.5，不把无关低分框当成检出。</p><p>继续训练最多500轮，每10轮检查；达到5/5框后，可用阈值连续50轮无明显提升则停训。训练期间仅保存最佳、最新两份权重。此页需刷新查看新检查点。</p><p id="summary"></p>
<div class="tools">检查点 <select id="epoch" onchange="draw()"></select> 阈值 <input id="threshold" type="number" min="0" max="1" step="0.001" value="0" onchange="draw()"> <select id="mode" onchange="draw()"><option value="matched">匹配框（清晰读分数）</option><option value="all">全部候选框</option></select></div><div id="cards" class="pair"></div><div id="sweep" class="card"></div><p><a href="threshold_progress.json">完整候选、阈值与匹配JSON</a></p><script>const data='''+encoded+''';
const records=data.results;const select=document.getElementById('epoch');for(const r of [...records].reverse()){let o=document.createElement('option');o.value=r.epoch;o.textContent=r.epoch===0?'训练起点（第310轮旧权重）':'本轮第'+r.epoch+'轮';select.appendChild(o)}
function fmt(x){return x===null?'未全命中':x.toFixed(6)}const best=data.best;document.getElementById('summary').textContent='状态：'+data.state+(best?'；最佳第'+best.epoch+'轮，5框全命中的阈值需小于 '+fmt(best.full_match_score_boundary):'；正在准备/训练，检查结果见下方。');
function draw(){let r=records.find(x=>x.epoch==select.value);let cards=document.getElementById('cards');cards.replaceChildren();if(!r)return;const t=Math.max(0,Math.min(1,Number(document.getElementById('threshold').value)||0));r.cases.forEach((c,index)=>{let div=document.createElement('div');div.className='card';let title=document.createElement('h2');title.textContent=c.source.split(/[\\/]/).pop();div.appendChild(title);let text=document.createElement('p');text.textContent='最低阈值命中 '+c.matched_gt+'/'+c.gt_count+'；全框阈值上界 '+fmt(c.full_match_score_boundary);div.appendChild(text);let canvas=document.createElement('canvas');canvas.width=1198;canvas.height=514;div.appendChild(canvas);let ctx=canvas.getContext('2d');ctx.scale(2,2);let im=new Image();im.onload=()=>{ctx.drawImage(im,0,0,599,257);function box(b,color,label){ctx.strokeStyle=color;ctx.lineWidth=.8;ctx.strokeRect(b[0],b[1],b[2]-b[0],b[3]-b[1]);ctx.font='8px sans-serif';ctx.fillStyle=color;ctx.fillText(label,b[0],Math.max(8,b[1]-2))}c.ground_truth.forEach((b,i)=>box(b,'#00ff00','GT'+(i+1)));c.predictions.forEach((p,i)=>{if(p.confidence<=t)return;if(document.getElementById('mode').value==='matched'&&!c.matches.some(m=>m.prediction===i))return;box(p.box,'#ff453a',p.confidence.toFixed(6))})};im.src=c.display_image;let table=document.createElement('table');table.innerHTML='<tr><th>人工框</th><th>匹配预测置信度</th><th>IoU</th></tr>'+c.ground_truth.map((_,i)=>{let m=c.matches.find(m=>m.gt===i);return '<tr><td>'+(i+1)+'</td><td>'+(m?fmt(m.confidence):'无匹配')+'</td><td>'+(m?m.iou.toFixed(3):'—')+'</td></tr>'}).join('');div.appendChild(table);cards.appendChild(div)});document.getElementById('sweep').innerHTML='<h2>固定阈值比较（一对一匹配）</h2><table><tr><th>阈值</th><th>反转命中框</th><th>正转命中框</th><th>两条合计候选框</th></tr>'+r.cases[0].threshold_sweep.map((s,i)=>{let b=r.cases[1].threshold_sweep[i];return '<tr><td>'+s.threshold+'</td><td>'+s.matched+'/'+s.gt+'</td><td>'+b.matched+'/'+b.gt+'</td><td>'+(s.boxes+b.boxes)+'</td></tr>'}).join('')+'</table>'}draw();</script></html>'''
        (self.out/'训练与置信度.html').write_text(page,encoding='utf-8')
