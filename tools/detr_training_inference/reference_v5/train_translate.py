# 历史 V5 实验原稿，仅供追溯。含原项目路径及固定样本数，不能直接作为通用入口运行。
"""Double the training split with mild color variants, then train the frozen-backbone DETR."""
from collections import defaultdict
from pathlib import Path
import hashlib
from collections import Counter
import json
import math
import random
import sys
import time

out = Path(__file__).resolve().parent
root = out.parents[1]
prior = root/'outputs/20261125_DETR_V5_R101_续训与1124回放'
sys.path.insert(0, str(root/'train/detr训练源码'))
import numpy as np
import torch
from PIL import Image, ImageEnhance
from nets.detr import DETR
from nets.detr_training import build_loss
from nets.ops import NestedTensor

EPOCHS = 500
MIN_EPOCHS = 80
PASS_PATIENCE = 50
LOSS_PATIENCE = 40
LOSS_DELTA = .003
SIZE = (599,256)
THRESHOLD = np.float32(.4)
SEED = 20261125
BATCH = 16
INITIAL_LR = 1e-5
FINAL_LR = 1e-6
VARIANTS = 4
BLUE = (0, 0, 128)


def load(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def save(path, data):
    work=path.with_suffix(path.suffix+'.tmp')
    work.write_text(json.dumps(data,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
    work.replace(path)


def weights_save(model, path):
    temp=path.with_suffix('.tmp')
    torch.save(model.state_dict(),temp)
    temp.replace(path)


def status(phase, **kwargs):
    save(out/'training_status.json',dict(status=phase,epochs_total=EPOCHS, **kwargs))


def normalized(img):
    x=np.array(img.convert('RGB'),dtype=np.float32)/np.float32(255.)
    x=(x-np.array([.485,.456,.406],np.float32))/np.array([.229,.224,.225],np.float32)
    return torch.from_numpy(x.transpose(2,0,1).copy())


def shifted_box(box, dx, dy, width, height):
    x1,y1,x2,y2,k=box
    return [max(0,x1+dx),max(0,y1+dy),min(width,x2+dx),min(height,y2+dy),k]


def valid_offsets(width,height,boxes):
    quadrants=[[(u,0) for u in range(1,width//10+1)], [(-u,0) for u in range(1,width//10+1)],
               [(0,u) for u in range(1,height//10+1)], [(0,-u) for u in range(1,height//10+1)]]
    def valid(offset):
        for box in boxes:
            x1,y1,x2,y2,_=shifted_box(box,*offset,width,height)
            if x2-x1<2 or y2-y1<2 or (x2-x1)*(y2-y1)<.6*(box[2]-box[0])*(box[3]-box[1]):
                return False
        return True
    return [[o for o in q if valid(o)] for q in quadrants]


def prepare():
    manifest=load(prior/'dataset/manifest.json')
    config=load(prior/'config.json')
    live=Path(manifest['source'])
    names={}
    for file, before, after in (('20261125_V5新增60张重命名清单.json','旧图片名','新图片名'),
        ('20261125_V5历史时频图重命名清单.json','旧文件','新文件')):
        names.update((row[before],row[after]) for row in load(root/'outputs'/file)['记录'])
    expected={names.get(Path(row['source']).name,Path(row['source']).name) for row in manifest['rows']}
    assert {p.name for p in live.glob('*.png')}==expected
    assert {p.with_suffix('.png').name for p in live.glob('*.json')}==expected
    current=[]
    for row in manifest['rows']:
        previous=Path(row['source']).name
        png=live/names.get(previous,previous); label=png.with_suffix('.json')
        with Image.open(png) as im:
            pixel=hashlib.sha256(im.convert('RGB').tobytes()).hexdigest()
            width,height=im.size
        assert pixel==row['pixels_sha256'],png
        annotation=load(label)
        assert annotation['imagePath']==png.name and annotation['imageWidth']==width and annotation['imageHeight']==height,label
        boxes=[]
        for shape in annotation['shapes']:
            assert shape['label']=='NG' and shape['shape_type']=='rectangle',label
            xs,ys=zip(*shape['points']); x1,y1=max(0,math.floor(min(xs))),max(0,math.floor(min(ys)))
            x2,y2=min(width,math.ceil(max(xs))),min(height,math.ceil(max(ys)))
            if x2-x1<=1 or y2-y1<=1: raise ValueError((label,shape,'标注框小于2像素'))
            boxes.append([x1,y1,x2,y2,0])
        current.append(dict(row,source=str(png),image=str(png),annotation=str(label),boxes=boxes,
            previous_filename=previous,label_source='当前V5同名JSON',annotation_changed=boxes!=row['boxes']))
    assert len(current)==len({r['pixels_sha256'] for r in current})==345
    manifest=dict(manifest,rows=current,excluded=[],removed_unlabeled=len(manifest['excluded']),
        annotation_changes=sum(r['annotation_changed'] for r in current))
    rng=random.Random(SEED)
    augment_dir=out/'dataset'/'训练副本'
    augment_dir.mkdir(parents=True,exist_ok=True)
    train_items=[]; validation=[]; per_direction=Counter()
    force={r['group'] for r in current if r['cohort']=='OK'}
    assert len(force)==17
    assert sum(r['group'] in force for r in current)==34
    for row in current:
        source=Path(row['source'])
        if row['group'] in force:
            row['split']='train'
            assert not row['boxes']
        if row['split']=='val':
            validation.append(row)
            continue
        label=load(Path(row['annotation']))
        width,height=label['imageWidth'],label['imageHeight']
        groups=valid_offsets(width,height,row['boxes'])
        fallback=[p for g in groups for p in g]
        if not fallback:raise ValueError(f'找不到可保留全部标注框的非零位移：{source}')
        train_items.append(dict(image=str(source),boxes=row['boxes'],source=str(source),augmented=False,dx=0,dy=0,variant=0))
        with Image.open(source) as im: pixels=im.convert('RGB')
        for n, candidates in enumerate(groups,1):
            dx,dy=rng.choice(candidates or fallback)
            assert bool(dx)^bool(dy)
            assert abs(dx)<=width//10 and abs(dy)<=height//10
            gain=round(1+rng.choice([-1,1])*rng.uniform(.025,.055),6)
            contrast=round(1+rng.choice([-1,1])*rng.uniform(.015,.035),6)
            target=augment_dir/f'{source.stem} - 平移{n:02d}.png'
            aug=ImageEnhance.Contrast(ImageEnhance.Brightness(pixels).enhance(gain)).enhance(contrast)
            canvas=Image.new('RGB',pixels.size,BLUE);canvas.paste(aug,(dx,dy));canvas.save(target)
            shifted=[shifted_box(b,dx,dy,width,height) for b in row['boxes']]
            shapes=[dict(p,points=[[min(width,max(0,min(width,max(0,x))+dx)),min(height,max(0,min(height,max(0,y))+dy))] for x,y in p['points']]) for p in label['shapes']]
            save(target.with_suffix('.json'),dict(label,imagePath=target.name,imageData=None,shapes=shapes))
            train_items.append(dict(image=str(target),boxes=shifted,source=str(source),augmented=True,variant=n,dx=dx,dy=dy,
                brightness=gain,contrast=contrast))
            per_direction['右' if dx>0 else '左' if dx<0 else '下' if dy>0 else '上']+=1
    train_originals=len(train_items)//(VARIANTS+1)
    assert train_originals==285 and len(train_items)==1425 and len(validation)==60
    assert len([r for r in current if r['group'] in force and r['split']=='train'])==34
    assert not force.intersection(r['group'] for r in validation)
    save(out/'dataset/manifest.json',dict(manifest,train_entries=train_originals*2,training_views=train_items,
        augmented_candidates=train_originals*VARIANTS, forced_training_ok_groups=sorted(force),augmented_directions=dict(per_direction),
        augmentation='每张训练原图预生成 4 个随机轴向平移候选，每轮随机抽 1 个和原图训练。位移至多 1/10，蓝色补边，NG 框同步平移裁剪，保留至少 60% 框面积。另沿用轻度亮度、对比度调整。'))
    save(out/'config.json',dict(model_path=config['model_path'],epochs=EPOCHS,batch_size=BATCH,backbone='resnet101',
        backbone_frozen=True,train_shape_wh=list(SIZE),learning_rate=INITIAL_LR,min_lr=FINAL_LR,
        dtype='bfloat16 forward, float32 criterion and evaluation',seed=SEED, threshold=.4,
        translation=dict(variants=VARIANTS,max_fraction=.1,fill_rgb=BLUE,minimum_box_area_retained=.6),
        early_stopping=dict(minimum_epochs=MIN_EPOCHS,score_patience=PASS_PATIENCE,val_loss_patience=LOSS_PATIENCE,min_val_loss_improvement=LOSS_DELTA)))
    return train_items, validation, manifest, config


def backbone_cache(model, items, train, offload=False):
    features=[]; targets=[]
    with torch.no_grad():
        for offset in range(0,len(items),BATCH):
            group=items[offset:offset+BATCH]; pixels=[]
            for row in group:
                with Image.open(row['image']) as source:
                    img=source.convert('RGB')
                    if train and img.size!=SIZE: img=img.resize(SIZE,Image.Resampling.BICUBIC)
                    pixels.append(normalized(img))
                    if train:
                        coords=np.asarray([b[:4] for b in row['boxes']],dtype=np.float32).reshape(-1,4)
                        if len(coords):
                            coords/=np.array([source.width,source.height,source.width,source.height],np.float32)
                            coords=np.concatenate(((coords[:,:2]+coords[:,2:])/2,coords[:,2:]-coords[:,:2]),axis=1)
                        targets.append(dict(boxes=torch.as_tensor(coords,device='cuda'),labels=torch.zeros(len(coords),dtype=torch.long,device='cuda')))
            x=torch.stack(pixels).cuda()
            mask=torch.zeros_like(x[:,0],dtype=torch.bool)
            layers, positions=model.backbone(NestedTensor(x,mask))
            feat,mask=layers[-1].decompose()
            if offload:
                features.append((feat.to('cpu',dtype=torch.bfloat16),mask.cpu(),positions[-1].to('cpu',dtype=torch.bfloat16)))
            else:
                features.append((feat,mask,positions[-1]))
    return tuple(torch.cat([f[i] for f in features]) for i in range(3)),targets


def forward(model, cached):
    features,mask,pos=cached
    hidden=model.transformer(model.input_proj(features),mask,model.query_embed.weight,pos)[0][-1]
    return dict(pred_logits=model.class_embed(hidden),pred_boxes=model.bbox_embed(hidden).sigmoid())


def score(model, cached):
    chunks=[]
    for start in range(0,len(cached[0]),BATCH):
        batch=tuple(x[start:start+BATCH] for x in cached)
        chunks.append(forward(model,batch)['pred_logits'].softmax(-1)[...,0].amax(1).cpu().numpy())
    return np.concatenate(chunks)


def site_matrix(scores, groups):
    outcomes=defaultdict(lambda:{'total':0,'OK':0,'NG':0})
    for label,ids in groups:
        group=outcomes[label]
        group['total']+=1
        group['NG' if max(scores[i] for i in ids)>THRESHOLD else 'OK']+=1
    return dict(outcomes)


def rank(row):
    # Meet the field NG floor and preserve historical detection before optimizing pass rate.
    historical=row['historical']; site=row['site']
    ng=site['首轮NG']['NG']/site['首轮NG']['total']
    validation_ng=historical['NG_detect']/historical['NG_total']
    ok=(site['OK']['OK']+site['现场余下未逐组复判']['OK']+site['单次卡顿']['OK'])/122
    return (ng>=.95 and validation_ng>=.95, ok>=.90 and ng>=.95 and validation_ng>=.95,
            ok if ng>=.95 and validation_ng>=.95 else ng, validation_ng, ok,
            historical['OK_pass'], -row['epoch'])


def run():
    started=time.monotonic()
    status('preparing')
    torch.set_num_threads(4)
    torch.manual_seed(SEED)
    torch.backends.cuda.matmul.allow_tf32=False
    torch.backends.cudnn.allow_tf32=False
    torch.backends.mha.set_fastpath_enabled(False)
    assert torch.cuda.is_available() and torch.cuda.is_bf16_supported()
    train,validation,manifest,config=prepare()
    replay=load(prior/'1124_replay_input.json')['images']
    current={r['previous_filename']:r for r in manifest['rows'] if r['cohort']!='历史' and r['split']=='train'}
    for item in replay:
        r=current.get(Path(item['image']).name)
        item['in_training']=r is not None; item['training_label']=('NG' if r['boxes'] else 'OK') if r else ''
    save(out/'1124_replay_input.json',dict(images=replay))
    groups=defaultdict(list)
    for i,r in enumerate(replay):groups[(r['label'],r['station'],r['name'])].append(i)
    grouped=[(k[0],ids) for k,ids in groups.items() if len(ids)==2]
    assert len(grouped)==129
    model=DETR('resnet101','sine',256,1,100,pretrained=False).cuda().eval()
    initial=Path(config['model_path'])
    assert hashlib.sha256(initial.read_bytes()).hexdigest()==manifest['start_weights_sha256']
    model.load_state_dict(torch.load(initial,map_location='cpu',weights_only=True),strict=True)
    model.backbone.requires_grad_(False)
    original_indices=torch.arange(0,len(train),VARIANTS+1)
    train_entries=original_indices.numel()*2
    status('caching_features',training_entries=train_entries,training_candidates=len(train))
    train_cache,targets=backbone_cache(model,train,True,offload=True)
    # Field and historical images have different dimensions; preserve the exact input canvas for evaluation.
    with Image.open(replay[0]['image']) as reference: replay_size=reference.size
    assert replay_size==SIZE
    replay_cache,_=backbone_cache(model,replay,False)
    val_loss_cache,val_targets=backbone_cache(model,validation,True)
    old_caches={}
    by_size=defaultdict(list)
    for i,row in enumerate(validation):
        with Image.open(row['source']) as im: by_size[im.size].append(i)
    for dims,ids in by_size.items():
        old_caches[dims]=(ids,backbone_cache(model,[dict(image=validation[i]['source']) for i in ids],False)[0])
    with torch.no_grad():
        with Image.open(replay[0]['image']) as img: px=normalized(img).cuda()[None]
        expected=model(px)
        actual=forward(model,tuple(x[:1] for x in replay_cache))
        for key in expected:
            torch.testing.assert_close(expected[key],actual[key],rtol=2e-3,atol=2e-3)
    print(f'Features ready. {train_entries} training entries/epoch. GPU {torch.cuda.memory_allocated()/2**30:.2f} GiB',flush=True)
    criterion=build_loss(1).cuda()
    params=[p for p in model.parameters() if p.requires_grad]
    optimizer=torch.optim.AdamW(params,lr=INITIAL_LR,betas=(.9,.999),weight_decay=1e-4,fused=True)
    report=[]; best=None
    last_metric_gain=0; last_val_gain=0; val_loss_min=math.inf; stop_reason="达到 500 轮上限"
    folder=out/'training';folder.mkdir(exist_ok=True)
    bestfile=folder/'best_criteria.pth'
    gt=np.array([bool(r['boxes']) for r in validation])
    generator=torch.Generator().manual_seed(SEED)
    for epoch in range(1,EPOCHS+1):
        model.train(); model.backbone.eval()
        elapsed=time.monotonic()
        lr=FINAL_LR+(INITIAL_LR-FINAL_LR)*(.5+.5*math.cos(math.pi*(epoch-1)/(EPOCHS-1)))
        optimizer.param_groups[0]['lr']=lr
        loss_total=0.; nsteps=0
        variants=original_indices+torch.randint(1,VARIANTS+1,original_indices.shape,generator=generator)
        indices=torch.cat((original_indices,variants))
        assert indices.numel()==train_entries
        for batch in indices[torch.randperm(train_entries,generator=generator)].split(BATCH):
            ids=batch.tolist()
            optimizer.zero_grad(set_to_none=True)
            with torch.autocast('cuda',dtype=torch.bfloat16):
                pred=forward(model,tuple(c[batch].cuda() for c in train_cache))
            loss_map=criterion({k:v.float() for k,v in pred.items()},[targets[i] for i in ids])
            loss=sum(loss_map[k]*v for k,v in criterion.weight_dict.items() if k in loss_map)
            assert torch.isfinite(loss).item(),(epoch,nsteps,loss)
            loss.backward()
            torch.nn.utils.clip_grad_norm_(params,.1)
            optimizer.step()
            loss_total+=loss.item();nsteps+=1
        model.eval()
        with torch.no_grad():
            old=np.empty(len(validation),dtype=np.float32)
            for ids,cache in old_caches.values():old[ids]=score(model,cache)
            field=score(model,replay_cache)
            val_total=0.
            for start in range(0,len(validation),BATCH):
                batch=tuple(c[start:start+BATCH] for c in val_loss_cache)
                truth=val_targets[start:start+BATCH]
                pred=forward(model,batch)
                loss_map=criterion(pred,truth)
                val_total+=sum(loss_map[k]*v for k,v in criterion.weight_dict.items() if k in loss_map).item()*len(truth)
            val_loss=val_total/len(validation)
            assert math.isfinite(val_loss)
        positives=old>THRESHOLD
        row=dict(epoch=epoch,train_loss=loss_total/nsteps,val_loss=val_loss,lr=lr,epoch_seconds=time.monotonic()-elapsed,
                 historical=dict(OK_pass=int((~gt&~positives).sum()),OK_total=int((~gt).sum()),
                                 NG_detect=int((gt&positives).sum()),NG_total=int(gt.sum())),site=site_matrix(field,grouped))
        if best is None or rank(row)>rank(best):
            weights_save(model,bestfile)
            best=row
            last_metric_gain=epoch
        if val_loss < val_loss_min - LOSS_DELTA:
            val_loss_min=val_loss; last_val_gain=epoch
        report.append(row)
        measured=time.monotonic()-started
        save(out/'epoch_metrics.json',dict(threshold=float(THRESHOLD),results=report,best=best))
        status('training',epoch_completed=epoch,elapsed_seconds=measured,epoch_seconds=row['epoch_seconds'],latest=row,best=best,
            last_metric_gain=last_metric_gain,last_val_gain=last_val_gain)
        print(json.dumps(row,ensure_ascii=False),flush=True)
        if epoch>=MIN_EPOCHS and epoch-last_metric_gain>=PASS_PATIENCE and epoch-last_val_gain>=LOSS_PATIENCE:
            stop_reason=f'回放最佳连续 {epoch-last_metric_gain} 轮未提高，Val Loss 连续 {epoch-last_val_gain} 轮未累计改善 {LOSS_DELTA}'
            break
    weights_save(model,folder/'last_epoch.pth')
    result=dict(epoch=best['epoch'],weights=str(bestfile),**best['historical'],
        balanced_accuracy=(best['historical']['OK_pass']/best['historical']['OK_total']+best['historical']['NG_detect']/best['historical']['NG_total'])/2)
    save(out/'checkpoint_selection.json',dict(threshold=.4,selected=result,best=best,completed_epochs=epoch,stop_reason=stop_reason,
        policy='逐轮比较，优先保住11月24日和历史验证的NG检出率95%，再按6组卡顿计入OK的直通率选优；同分用历史OK直通、较早轮次决胜。',results=[result]))
    status('trained',epoch_completed=epoch,elapsed_seconds=time.monotonic()-started,best=best,latest=report[-1],stop_reason=stop_reason,last_metric_gain=last_metric_gain,last_val_gain=last_val_gain)


if __name__=='__main__':
    try:
        run()
    except Exception as error:
        status('failed', error=repr(error))
        raise
