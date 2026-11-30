"""Train additional epochs, stop on focus localization, then export all NG images."""
import argparse
import html
import json
import os
import shutil
import subprocess
import sys
import time
import traceback
from pathlib import Path

from PIL import Image, ImageDraw
from evaluate_v3 import Predictor, sha, write_json, training_ok_rows
from report_v3_evaluation import summarize_reviewed_cohort, table, rate, link

CODE=Path(__file__).resolve().parent


def status(run, stage, **extra):
    write_json(run/'workflow_status.json',dict(stage=stage,pid=os.getpid(),time=time.strftime('%Y-%m-%d %H:%M:%S'),**extra))


def invoke(run, name, command):
    status(run,name)
    with (run/(name+'.log')).open('w',encoding='utf-8') as log:
        result=subprocess.run([sys.executable,'-u',*map(str,command)],cwd=CODE,stdout=log,stderr=subprocess.STDOUT,
                              env=dict(os.environ,PYTHONIOENCODING='utf-8',OMP_NUM_THREADS='4',OPENBLAS_NUM_THREADS='4'))
    if result.returncode:
        raise RuntimeError(f'{name} failed with exit code {result.returncode}')


def evaluate_svm(run, previous):
    out=run/'evaluation'
    rows=json.loads((previous/'evaluation/svm_cohort_match.json').read_text('utf-8'))
    predictions=json.loads((out/'predictions_new.json').read_text('utf-8'))
    raw=json.loads((out/'raw_results.json').read_text('utf-8'))
    by_id={r['id']:r for r in raw}
    pending=[]
    for r in rows:
        if r['label']!='OK':
            continue
        matches=[by_id[i] for i in r['matched_raw_ids'] if i in by_id]
        if matches:
            r['new']=matches[0]['new']
        elif r.get('image_hash') in predictions['predictions']:
            r['new']=predictions['predictions'][r['image_hash']]
        else:
            r['new']=None
            pending.append(r)
    if pending:
        predictor=Predictor();predictor.load(predictions['model'])
        for start in range(0,len(pending),8):
            batch=pending[start:start+8]
            for row,p in zip(batch,predictor.predict([r['image'] for r in batch])):
                row['new']=p
        del predictor
    # Only OK rows were reevaluated here; do not export stale NG predictions.
    rows=[r for r in rows if r['label']=='OK']
    write_json(out/'svm_ok_results.json',rows)
    try:
        review=summarize_reviewed_cohort(rows)
    except ValueError as error:
        review=dict(correction_available=False,reason=str(error),
                    nominal_ok=len(rows),new_rejected=sum(r['new']['result']=='NG' for r in rows),
                    historical_original_corrected_ok_rate=1163/1169)
    write_json(out/'historical_review_adjustment.json',review)
    return rows,review


