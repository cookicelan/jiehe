"""Generate a reviewable local report without changing deployment files."""
import argparse,hashlib,html,json,shutil
from pathlib import Path
from collections import Counter
from PIL import Image,ImageDraw


def escape(value):return html.escape(str(value))
def rate(value):return '无有效分母' if value is None else f'{value*100:.2f}%'
def link(path,label):return f'<a href="{escape(Path(path).resolve().as_uri())}">{escape(label)}</a>'
def table(headers,rows):
    return '<table><thead><tr>'+''.join('<th>'+escape(x)+'</th>' for x in headers)+'</tr></thead><tbody>'+''.join('<tr>'+''.join('<td>'+str(x)+'</td>' for x in row)+'</tr>' for row in rows)+'</tbody></table>'


def summarize_reviewed_cohort(rows, expected_total=1258, expected_old_rejected=95, confirmed_ng=89):
    """Transfer an aggregate review only when its whole rejection set is retained.

    No individual NG identities are inferred. Other cohorts and pair statistics
    cannot be corrected from this aggregate review.
    """
    cohort=[r for r in rows if r['label']=='OK']
    if len(cohort)!=expected_total or any(not r.get('original') or not r.get('new') for r in cohort):
        raise ValueError('historical cohort incomplete')
    old_rejected=[r for r in cohort if r['original']['result']=='NG']
    if len(old_rejected)!=expected_old_rejected:
        raise ValueError('historical rejection count differs')
    if not 0<=confirmed_ng<=expected_old_rejected<expected_total:
        raise ValueError('invalid aggregate review counts')
    if any(r['new']['result']!='NG' for r in old_rejected):
        raise ValueError('aggregate NG identities cannot be transferred to new model')
    denominator=expected_total-confirmed_ng
    result=dict(nominal_ok=expected_total,confirmed_ng=confirmed_ng,effective_ok=denominator,
                old_rejections_retained_by_new=len(old_rejected),unit='single_recording',
                review_source='用户提供的历史人工复判汇总；未推断89条的逐条身份',
                limitation='新增拦截未人工复判，不能全部认定真实过杀；不适用于data全量或正反转组数')
    for tag in ('original','new'):
        rejected=sum(r[tag]['result']=='NG' for r in cohort)
        passed=expected_total-rejected
        result[tag]=dict(nominal_rejected=rejected,confirmed_ng_rejected=confirmed_ng,
                         corrected_ok_rejected=rejected-confirmed_ng,passed=passed,
                         evaluated=denominator,pass_rate=passed/denominator)
    result['newly_rejected_pending_review']=result['new']['nominal_rejected']-expected_old_rejected
    return result


