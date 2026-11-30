# 历史 V5 实验原稿，仅供追溯。含原项目路径及固定样本数，不能直接作为通用入口运行。
"""Select on the historical split and export the selected R101 with the field ONNX contract."""
from pathlib import Path
import hashlib
import json
import re
import sys

out = Path(__file__).resolve().parent
root = out.parents[1]
sys.path.insert(0, str(Path.home()/'.cache/codex-runtimes/onnx-export-py310'))
sys.path.insert(0, str(root/'train/detr训练源码'))
import numpy as np
import onnx
import onnxruntime as ort
import torch
from PIL import Image
from nets.detr import DETR
from nets.ops import NestedTensor


def load_json(p):
    return json.loads(p.read_text(encoding='utf-8-sig'))


def write_json(p, obj):
    p.write_text(json.dumps(obj, ensure_ascii=False, indent=2)+'\n', encoding='utf-8')


def sha(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()


def raw_image(p):
    with Image.open(p) as img:
        return torch.from_numpy(np.array(img.convert('RGB'),dtype=np.float32).transpose(2,0,1).copy()[None])


class RawRGB(torch.nn.Module):
    def __init__(self, detector):
        super().__init__()
        self.detector = detector
        self.register_buffer('mean', torch.tensor([.485,.456,.406])[None,:,None,None],persistent=False)
        self.register_buffer('std', torch.tensor([.229,.224,.225])[None,:,None,None],persistent=False)

    def forward(self, images_raw):
        images = (images_raw/255.0-self.mean)/self.std
        masks = torch.zeros_like(images[:,0], dtype=torch.bool)
        y = self.detector(NestedTensor(images, masks))
        return y['pred_logits'], y['pred_boxes']


def make(weights):
    model = DETR('resnet101','sine',256,1,100,pretrained=False).eval()
    model.load_state_dict(torch.load(weights,map_location='cpu',weights_only=True), strict=True)
    return RawRGB(model).eval()


def select(config, manifest):
    vrows = [r for r in manifest['rows'] if r['split']=='val']
    device='cuda' if torch.cuda.is_available() else 'cpu'
    pixels = [raw_image(Path(r['source'])).to(device) for r in vrows]
    gt = np.array([bool(r['boxes']) for r in vrows])
    weights = Path(config['model_path'])
    candidates = [(0,weights)]+[(int(re.match(r'ep(\d+)',f.name)[1]), f) for f in sorted((out/'training').glob('ep*-loss*-val_loss*.pth'))]
    assert [epoch for epoch,_ in candidates]==[0,4,8,12]
    results = []
    for epoch, path in candidates:
        model = make(path).to(device)
        with torch.inference_mode():
            scores = np.array([model(x)[0].softmax(-1)[...,0].max().item() for x in pixels],dtype=np.float32)
        flags = scores>np.float32(.4)
        row = dict(epoch=epoch, weights=str(path), OK_pass=int((~gt & ~flags).sum()),OK_total=int((~gt).sum()),
                   NG_detect=int((gt & flags).sum()),NG_total=int(gt.sum()))
        row['balanced_accuracy']=(row['OK_pass']/row['OK_total']+row['NG_detect']/row['NG_total'])/2
        results.append(row)
        del model
        print('validation',row,flush=True)
    torch.cuda.empty_cache()
    acceptable=[r for r in results[1:] if r['NG_detect']>=results[0]['NG_detect']]
    if acceptable:
        selected=max(acceptable,key=lambda r:(r['OK_pass'],r['NG_detect'],-r['epoch']))
    else:
        selected=max(results[1:],key=lambda r:(r['balanced_accuracy'],r['NG_detect'],-r['epoch']))
    write_json(out/'checkpoint_selection.json',dict(threshold=.4,
        policy='历史验证集优先筛选NG检出不低于起始权重的候选，再取OK直通最多者；若均下降，取平衡准确率最高者。相同分数优先较早轮次。',
        results=results,selected=selected))
    return selected


def schema(m):
    def spec(v):
        t=v.type.tensor_type
        return (v.name,t.elem_type,tuple(d.dim_param or d.dim_value for d in t.shape.dim))
    return [spec(v) for v in m.graph.input], [spec(v) for v in m.graph.output]


def main():
    torch.set_num_threads(4)
    torch.backends.mha.set_fastpath_enabled(False)
    torch.manual_seed(20261125)
    epoch_override=int(sys.argv[1]) if len(sys.argv)>1 else None
    target=out/(f"epoch{epoch_override:03d}" if epoch_override else "")
    target.mkdir(exist_ok=True)
    config=load_json(out/'config.json')
    manifest=load_json(out/'dataset/manifest.json')
    original=Path(manifest['field_onnx'])
    report=out/'checkpoint_selection.json'
    selected=load_json(report)['selected'] if report.exists() else select(config,manifest)
    if epoch_override:
        selected=next(item for item in load_json(report)['results'] if item['epoch']==epoch_override)
        write_json(target/'selected_checkpoint.json',selected)
    candidate=make(Path(selected['weights']))
    baseline=make(Path(config['model_path']))
    model_path=target/('DETR_R101_V5_平移增强最佳.raw-rgb.onnx' if not epoch_override else f'DETR_R101_V5_ep{epoch_override:03d}.raw-rgb.onnx')
    tmp=target/'export_work.onnx'
    dimension=torch.export.Dim
    if not model_path.is_file():
        dummy=torch.rand(1,3,256,599)*255
        with torch.inference_mode():
            torch.onnx.export(candidate, (dummy,), str(tmp), input_names=['images_raw'], output_names=['pred_logits','pred_boxes'],
                              opset_version=18,dynamo=True,external_data=False,
                              dynamic_shapes={'images_raw': {2:dimension('height',min=32,max=2048),3:dimension('width',min=32,max=2048)}})
        field_graph=onnx.load(str(original))
        exported=onnx.load(str(tmp))
        input_dims=exported.graph.input[0].type.tensor_type.shape.dim
        input_dims[2].dim_param='height'
        input_dims[3].dim_param='width'
        assert schema(exported)==schema(field_graph),(schema(exported),schema(field_graph))
        assert [(v.domain,v.version) for v in exported.opset_import]==[(v.domain,v.version) for v in field_graph.opset_import]
        metadata={p.key:p.value for p in field_graph.metadata_props if p.key not in {'source_weight_sha256','source_onnx_sha256','source_architecture_status'}}
        metadata.update(source_weight_sha256=sha(Path(selected['weights'])),source_architecture_status='strict state_dict load',
                        initialization_weight_sha256=manifest['start_weights_sha256'], field_reference_onnx_sha256=sha(original),
                        training_epoch=str(selected['epoch']), total_training_epochs=str(load_json(report)['completed_epochs']), training_input_shape_hw='[256,599]', decision='max softmax NG probability > 0.4')
        onnx.helper.set_model_props(exported,metadata)
        onnx.checker.check_model(exported,full_check=True)
        onnx.save(exported,str(model_path))
        tmp.unlink()
        del field_graph,exported
    print('Exported',model_path,flush=True)

    archived=root/'data/20261124'
    fixtures=[]
    for stamp in ('141104','143651','152145'):
        fixtures.append(sorted(archived.glob(f'*工位/*{stamp}*/*_原图_*.png'))[0])
    hist=next(Path(r['source']) for r in manifest['rows'] if r['split']=='val')
    fixtures.append(hist)
    opts=ort.SessionOptions(); opts.intra_op_num_threads=5; opts.inter_op_num_threads=1
    checks=[]
    for scope, wrapper, path in [('起始权重与现场ONNX',baseline,original),('续训权重与新ONNX',candidate,model_path)]:
        sess=ort.InferenceSession(str(path),sess_options=opts,providers=['CPUExecutionProvider'])
        for image in fixtures:
            pixels=raw_image(image)
            with torch.inference_mode():
                expected=[x.numpy() for x in wrapper(pixels)]
            actual=sess.run(['pred_logits','pred_boxes'],{'images_raw':pixels.numpy()})
            for pt,onn in zip(expected,actual):
                assert np.all(np.isfinite(onn))
                np.testing.assert_allclose(pt,onn,rtol=5e-4,atol=5e-4,err_msg=f'{scope} {image.name}')
            scores=[float(torch.from_numpy(x[0]).softmax(-1)[...,0].max()) for x in (expected,actual)]
            assert (scores[0]>.4)==(scores[1]>.4)
            checks.append(dict(scope=scope,image=str(image), shape=list(pixels.shape),
                max_abs_error=[float(np.max(np.abs(a-b))) for a,b in zip(expected,actual)],ng_scores=scores))
        del sess
    write_json(target/'onnx_parity.json',dict(model=str(model_path),sha256=sha(model_path),reference=str(original),checks=checks))
    profile=dict(adapter='onnx-image',options=dict(input_name='images_raw',threads=5,
        preprocess=dict(color='RGB',layout='NCHW',normalization=dict(kind='none'),resize=dict(mode='none')),
        decode=dict(kind='detr',logits_output='pred_logits',boxes_output='pred_boxes',labels=['NG'],background_index=1,
                    confidence=.4,comparison='>',box_format='cxcywh_normalized',positive_label='NG',negative_label='OK')))
    write_json(model_path.with_suffix('.inference.json'),profile)
    print('Parity verified',len(checks),'cases',flush=True)


if __name__=='__main__':
    main()