def export_report(run, svm_rows, review):
    out=run/'evaluation'
    summary=json.loads((out/'summary.json').read_text('utf-8'))
    raw=json.loads((out/'raw_results.json').read_text('utf-8'))
    train=json.loads((out/'training_results.json').read_text('utf-8'))
    focus=json.loads((out/'focus_results.json').read_text('utf-8'))
    selected=focus['selected']
    gallery=out/'候选模型全部NG图片';gallery.mkdir(exist_ok=True)
    # One entry per exact normalized RGB image; retain every source association.
    groups={}
    for kind,rows in [('data',raw),('DETR训练集',train),('SVM历史OK',svm_rows)]:
        for r in rows:
            if not r.get('new') or r['new']['result']!='NG':continue
            # Matched SVM rows are already represented by raw entries.
            if kind=='SVM历史OK' and r.get('matched_raw_ids'):continue
            key=r['image_hash']
            group=groups.setdefault(key,dict(image=r['image'],image_hash=key,prediction=r['new'],sources=[],old_ok=False,nominal_ok=False))
            group['sources'].append(dict(kind=kind,source=r['source']))
            group['old_ok']|=r['original']['result']=='OK'
            group['nominal_ok']|=(r.get('nominal_label')=='OK' or r.get('label')=='OK')
    ordered=sorted(groups.values(),key=lambda g:(not(g['old_ok'] and g['nominal_ok']),-g['prediction']['max_ng_score']))
    cards=[]
    for i,g in enumerate(ordered,1):
        target=gallery/f'{i:04d}.png'
        with Image.open(g['image']) as image:
            image=image.convert('RGB');draw=ImageDraw.Draw(image)
            for b in g['prediction']['boxes']:
                draw.rectangle(b['box'],outline='red',width=2)
                draw.text((b['box'][0],max(0,b['box'][1]-12)),f'{b["confidence"]:.3f}',fill='red')
            image.save(target)
        g['review_image']=str(target)
        # Export clean normalized image alongside overlay for manual annotation.
        clean=gallery/f'{i:04d}_原图.png';shutil.copy2(g['image'],clean)
        g['clean_image']=str(clean)
        added=g['old_ok'] and g['nominal_ok']
        title=Path(g['sources'][0]['source']).name
        cards.append(f'<details class="item" data-added="{int(added)}"><summary>{i:04d} '+html.escape(title)+
                     (' · 名义OK新增拦截' if added else ' · 候选判NG')+f' · {g["prediction"]["max_ng_score"]:.3f}</summary>'+
                     '<img loading="lazy" width="599" src="'+target.relative_to(run).as_posix()+'"><p>'+link(clean,'无框归一化原图')+' · '+
                     ' · '.join(link(s['source'],s['kind']+'原始文件') for s in g['sources'])+'</p></details>')
    write_json(out/'候选模型全部NG清单.json',ordered)
    stats=summary['summaries'];rows=[]
    for label,key in [('data名义OK·去重录音','raw_nominal_ok_unique_waveforms'),('data全部文件（混合标签）','raw_all_files')]:
        a,b=stats['original'][key],stats['new'][key]
        rows.append([label,f'{a["passed"]}/{a["evaluated"]}',f'{b["passed"]}/{b["evaluated"]}',rate(a['pass_rate']),rate(b['pass_rate'])])
    for name in stats['original']['training_ok']:
        a=stats['original']['training_ok'][name]['unique_images'];b=stats['new']['training_ok'][name]['unique_images']
        rows.append([name+'·空标注OK去重',f'{a["passed"]}/{a["evaluated"]}',f'{b["passed"]}/{b["evaluated"]}',rate(a['pass_rate']),rate(b['pass_rate'])])
    a,b=summary['nominal_ok_pair_summary']['original'],summary['nominal_ok_pair_summary']['new']
    rows.append(['data名义OK·完整正反转组',f'{a["passed"]}/{a["evaluated"]}',f'{b["passed"]}/{b["evaluated"]}',rate(a['pass_rate']),rate(b['pass_rate'])])
    blocks=['<h1>继续训练与全量样本筛选</h1>',f'<p>采用本轮第{selected["epoch"]}轮／累计第{selected["cumulative_epoch"]}轮权重；四条样本全部人工框命中后自动停训。模型用于筛选，不部署、不自动修改训练标签。</p>',
            '<p>'+link(run/'训练集推理报告.html','训练集全部图片：预测与人工标注对照')+'</p>',
            '<p>'+link(run/'monitor/训练进度.html','四条样本各检查点预测图')+' · '+link(Path(selected['path']),'选中权重')+'</p>',
            '<h2>同阈值0.4对比</h2><p>原模型指之前表现好的生产模型，不是本轮起始的第200轮权重。名义OK拦截不是已确认过杀。推理范围以本次筛选清单为准。</p>',
            table(['范围','原通过/总数','候选通过/总数','原通过率','候选通过率'],rows)]
    if review is not None and 'effective_ok' in review:
        rows2=[]
        for label,key in [('原模型','original'),('候选模型','new')]:
            r=review[key];rows2.append([label,r['nominal_rejected'],r['corrected_ok_rejected'],f'{r["passed"]}/{r["evaluated"]}',rate(r['pass_rate'])])
        blocks.extend(['<h2>SVM历史1258条OK：扣除人工确认的89条异音</h2>',table(['模型','总拦截','修正标签下OK拦截','通过/有效OK','通过率'],rows2),'<p>候选保留了原模型全部95条拦截，故可沿用89条汇总修正；候选新增拦截仍需复判。</p>'])
    elif review is not None:
        blocks.append('<p>SVM汇总修正暂不能沿用：'+html.escape(review['reason'])+'。原模型历史修正直通率99.49%；不虚构候选的真实过杀数量。</p>')
    scope=json.loads((out/'manifest.json').read_text('utf-8')).get('requested_scope') if (out/'manifest.json').exists() else None
    if scope:
        blocks.insert(1,'<p>范围：完整V3训练集；data采集日期 '+html.escape(scope['start'])+' 至 '+html.escape(scope['end'])+'（含两端）。不包含范围外批次或SVM历史集。</p>')
    blocks.append('<p>原始文件状态：'+html.escape(json.dumps(summary['manifest_summary']['raw_states'],ensure_ascii=False))+'。规格不支持项未强制转换或计为通过。</p>')
    blocks.extend([f'<h2>候选模型判NG：{len(ordered)}张去重图片</h2><p>默认优先显示名义OK新增拦截；红框是预测，不是人工标签。每张均有无框原图及来源链接，复判后再加入后续训练集。</p>',
                   '<label><input id="only" type="checkbox" onchange="document.querySelectorAll(\'.item\').forEach(x=>x.hidden=this.checked&&x.dataset.added!==\'1\')">仅看名义OK新增拦截</label>',*cards])
    text='<!doctype html><meta charset="utf-8"><title>继续训练筛选报告</title><style>body{max-width:1200px;margin:30px auto;padding:0 20px;font:16px/1.7 Microsoft YaHei;background:#f5f7fa;color:#182b40}table{border-collapse:collapse;width:100%;background:white}td,th{border:1px solid #ccd6e0;padding:8px}details{background:white;padding:12px;margin:10px 0}img{max-width:100%}summary{cursor:pointer}</style>'+''.join(blocks)
    (run/'筛选报告.html').write_text(text,encoding='utf-8')
    return len(ordered)


