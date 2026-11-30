"""将严格匹配本项目的 R101 PTH 导出为现场 raw-RGB ONNX。
导出的网络内部执行 /255 及 ImageNet 标准化；调用方只传 RGB 0~255。
"""
import argparse
from pathlib import Path


def main():
    ap=argparse.ArgumentParser(description=__doc__)
    ap.add_argument('--weights',type=Path,required=True);ap.add_argument('--output',type=Path,required=True)
    a=ap.parse_args()
    if a.output.exists(): ap.error('Output already exists')
    import torch
    import onnx
    import numpy as np
    import onnxruntime as ort
    from inference import load_pth
    from nets.ops import NestedTensor

    class RawRGB(torch.nn.Module):
        def __init__(self,detector):
            super().__init__();self.detector=detector
            self.register_buffer('mean',torch.tensor([.485,.456,.406])[None,:,None,None],persistent=False)
            self.register_buffer('std',torch.tensor([.229,.224,.225])[None,:,None,None],persistent=False)
        def forward(self,images_raw):
            images=(images_raw/255.-self.mean)/self.std
            masks=torch.zeros_like(images[:,0],dtype=torch.bool)
            y=self.detector(NestedTensor(images,masks))
            return y['pred_logits'],y['pred_boxes']

    torch.set_num_threads(4);torch.manual_seed(20261130);torch.backends.mha.set_fastpath_enabled(False)
    model=RawRGB(load_pth(a.weights,'cpu')).eval();dummy=torch.rand(1,3,256,599)*255
    a.output.parent.mkdir(parents=True,exist_ok=True)
    with torch.inference_mode():
        torch.onnx.export(model,(dummy,),str(a.output),input_names=['images_raw'],output_names=['pred_logits','pred_boxes'],opset_version=18,
                          dynamo=True,external_data=False,dynamic_shapes={'images_raw':{2:torch.export.Dim('height',min=32,max=2048),3:torch.export.Dim('width',min=32,max=2048)}})
        expected=[x.numpy() for x in model(dummy)]
    graph=onnx.load(str(a.output));onnx.checker.check_model(graph,full_check=True)
    session=ort.InferenceSession(str(a.output),providers=['CPUExecutionProvider'])
    actual=session.run(['pred_logits','pred_boxes'],{'images_raw':dummy.numpy()})
    # 数值一致性验证是导出成功的条件，不能仅凭 ONNX 文件存在判断成功。
    for x,y in zip(expected,actual): np.testing.assert_allclose(x,y,rtol=1e-3,atol=1e-3)
    print('PASS ONNX checker + PTH/ONNX parity:',a.output.resolve())


if __name__=='__main__': main()