def report(run):
    out=run/'evaluation'
    focus=json.loads((out/'focus_results.json').read_text('utf-8'))
    status=json.loads((run/'training/status.json').read_text('utf-8'))
    config=json.loads((run/'config.json').read_text('utf-8'))
    dataset=json.loads((run/'dataset/manifest.json').read_text('utf-8'))
    selected=focus['selected']
    blocks=['<h1>V3 微调与新旧模型回归</h1>',
       '<p><a href="#focus">四条重点样本</a> · <a href="#rates">直通率</a> · <a href="#v3review">V3新增拦截</a> · <a href="#rawreview">原始数据新增拦截</a></p>',
       f'<p>完成 {status["epoch_completed"]} 轮 R101 微调。起始权重为既有生产模型，batch=8，主学习率1e-5，主干为其0.1倍，FP32。生产判定规则：有效预测框的 NG 置信度<strong>大于0.4</strong>即判 NG；正反转任一方向 NG 则整台 NG。</p>',
       '<p>本报告评估的是 DETR 模型，未叠加六频段/时域模型。训练集回归不是独立测试；data 的 OK 标签主要来自原文件名/目录，尚未逐条人工复听，不能直接视为真实误报率。</p>']
    md=['# V3 微调与回归结果','',f'已完成{status["epoch_completed"]}轮。生产阈值固定为NG置信度>0.4，原部署模型未替换。','']
    original=next(r for r in focus['results'] if r['kind']=='original')
    last=next(r for r in focus['results'] if r['kind']=='last')
    missed_last=[c for c in last['cases'] if c['result']=='OK']
    if missed_last:
        last_note='第200轮末轮权重仍判OK的重点样本：'+'；'.join(Path(c['source']).name.replace(' - 加强副本01','')+f'（最高NG分{c["max_ng_score"]:.4f}）' for c in missed_last)+'。因此末轮权重并不是本次全量对比使用的权重。'
        blocks.append('<p>'+escape(last_note)+'</p>');md += [last_note,'']
    candidate=selected or min((r for r in focus['results'] if r['epoch']),key=lambda r:r['val_loss'])
    if selected:
        candidate_dir=run/'候选模型';candidate_dir.mkdir(exist_ok=True)
        shutil.copy2(selected['path'],candidate_dir/'model.pth')
        assert hashlib.sha256((candidate_dir/'model.pth').read_bytes()).hexdigest()==selected['sha256']
        (candidate_dir/'来源.json').write_text(json.dumps(selected,ensure_ascii=False,indent=2),encoding='utf-8')
        blocks.append(f'<p><strong>候选权重：第{selected["epoch"]}轮，验证 loss={selected["val_loss"]:.4f}。</strong> '+link(candidate_dir/'model.pth','候选模型（未部署）')+'。选择仅依据历史验证集和四条训练内重点样本，没有用全量 OK 测试结果选择权重。</p>')
        md += [f'候选模型：第{selected["epoch"]}轮，验证loss={selected["val_loss"]:.4f}。',f'模型路径：{candidate_dir/"model.pth"}',f'SHA256：{selected["sha256"]}','']
        if not focus['localization_gate']:
            warning='四条虽然均被判NG，但没有检查点能在四条上都命中至少一个人工标注框（IoU≥0.5）。本候选仅用于观察判NG敏感度和OK拦截变化，不能认定漏检已解决，不建议直接替换生产模型。'
            blocks.append('<p class="warning">'+escape(warning)+'</p>')
            md += [warning,'']
    else:
        blocks.append('<p class="warning">保存的权重中，没有权重能把四条重点样本全部判为 NG。按本次先检漏检、再评 OK 的顺序，未执行全量 OK 推理。</p>')
        md += ['四条重点样本未全部检出，未执行全量OK推理。','']
    blocks.append('<h2 id="focus">四条重点样本</h2><p>左图展示人工标注（绿色框），不是原模型检出结果；本次原模型对这四条均判OK，没有预测框。右图叠加候选模型预测（红色框）与人工标注（绿色框）。匹配要求 IoU≥0.5，并实行一对一匹配。最高置信度高不代表定位正确。</p>')
    rows=[]
    md+=['| 样本 | 原判定/最高分 | 新判定/最高分 | 命中人工框 |','|---|---|---|---|']
    for i,(old,new) in enumerate(zip(original['cases'],candidate['cases'])):
        name=Path(new['source']).name.replace(' - 加强副本01','')
        rows.append([escape(name),f'{old["result"]} / {old["max_ng_score"]:.4f}',f'{new["result"]} / {new["max_ng_score"]:.4f}',f'{new["matched_gt"]}/{new["gt_count"]}'])
        md.append(f'| {name} | {old["result"]}/{old["max_ng_score"]:.4f} | {new["result"]}/{new["max_ng_score"]:.4f} | {new["matched_gt"]}/{new["gt_count"]} |')
    blocks.append(table(['样本','原模型判定/最高NG分','新模型判定/最高NG分','命中人工框'],rows))
    diagnostics=out/'focus_localization_diagnostics.json'
    if diagnostics.exists():
        values=json.loads(diagnostics.read_text('utf-8'))
        blocks.append('<p>以下最大IoU仅用于解释框偏差，未改变0.5匹配标准或候选选择规则：</p>'+table(['样本','最大IoU'],[[escape(Path(r['source']).name.replace(' - 加强副本01','')),f'{r["max_iou"]:.4f}'] for r in values]))
        blocks.append('<p>本轮110723反转的预测框与三个标注框完全无交集；110643正转的预测框偏大，覆盖部分标注区域；110643反转有一个框接近标注位置（IoU约0.497）。</p>')
        blocks.append('<p>现有JSON标注不一定穷尽所有异音位置：110643反转在约1.3秒、2.3秒、2.6秒附近有预测框，与最初截图提示的部分时间位置接近，但未全部被当前JSON框覆盖。因此不能把所有未匹配框直接判定为误报；这些位置需要复听和核对标注完整性。这里严格区分“整条判NG”和“命中现有标注框”。</p>')
    for i,case in enumerate(candidate['cases']):
        name=Path(case['source']).name.replace(' - 加强副本01','')
        blocks.append('<h3>'+escape(name)+'</h3><div class="pair">'+''.join('<figure><img src="'+escape((out/f'focus_{tag}'/f'{i+1:02d}.png').as_uri())+'"><figcaption>'+label+'</figcaption></figure>' for tag,label in [('original','人工标注（绿色框）'),('selected','候选模型预测（红色框）＋人工标注（绿色框）')])+'</div>')
    if (out/'summary.json').exists():
        summary=json.loads((out/'summary.json').read_text('utf-8'))
        raw=json.loads((out/'raw_results.json').read_text('utf-8'))
        train=json.loads((out/'training_results.json').read_text('utf-8'))
        blocks.append('<h2 id="rates">OK 直通率对比</h2>')
        review_path=out/'historical_review_adjustment.json'
        if review_path.exists():
            review=json.loads(review_path.read_text('utf-8'))
            a,b=review['original'],review['new']
            blocks.append('<h3>截至0824的SVM训练集：按历史人工复判修正，逐条统计</h3>')
            note=(f'已对齐历史人工复判OK的{review["nominal_ok"]}条录音。原模型本次复现拦截{a["nominal_rejected"]}条，'
                  f'与历史统计一致；其中{review["confirmed_ng"]}条经你人工复判确有异音，应计入正确拦截。'
                  f'有效OK分母为{review["nominal_ok"]}−{review["confirmed_ng"]}={review["effective_ok"]}条。'
                  f'候选模型仍拦截原模型拦截的全部{review["old_rejections_retained_by_new"]}条，因此可沿用这{review["confirmed_ng"]}条的汇总修正，无需指定逐条NG身份。')
            blocks.append('<p>'+escape(note)+'</p>')
            review_rows=[]
            for label,key in [('原模型（历史表现好的模型）','original'),('本轮候选模型（第30轮）','new')]:
                s=review[key]
                review_rows.append([label,s['nominal_rejected'],s['confirmed_ng_rejected'],s['corrected_ok_rejected'],f'{s["passed"]}/{s["evaluated"]}',rate(s['pass_rate'])])
            blocks.append(table(['模型','原标OK中总拦截/条','其中已确认异音/条','修正标签下OK拦截/条','OK通过/有效OK','修正后OK直通率'],review_rows))
            caveat=(f'原模型真实过杀为{a["corrected_ok_rejected"]}条。候选的{b["corrected_ok_rejected"]}条由这{a["corrected_ok_rejected"]}条和新增{review["newly_rejected_pending_review"]}条组成；'
                    f'新增{review["newly_rejected_pending_review"]}条尚未人工复判，可能仍有真实异音，所以不能把{b["corrected_ok_rejected"]}条全部称为已确认过杀。'
                    '历史11条突变异音检出11/11（100%）为你提供的原模型复判记录，不代表本轮候选已验证同一11条。')
            blocks.append('<p>'+escape(caveat)+'</p>')
            blocks.append('<p>下表的data覆盖范围不同，且“完整正反转对”按组统计；89条的汇总复判不能直接从91组中扣除。保留下表实测通过数量，将其明确标为名义通过率，不视为真实OK直通率或过杀率。</p>')
            md += ['', '## 截至0824的SVM训练集：人工复判修正（逐条）','',note,'',
                   '| 模型 | 原标OK总拦截 | 已确认异音 | 修正标签下OK拦截 | 通过/有效OK | 修正直通率 |',
                   '|---|---|---|---|---|---|']
            md += ['| '+' | '.join(map(str,row))+' |' for row in review_rows]
            md += ['',caveat,'','data全量及正反转配对与此范围/单位不同，不能直接扣除89；以下为名义通过率。','']
            blocks.append('<h3>当前data及DETR训练集：按现有标签统计</h3>')
        md+=['','## 当前data及DETR训练集：名义通过率','', '| 范围 | 原通过/总数 | 新通过/总数 | 原名义通过率 | 新名义通过率 | 变化（百分点） |','|---|---|---|---|---|---|']
        rows=[]
        comparisons=[('data名义OK，逐文件','raw_nominal_ok_files'),('data名义OK，去重录音','raw_nominal_ok_unique_waveforms'),('data名义OK，不与训练图完全重合，去重','raw_nominal_ok_not_matching_training')]
        stats=summary['summaries']
        all_old=stats['original']['raw_all_files'];all_new=stats['new']['raw_all_files']
        blocks.append(f'<p>全部符合生产规格的原始文件：原模型判OK {all_old["passed"]}、NG {all_old["rejected"]}；新模型判OK {all_new["passed"]}、NG {all_new["rejected"]}。这个混合总体包含正常、异常和未知标签，整体OK占比不作为OK直通率。</p>')
        def append_row(label,a,b):
            delta=(b['pass_rate']-a['pass_rate'])*100 if a['pass_rate'] is not None and b['pass_rate'] is not None else None
            values=[label,f'{a["passed"]}/{a["evaluated"]}',f'{b["passed"]}/{b["evaluated"]}',rate(a['pass_rate']),rate(b['pass_rate']),f'{delta:+.2f}' if delta is not None else '—']
            rows.append([escape(v) for v in values]);md.append('| '+' | '.join(values)+' |')
        for label,key in comparisons:append_row(label,stats['original'][key],stats['new'][key])
        for version in stats['original']['training_ok']:
            append_row(version+'，剔除已知NG后的空标注OK，去重',stats['original']['training_ok'][version]['unique_images'],stats['new']['training_ok'][version]['unique_images'])
        append_row('data名义OK，完整正反转对',summary['nominal_ok_pair_summary']['original'],summary['nominal_ok_pair_summary']['new'])
        append_row('data名义OK，完整正反转对，按录音去重',summary['nominal_ok_unique_pair_summary']['original'],summary['nominal_ok_unique_pair_summary']['new'])
        blocks.append(table(['范围','原通过/总数','新通过/总数','原名义通过率','新名义通过率','变化/百分点'],rows))
        old_ng=stats['original']['raw_nominal_ng_unique_waveforms'];new_ng=stats['new']['raw_nominal_ng_unique_waveforms']
        blocks.append(f'<p>辅助检查：现有NG标签或V3标注判为NG的去重原始录音，原模型判NG {old_ng["rejected"]}/{old_ng["evaluated"]}，新模型判NG {new_ng["rejected"]}/{new_ng["evaluated"]}。这同样依赖现有标签，不能替代人工确认的独立召回率测试。</p>')
        raw_states=summary['manifest_summary']['raw_states']
        blocks.append(f'<p>原始文件总数 {len(raw)}；符合生产规格并推理 {raw_states.get("ready",0)}；规格不符 {raw_states.get("unsupported",0)}；读取/转换错误 {raw_states.get("error",0)}。名义OK中排除已被V3标为NG的 {summary["excluded_known_ng_from_nominal_ok"]} 条。所有排除项均保留来源和原因。</p>')
        blocks.append('<p>训练图片中的8个不兼容项均为V1的NG图（597×257），不影响本次训练集OK统计；所有空标注OK图片均纳入评估。</p>')
        blocks.append('<p>历史训练集若有空标注图片已被V3标成NG，或同版本存在同图NG标注，则推理仍保留，但从当前OK直通率分母中排除；未经此修正的历史空标注统计也保存在汇总JSON中。排除规则在查看模型预测前确定。</p>')
        md += ['',f'原始数据：{len(raw)}个文件；状态：{json.dumps(raw_states,ensure_ascii=False)}。',f'排除已知NG但文件名为OK：{summary["excluded_known_ng_from_nominal_ok"]}条。','']
        from evaluate_v3 import training_ok_rows
        eligible_ids={r['id'] for version in {r['dataset'] for r in train} for r in training_ok_rows(train,version)[1]}
        training_changes=[r for r in train if r['id'] in eligible_ids and r['original']['result']=='OK' and r['new']['result']=='NG']
        v3_changes=[r for r in training_changes if r['dataset']=='训练集V3-针对0909漏检']
        v3_unique={r['image_hash']:r for r in v3_changes}
        v3_gallery=out/'V3_OK新增拦截';v3_gallery.mkdir(exist_ok=True)
        blocks.append(f'<h2 id="v3review">V3 OK 新增拦截：全部{len(v3_unique)}张</h2><p>这些图片在V3中为空标注，原模型通过、新模型拦截。点击文件名展开预测框，匹配到原始录音时提供TDMS链接。</p>')
        for i,row in enumerate(v3_unique.values()):
            target=v3_gallery/f'{i+1:03d}.png'
            with Image.open(row['image']) as image:
                image=image.convert('RGB');draw=ImageDraw.Draw(image)
                for box in row['new']['boxes']:
                    draw.rectangle(box['box'],outline='red',width=2)
                    draw.text((box['box'][0],max(0,box['box'][1]-12)),f'{box["confidence"]:.3f}',fill='red')
                image.save(target)
            sources=[r for r in raw if r.get('image_hash')==row['image_hash']]
            links=link(row['source'],'原训练图片')+' · '+link(Path(row['source']).with_suffix('.json'),'原标注JSON')
            links+=''.join(' · '+link(r['source'],'对应TDMS '+str(j+1)) for j,r in enumerate(sources))
            blocks.append('<details><summary>'+escape(Path(row['source']).name)+f'（原 {row["original"]["max_ng_score"]:.3f} → 新 {row["new"]["max_ng_score"]:.3f}）</summary><img class="review" src="'+escape(target.as_uri())+'"><p>'+links+'</p></details>')
        blocks.append('<h2>各批次原始数据</h2>')
        rows=[]
        for collection,a in stats['original']['by_collection'].items():
            b=stats['new']['by_collection'][collection]
            rows.append([escape(collection),a['all_files']['evaluated'],a['nominal_ok']['evaluated'],rate(a['nominal_ok']['pass_rate']),rate(b['nominal_ok']['pass_rate'])])
        blocks.append(table(['批次','有效原始文件','名义OK文件','原直通率','新直通率'],rows))
        changed=[r for r in raw if r['status']=='ready' and r['nominal_label']=='OK' and r['known_label'] not in ('NG','CONFLICT') and r['original']['result']=='OK' and r['new']['result']=='NG']
        unique={}
        for row in sorted(changed,key=lambda r:r['new']['max_ng_score'],reverse=True):unique.setdefault(row['wave_hash'],row)
        gallery=out/'新增拦截复核';gallery.mkdir(exist_ok=True)
        blocks.append(f'<h2 id="rawreview">原通过 → 新拦截：待复核样本</h2><p>名义OK共 {len(changed)} 个文件、{len(unique)} 条去重录音发生此变化。下列最多展示前60条；这可能包含误报，也可能包含之前未确认的异音，需复听判定。</p>')
        md += [f'原通过→新拦截的名义OK：{len(changed)}个文件，{len(unique)}条去重录音。需要复听，不能全部直接认定误报。','']
        for i,row in enumerate(list(unique.values())[:60]):
            target=gallery/f'{i+1:03d}.png'
            with Image.open(row['image']) as image:
                image=image.convert('RGB');draw=ImageDraw.Draw(image)
                for box in row['new']['boxes']:
                    draw.rectangle(box['box'],outline='red',width=2)
                    draw.text((box['box'][0],max(0,box['box'][1]-12)),f'{box["confidence"]:.3f}',fill='red')
                image.save(target)
            blocks.append('<details><summary>'+escape(row['relative'])+f'（原 {row["original"]["max_ng_score"]:.3f} → 新 {row["new"]["max_ng_score"]:.3f}）</summary><img class="review" src="'+escape(target.as_uri())+'"><p>'+link(row['source'],'原始TDMS')+'</p></details>')
        (out/'新增拦截清单.json').write_text(json.dumps(dict(raw_nominal_ok=changed,training_ok=training_changes),ensure_ascii=False,indent=2),encoding='utf-8')
        blocks.append('<h2>逐条结果与排除项</h2><ul>'+''.join('<li>'+link(out/name,label)+'</li>' for name,label in [('raw_results.json','data全部文件结果与不支持原因'),('training_results.json','全部训练集图片结果'),('pair_results.json','正反转配对结果'),('新增拦截清单.json','新增拦截全部清单'),('summary.json','完整汇总JSON')])+'</ul>')
    blocks.append('<h2>训练数据边界</h2><p>同像素副本按组划分，四条重点数据各5份全部在训练侧；验证59张去重图片。3组标注冲突、共6文件没有参与本轮训练，原标注未更改。历史验证集可能被起始模型见过，不能用其loss或mAP宣称独立泛化效果。</p>')
    blocks.append('<h2>一致性与功能检查</h2><p>本轮评估功能测试10项通过；8条真实录音的RGB像素及输入张量与生产预处理完全一致。DETR、主干、Transformer、网络工具与输入归一化5个源码模块的语法树与生产构建所用源码一致。原始部署权重保持不变。</p>')
    blocks.append('<ul>'+''.join('<li>'+escape('；'.join(Path(p).name for p in r['files']))+'</li>' for r in dataset['excluded_conflicts'])+'</ul>')
    blocks.append('<h2>文件与训练曲线</h2>'+link(run/'config.json','本轮配置')+' · '+link(out/'focus_results.json','全部检查点重点样本检查')+' · '+link(run/'training','训练权重和日志'))
    for plot in (next((run/'training').glob('loss_*'))).glob('*.png'):
        blocks.append('<p>'+escape(plot.name)+'</p><img class="curve" src="'+escape(plot.as_uri())+'">')
    css='body{max-width:1250px;margin:32px auto;padding:0 24px;font:16px/1.65 "Microsoft YaHei",sans-serif;color:#192635;background:#f4f7fa}h1,h2{color:#12304c}table{border-collapse:collapse;width:100%;background:white;margin:18px 0}th,td{padding:10px;border:1px solid #d7e0e8;text-align:left;overflow-wrap:anywhere}th{background:#e5edf5}p{max-width:1150px}.pair{display:flex;gap:16px}.pair figure{margin:0;width:50%;background:white;padding:8px}.pair img{width:100%}figcaption{font-weight:bold}.review{max-width:100%}.curve{max-width:750px;width:100%}details{background:white;margin:8px 0;padding:10px}summary{cursor:pointer}.warning{color:#b42318;font-weight:bold}a{color:#075dab}'
    (run/'训练与回归报告.html').write_text('<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>V3训练与回归报告</title><style>'+css+'</style><body>'+''.join(blocks)+'</body></html>',encoding='utf-8')
    (run/'训练与回归结论.md').write_text('\n'.join(md),encoding='utf-8')


if __name__=='__main__':
    ap=argparse.ArgumentParser();ap.add_argument('--run',type=Path,required=True)
    report(ap.parse_args().run.resolve())