def best_recall_checkpoint(records):
    return max(records,key=lambda r:(min(c['matched_gt']/c['gt_count'] for c in r['cases']),
                                     sum(c['matched_gt'] for c in r['cases']),-r['epoch']))


def main(run, previous, wait_training_pid=None):
    if wait_training_pid:
        from scoped_v3_followthrough import wait_for_training
        status(run,'waiting_for_existing_training',training_pid=wait_training_pid)
        wait_for_training(wait_training_pid)
        state=json.loads((run/'training/status.json').read_text('utf-8'))
        if state['status'] not in ('completed','focus_qualified'):raise RuntimeError('Training process ended without a completed status')
    else:
        invoke(run,'training',[CODE/'train_resnet101.py','--config',run/'config.json'])
    if (run/'post_training_request.json').exists():
        from scoped_v3_followthrough import finish_scoped
        finish_scoped(run,previous)
        return
    progress=json.loads((run/'monitor/focus_progress.json').read_text('utf-8'))
    selected=progress['selected'] or best_recall_checkpoint(progress['results'])
    strict_gate=bool(progress['selected'])
    status(run,'training_set_evaluation',selected=selected['path'],strict_gate=strict_gate)
    from review_training_predictions import evaluate_training
    evaluate_training(run,selected,strict_gate)
    if not strict_gate:
        status(run,'completed_without_localization',message='500 additional epochs finished; not all focus boxes matched. Exported training-set inference with the best recall checkpoint.',
               selected=selected['path'],epoch=selected['epoch'],cumulative_epoch=selected['cumulative_epoch'],
               report=str(run/'训练集推理报告.html'),progress_report=str(run/'monitor/训练进度.html'))
        return
    out=run/'evaluation'
    write_json(out/'focus_results.json',progress)
    invoke(run,'full_evaluation',[CODE/'evaluate_v3.py','full','--run',run])
    status(run,'svm_evaluation')
    svm_rows,review=evaluate_svm(run,previous)
    status(run,'exporting_review_images')
    count=export_report(run,svm_rows,review)
    selected=progress['selected']
    status(run,'completed',selected=selected['path'],epoch=selected['epoch'],cumulative_epoch=selected['cumulative_epoch'],
           report=str(run/'筛选报告.html'),review_images=count,deployment_changed=False)


if __name__=='__main__':
    parser=argparse.ArgumentParser();parser.add_argument('--run',type=Path,required=True);parser.add_argument('--previous',type=Path,required=True)
    parser.add_argument('--wait-training-pid',type=int)
    args=parser.parse_args();run=args.run.resolve()
    try:main(run,args.previous.resolve(),args.wait_training_pid)
    except Exception as exc:
        status(run,'failed',error=str(exc));traceback.print_exc();raise
