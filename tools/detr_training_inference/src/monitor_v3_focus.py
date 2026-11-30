"""Check actual localization every saved epoch, without another GPU model."""
import json
import html
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

from evaluate_v3 import decode, matching, sha, write_json


def qualifies(cases, expected_count=4):
    return (len(cases)==expected_count
            and all(c['result']=='NG' and c['gt_count']>0 and c['matched_gt']==c['gt_count'] for c in cases))


def render_progress(out, payload):
    out=Path(out)
    blocks=['<h1>第200轮权重继续训练：重点样本检查</h1>',
            '<p>本轮最多再训练500轮，冻结0轮。每10轮保存并检查一次。绿色为人工标注，红色为预测。</p>',
            '<p>停训条件：四条的所有人工框全部命中（NG置信度&gt;0.4，IoU≥0.5，一对一匹配）。这是训练内拟合检查，不代表独立泛化效果。</p>']
    if payload['selected']:
        blocks.append('<p><strong>已达到停训条件，后续执行全量分析。</strong></p>')
    blocks.append('<p><a href="../筛选报告.html">全量筛选报告（全量分析结束后生成）</a></p>')
    blocks.append('<p><a href="../训练集推理报告.html">训练集全部图片推理对照（停训后优先生成）</a></p>')
    for record in reversed(payload['results']):
        blocks.append(f'<h2>本轮第{record["epoch"]}轮／累计第{record["cumulative_epoch"]}轮</h2>')
        for i,c in enumerate(record['cases']):
            blocks.append('<p>'+html.escape(Path(c['source']).name)+f'：{c["result"]}，最高分{c["max_ng_score"]:.3f}，命中{c["matched_gt"]}/{c["gt_count"]}框（{c["matched_gt"]/c["gt_count"]:.1%}）</p>')
            blocks.append(f'<img loading="lazy" width="599" src="epoch_{record["epoch"]:03d}/{i+1:02d}.png">')
    (out/'训练进度.html').write_text('<!doctype html><meta charset="utf-8"><title>继续训练进度</title><style>body{max-width:1100px;margin:30px auto;font:16px/1.7 Microsoft YaHei;background:#f4f7fa;color:#182b40}img{max-width:100%}</style>'+''.join(blocks),encoding='utf-8')


class FocusMonitor:
    def __init__(self, config, save_dir, period):
        self.out=Path(config['output_dir'])
        self.out.mkdir(parents=True,exist_ok=True)
        data=json.loads(Path(config['manifest']).read_text('utf-8'))
        self.rows=[r for r in data['images'] if r['focus']]
        if config.get('exact_annotations'):
            annotation=json.loads(Path(config['exact_annotations']).read_text('utf-8'))['annotations']
            by_hash={r['image_hash']:r for r in annotation if r['status']=='ready' and r['dataset']=='训练集V3-针对0909漏检'}
            for row in self.rows:row['boxes']=by_hash[row['hash']]['boxes']
        if len(self.rows)!=4 or any(not r['boxes'] for r in self.rows):
            raise ValueError('Exactly four annotated focus images are required')
        self.training=Path(save_dir)
        self.offset=config['epoch_offset']
        self.records=[]
        if config.get('previous_progress'):
            self.records=json.loads(Path(config['previous_progress']).read_text('utf-8'))['results']
            for record in self.records:
                record['all_localized']=qualifies(record['cases'])

    def check(self, model, epoch, val_loss):
        import torch
        from utils.utils import preprocess_input
        checkpoints=list(self.training.glob(f'ep{epoch:03d}-*.pth'))
        if len(checkpoints)!=1:
            raise ValueError('Expected one finished periodic checkpoint')
        arrays=[]
        for row in self.rows:
            with Image.open(row['image']) as im:
                if im.size!=(599,257):
                    raise ValueError('Unexpected focus image geometry')
                arrays.append(np.transpose(preprocess_input(np.asarray(im.convert('RGB'),dtype=np.float32)),(2,0,1)))
        was_training=model.training
        model.eval()
        try:
            with torch.inference_mode():
                output=model(torch.from_numpy(np.stack(arrays)).to(next(model.parameters()).device))
                scores=output['pred_logits'].softmax(-1)[...,0].cpu().numpy()
                boxes=output['pred_boxes'].cpu().numpy()
        finally:
            model.train(was_training)
        cases=[]
        gallery=self.out/f'epoch_{epoch:03d}'
        gallery.mkdir(exist_ok=True)
        for index,(row,s,b) in enumerate(zip(self.rows,scores,boxes)):
            pred=decode(s,b,.4)
            gt=[v[:4] for v in row['boxes']]
            case=dict(source=row['files'][0],image=row['image'],image_hash=row['hash'],
                      ground_truth=gt,**pred,**matching(pred['boxes'],gt))
            cases.append(case)
            with Image.open(row['image']) as im:
                im=im.convert('RGB');draw=ImageDraw.Draw(im)
                for box in gt:draw.rectangle(box,outline='lime',width=1)
                for box in pred['boxes']:
                    draw.rectangle(box['box'],outline='red',width=2)
                    draw.text((box['box'][0],max(0,box['box'][1]-12)),f'{box["confidence"]:.3f}',fill='red')
                im.save(gallery/f'{index+1:02d}.png')
        result=dict(path=str(checkpoints[0]),sha256=sha(checkpoints[0]),kind='periodic',
                    epoch=epoch,cumulative_epoch=epoch+self.offset,val_loss=val_loss,cases=cases,
                    all_ng=all(c['result']=='NG' for c in cases),all_localized=qualifies(cases))
        self.records.append(result)
        selected=result if result['all_localized'] else None
        payload=dict(confidence=.4,iou=.5,epoch_offset=self.offset,
                   selection_rule='First periodic checkpoint matching ALL ground-truth boxes in ALL four focus images, one-to-one IoU>=0.5 and confidence>0.4.',
                   results=self.records,selected=selected,production_gate=bool(selected),localization_gate=bool(selected))
        write_json(self.out/'focus_progress.json',payload)
        render_progress(self.out,payload)
        print('FOCUS_CHECK',epoch,[c['matched_gt'] for c in cases],flush=True)
        return bool(selected)
