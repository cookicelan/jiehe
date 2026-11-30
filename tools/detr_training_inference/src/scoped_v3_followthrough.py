"""Post-training exact-box verification and user-selected inference scope."""
import ctypes
import json
import re
import time
from collections import Counter
from datetime import date
from pathlib import Path

from evaluate_v3 import Predictor, matching, sha, write_json
from monitor_v3_focus import qualifies


def recording_date(row):
    # Dated acquisition folders define the requested batches. Undated folders
    # may contain copied recordings: use an explicit recording timestamp there.
    match=re.search(r'(20\d{2})[-_](\d{1,2})[-_](\d{1,2})',row['collection'])
    if match:return date(*map(int,match.groups()))
    match=re.search(r'(20\d{2})(\d{2})(\d{2})_\d{6}',Path(row['source']).name)
    return date(*map(int,match.groups())) if match else None


def scope_manifest(manifest,start,end):
    result=dict(manifest)
    result['raw']=[r for r in manifest['raw'] if (d:=recording_date(r)) is not None and start<=d<=end]
    result['annotations']=[r for r in manifest['annotations'] if r['dataset']=='训练集V3-针对0909漏检']
    result['summary']=dict(raw_total=len(result['raw']),raw_states=dict(Counter(r['status'] for r in result['raw'])),
                           training_total=len(result['annotations']),training_states=dict(Counter(r['status'] for r in result['annotations'])))
    result['requested_scope']=dict(start=start.isoformat(),end=end.isoformat(),dataset='训练集V3-针对0909漏检',
                                   collections=dict(Counter(r['collection'] for r in result['raw'])))
    return result


def wait_for_training(pid):
    kernel=ctypes.WinDLL('kernel32',use_last_error=True)
    kernel.OpenProcess.argtypes=[ctypes.c_uint,ctypes.c_int,ctypes.c_uint];kernel.OpenProcess.restype=ctypes.c_void_p
    kernel.GetExitCodeProcess.argtypes=[ctypes.c_void_p,ctypes.POINTER(ctypes.c_ulong)]
    kernel.CloseHandle.argtypes=[ctypes.c_void_p]
    handle=kernel.OpenProcess(0x1000,False,pid)
    if not handle:return
    try:
        while True:
            code=ctypes.c_ulong()
            if not kernel.GetExitCodeProcess(handle,ctypes.byref(code)):raise ctypes.WinError(ctypes.get_last_error())
            if code.value!=259:
                if code.value!=0:raise RuntimeError(f'Training exited with {code.value}')
                return
            time.sleep(10)
    finally:kernel.CloseHandle(handle)


def exact_focus(run):
    progress=json.loads((run/'monitor/focus_progress.json').read_text('utf-8'))
    manifest=json.loads((run/'evaluation/manifest.json').read_text('utf-8'))
    annotation={r['image_hash']:r for r in manifest['annotations'] if r['status']=='ready' and r['dataset']=='训练集V3-针对0909漏检'}
    predictor=Predictor();results=[]
    for old in progress['results']:
        predictor.load(old['path'])
        predictions=predictor.predict([c['image'] for c in old['cases']])
        cases=[]
        for c,pred in zip(old['cases'],predictions):
            gt=annotation[c['image_hash']]['boxes']
            cases.append(dict(source=c['source'],image=c['image'],image_hash=c['image_hash'],ground_truth=gt,**pred,**matching(pred['boxes'],gt)))
        results.append(dict(old,cases=cases,all_ng=all(c['result']=='NG' for c in cases),all_localized=qualifies(cases)))
    selected=next((r for r in results if r['all_localized']),None)
    payload=dict(progress,results=results,selected=selected,production_gate=bool(selected),localization_gate=bool(selected),
                 selection_rule='All original floating-point JSON ground-truth boxes matched one-to-one at IoU>=0.5 and confidence>0.4.')
    write_json(run/'evaluation/focus_exact_results.json',payload)
    del predictor
    import torch
    torch.cuda.empty_cache()
    return payload


def finish_scoped(run,previous):
    from run_v3_continuation import status,invoke,export_report,best_recall_checkpoint
    from review_training_predictions import evaluate_training
    request=json.loads((run/'post_training_request.json').read_text('utf-8'))
    path=run/'evaluation/manifest.json'
    manifest=json.loads(path.read_text('utf-8'))
    if not (run/'evaluation/manifest_before_scope.json').exists():write_json(run/'evaluation/manifest_before_scope.json',manifest)
    scoped=scope_manifest(manifest,date.fromisoformat(request['date_from']),date.fromisoformat(request['date_to']))
    write_json(path,scoped)
    while True:
        status(run,'verifying_original_json_boxes')
        exact=exact_focus(run)
        training=json.loads((run/'training/status.json').read_text('utf-8'))
        if exact['selected'] or training['epoch_completed']>=500:break
        config=json.loads((run/'config.json').read_text('utf-8'))
        epoch=training['epoch_completed']
        checkpoint=next((run/'training').glob(f'ep{epoch:03d}-*.pth'))
        config.update(model_path=str(checkpoint),Init_Epoch=epoch,previous_loss_history=str(max((run/'training').glob('loss_*'),key=lambda p:p.stat().st_mtime)))
        config['focus_monitor'].update(previous_progress=str(run/'evaluation/focus_exact_results.json'),exact_annotations=str(path))
        write_json(run/'config.json',config)
        invoke(run,f'training_resume_{epoch:03d}',[Path(__file__).parent/'train_resnet101.py','--config',run/'config.json'])
    selected=exact['selected'] or best_recall_checkpoint(exact['results'])
    gate=bool(exact['selected'])
    status(run,'v3_training_set_evaluation',selected=selected['path'],strict_gate=gate)
    evaluate_training(run,selected,gate)
    if not gate:
        status(run,'completed_without_localization',selected=selected['path'],epoch=selected['epoch'],
               report=str(run/'训练集推理报告.html'),message='Reached 500 epochs without all 17 original JSON boxes matched; V3 best-recall review exported; dated data inference not triggered.')
        return
    write_json(run/'evaluation/focus_results.json',exact)
    invoke(run,'scoped_data_evaluation',[Path(__file__).parent/'evaluate_v3.py','full','--run',run])
    status(run,'exporting_scoped_review_images')
    count=export_report(run,[],None)
    status(run,'completed',selected=selected['path'],epoch=selected['epoch'],cumulative_epoch=selected['cumulative_epoch'],
           report=str(run/'筛选报告.html'),training_report=str(run/'训练集推理报告.html'),review_images=count,
           requested_scope=scoped['requested_scope'],deployment_changed=False)
