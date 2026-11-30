"""Run isolated R101 timing trials, preserving all original checkpoints."""
import argparse,hashlib,importlib.metadata,json,os,subprocess,sys,time
from pathlib import Path
import psutil

def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()

def main():
    ap=argparse.ArgumentParser()
    ap.add_argument('--output',required=True,type=Path)
    ap.add_argument('--weights',required=True,type=Path)
    ap.add_argument('--dataset',required=True,type=Path)
    ap.add_argument('--epochs',type=int,default=6)
    ap.add_argument('--extra-batch',type=int,default=16)
    args=ap.parse_args();out=args.output.resolve();out.mkdir(parents=True,exist_ok=True)
    code=Path(__file__).resolve().parent;data=args.dataset.resolve();weights=args.weights.resolve()
    package_names=['torch','torchvision','numpy','scipy','Pillow','opencv-python','matplotlib','tensorboard','pycocotools','psutil']
    environment={'python':sys.version,'executable':sys.executable,'packages':{n:importlib.metadata.version(n) for n in package_names},
      'weights':str(weights),'weights_sha256':sha(weights),'train_sha256':sha(data/'train.txt'),'val_sha256':sha(data/'val.txt'),
      'source_sha256':{str(p.relative_to(code)):sha(p) for p in list(code.glob('*.py'))+list((code/'utils').glob('*.py'))+list((code/'nets').glob('*.py'))}}
    (out/'environment.json').write_text(json.dumps(environment,ensure_ascii=False,indent=2),encoding='utf-8')
    configs=[('batch8_workers_off',8,False),('batch8_workers_on',8,True)]
    if args.extra_batch:configs.append((f'batch{args.extra_batch}_workers_on',args.extra_batch,True))
    statuses=[]
    for name,batch,persistent in configs:
        dest=out/name
        if dest.exists():raise FileExistsError('Refusing to overwrite existing experiment '+str(dest))
        dest.mkdir()
        config={'classes_path':str(code/'model_data/classes_binary.txt'),'model_path':str(weights),'input_shape':[257,599],
          'backbone':'resnet101','pretrained':False,'Init_Epoch':0,'Freeze_Epoch':0,'UnFreeze_Epoch':200,
          'Freeze_Train':True,'Freeze_batch_size':batch,'Unfreeze_batch_size':batch,'Init_lr':1e-5,'Min_lr':1e-7,
          'save_period':1,'save_dir':str(dest),'eval_flag':True,'eval_period':1,'num_workers':4,
          'train_annotation_path':str(data/'train.txt'),'val_annotation_path':str(data/'val.txt'),
          'fp16':False,'seed':20260922,'run_status_path':str(dest/'status.json'),'persistent_workers':persistent,
          'prefetch_factor':2,'benchmark_epochs':args.epochs}
        cfg=dest/'config.json';cfg.write_text(json.dumps(config,ensure_ascii=False,indent=2),encoding='utf-8')
        env=dict(os.environ,PYTHONIOENCODING='utf-8',OMP_NUM_THREADS='4',OPENBLAS_NUM_THREADS='4')
        start=time.perf_counter();print('START '+name,flush=True)
        with (dest/'stdout.log').open('w',encoding='utf-8') as stdout,(dest/'stderr.log').open('w',encoding='utf-8') as stderr:
            proc=subprocess.Popen([sys.executable,'-u',str(code/'train_resnet101.py'),'--config',str(cfg)],cwd=code,env=env,stdout=stdout,stderr=stderr)
            peak_rss=0;minimum_available=psutil.virtual_memory().available
            while proc.poll() is None:
                try:
                    parent=psutil.Process(proc.pid)
                    rss=sum(p.memory_info().rss for p in [parent]+parent.children(recursive=True) if p.is_running())
                    peak_rss=max(peak_rss,rss)
                    minimum_available=min(minimum_available,psutil.virtual_memory().available)
                except (psutil.NoSuchProcess,psutil.AccessDenied):pass
                time.sleep(1)
        statuses.append(dict(name=name,exit_code=proc.returncode,process_seconds=time.perf_counter()-start,
                             peak_process_tree_rss_gib=peak_rss/2**30,minimum_system_available_gib=minimum_available/2**30))
        (out/'run_status.json').write_text(json.dumps(statuses,indent=2),encoding='utf-8')
        print('END '+json.dumps(statuses[-1]),flush=True)
        if proc.returncode:raise RuntimeError('Trial failed: '+name+'; see stderr.log')
    if sha(weights)!=environment['weights_sha256']:raise RuntimeError('Original weights changed')

if __name__=='__main__':main()
