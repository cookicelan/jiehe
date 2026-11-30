"""Create an isolated, hash-grouped speed-test dataset; never alter V3."""
import argparse, hashlib, json, math, random, re, shutil
from pathlib import Path
from collections import Counter
from PIL import Image
import numpy as np

FOCUS = ['OK_01060732001_600_A75_20260909_110723_反转',
         'OK_OK0604-28_反转_20260604_112408',
         'OK_01060732001_600_A75_20260909_110643_反转',
         'OK_01060732001_600_A75_20260909_110643_正转']

def prepare(source, destination, seed=20260922):
    destination.mkdir(parents=True,exist_ok=True)
    if (destination/'manifest.json').exists():raise FileExistsError('Dataset already prepared')
    images=destination/'images';images.mkdir(exist_ok=True)
    groups={};clip_count=0
    for p in sorted(source.glob('*.png')):
        with Image.open(p) as image:
            image=image.convert('RGB');width,height=image.size
            h=hashlib.sha256(image.tobytes()).hexdigest()
        obj=json.loads(p.with_suffix('.json').read_text('utf-8-sig'))
        if obj['imagePath']!=p.name:raise ValueError('imagePath mismatch '+p.name)
        if (obj['imageWidth'],obj['imageHeight'])!=(width,height):raise ValueError('Image size mismatch')
        boxes=[]
        for shape in obj['shapes']:
            if shape['label']!='NG':raise ValueError('Unknown class '+shape['label'])
            pts=np.asarray(shape['points'],dtype=float)
            left,top=pts.min(axis=0);right,bottom=pts.max(axis=0)
            raw=(math.floor(left),math.floor(top),math.ceil(right),math.ceil(bottom))
            box=(max(0,raw[0]),max(0,raw[1]),min(width,raw[2]),min(height,raw[3]),0)
            clip_count+=int(tuple(box[:4])!=raw)
            if box[2]-box[0]<=1 or box[3]-box[1]<=1:raise ValueError('Degenerate annotation '+p.name)
            boxes.append(box)
        boxes.sort()
        row=groups.setdefault(h,dict(hash=h,files=[],boxes=boxes,focus=False))
        if row['boxes']!=boxes:row['annotation_conflict']=True
        row['files'].append(str(p.resolve()))
        row['focus']|=any(p.stem==f or p.stem.startswith(f+' - ') for f in FOCUS)
    excluded=[r for r in groups.values() if r.get('annotation_conflict')]
    rows=sorted((r for r in groups.values() if not r.get('annotation_conflict')),key=lambda r:r['hash'])
    # Group recognized forward/reverse recordings as well as identical pixels.
    parent=list(range(len(rows)))
    def find(i):
        while parent[i]!=i:parent[i]=parent[parent[i]];i=parent[i]
        return i
    captures={}
    for i,r in enumerate(rows):
        for name in r['files']:
            m=re.search(r'(.+_\d{8}_\d{6})_(?:正转|反转)',Path(name).stem)
            if m:
                key=m.group(1)
                if key in captures:parent[find(i)]=find(captures[key])
                else:captures[key]=i
    families={}
    for i,r in enumerate(rows):families.setdefault(find(i),[]).append(i)
    eligible=[ids for ids in families.values() if not any(rows[i]['focus'] for i in ids)]
    # Stratify on presence of boxes; validation retains one image per hash.
    rng=random.Random(seed);val=set()
    for ng in [False,True]:
        pool=[ids for ids in eligible if any(bool(rows[i]['boxes']) for i in ids)==ng]
        rng.shuffle(pool)
        target=round(sum(len(ids) for ids in pool)*.2)
        for ids in pool:
            if target<=0:break
            val.update(ids);target-=len(ids)
    train_lines=[];val_lines=[];focus_lines=[]
    for i,r in enumerate(rows):
        target=images/f'{i:04d}.png';shutil.copy2(r['files'][0],target)
        line=str(target.resolve()).replace('\\','/')+''.join(' '+','.join(map(str,b)) for b in r['boxes'])+'\n'
        r.update(image=str(target.resolve()),split='val' if i in val else 'train',multiplicity=len(r['files']))
        if i in val:val_lines.append(line)
        else:train_lines.extend([line]*len(r['files']))
        if r['focus']:focus_lines.append(line)
    (destination/'train.txt').write_text(''.join(train_lines),encoding='utf-8')
    (destination/'val.txt').write_text(''.join(val_lines),encoding='utf-8')
    (destination/'focus.txt').write_text(''.join(focus_lines),encoding='utf-8')
    summary=dict(source_files=sum(len(r['files']) for r in groups.values()),eligible_files=sum(r['multiplicity'] for r in rows),unique_images=len(rows),
        excluded_conflict_groups=len(excluded),excluded_conflict_files=sum(len(r['files']) for r in excluded),
        train_entries=len(train_lines),train_unique=sum(r['split']=='train' for r in rows),
        val_unique=len(val_lines),val_ng=sum(bool(r['boxes']) for r in rows if r['split']=='val'),
        val_empty_annotation=sum(not r['boxes'] for r in rows if r['split']=='val'),
        focus_unique=len(focus_lines),focus_train_entries=sum(r['multiplicity'] for r in rows if r['focus']),
        clipped_boxes=clip_count,seed=seed,
        scope='Speed-test split only; existing deployed model may have trained on these historical images. Not an independent model-quality holdout.')
    (destination/'manifest.json').write_text(json.dumps(dict(summary=summary,images=rows,excluded_conflicts=excluded),ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps(summary,ensure_ascii=False,indent=2))
    return summary

if __name__=='__main__':
    ap=argparse.ArgumentParser();ap.add_argument('source',type=Path);ap.add_argument('destination',type=Path)
    a=ap.parse_args();prepare(a.source,a.destination)
