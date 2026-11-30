import hashlib,json,sys,tempfile,unittest
from pathlib import Path
import numpy as np
import torch
from PIL import Image
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from utils.callbacks import prepare_eval_image,restore_eval_boxes,EvalCallback
from utils.training_benchmark import loader_options,BenchmarkDataset
from utils.dataloader import detr_dataset_collate

class TrainingSupportTests(unittest.TestCase):
    def test_zero_workers_omits_multiprocess_arguments(self):
        self.assertEqual(loader_options(0,True,2),{})
    def test_worker_reuse_can_be_toggled(self):
        self.assertEqual(loader_options(4,True,2),dict(persistent_workers=True,prefetch_factor=2))
        self.assertFalse(loader_options(4,False,2)['persistent_workers'])
    def test_invalid_prefetch_fails(self):
        with self.assertRaises(ValueError):loader_options(4,True,0)
    def test_native_image_preserves_pixels(self):
        im=Image.fromarray(np.random.default_rng(5).integers(0,256,(257,599,3),dtype=np.uint8))
        result,geo=prepare_eval_image(im,(257,599),257)
        np.testing.assert_array_equal(result,im)
        self.assertEqual(geo,(1.,1.,0,0))
    def test_letterbox_and_inverse_coordinates(self):
        im=Image.new('RGB',(100,50),'red');result,geo=prepare_eval_image(im,(200,200),128)
        self.assertEqual(result.size,(200,200));self.assertEqual(result.getpixel((0,0)),(128,128,128))
        box=restore_eval_boxes(np.array([[70.,20.,130.,100.]]),geo,(50,100))
        np.testing.assert_allclose(box,[[10,10,40,50]])
    def test_inverse_clips_outside_image(self):
        out=restore_eval_boxes(np.array([[-100.,-20.,300.,240.]]),(2,2,0,50),(50,100))
        np.testing.assert_allclose(out,[[0,0,50,100]])
    def test_callback_accepts_training_input_shape(self):
        with tempfile.TemporaryDirectory() as d:
            callback=EvalCallback(None,257,['NG'],1,[],d,False,input_shape=[257,599],eval_flag=False)
            self.assertEqual(callback.input_shape,(257,599))
    def test_reused_workers_receive_epoch_and_identical_ab_inputs(self):
        with tempfile.TemporaryDirectory() as d:
            p=Path(d)/'example.png'
            Image.fromarray(np.random.default_rng(6).integers(0,256,(64,128,3),dtype=np.uint8)).save(p)
            line=str(p)+' 30,10,40,35,0'
            all_runs=[]
            for persistent in [False,True]:
                dataset=BenchmarkDataset([line]*4,[64,128],1,True,seed=17)
                loader=torch.utils.data.DataLoader(dataset,batch_size=2,num_workers=1,
                    collate_fn=detr_dataset_collate,**loader_options(1,persistent,2))
                signatures=[]
                for epoch in [0,1]:
                    dataset.set_epoch(epoch);h=hashlib.sha256()
                    for images,targets in loader:
                        h.update(images.numpy().tobytes())
                        for t in targets:h.update(t['boxes'].numpy().tobytes())
                    signatures.append(h.hexdigest())
                all_runs.append(signatures)
                del loader
            self.assertEqual(all_runs[0],all_runs[1]);self.assertNotEqual(*all_runs[0])

if __name__=='__main__':
    suite=unittest.defaultTestLoader.loadTestsFromTestCase(TrainingSupportTests)
    result=unittest.TextTestRunner(verbosity=2).run(suite)
    summary=dict(total=result.testsRun,passed=result.testsRun-len(result.failures)-len(result.errors)-len(result.skipped),failed=len(result.failures),errors=len(result.errors),skipped=len(result.skipped))
    if len(sys.argv)>1:Path(sys.argv[1]).write_text(json.dumps(summary,indent=2),encoding='utf-8')
    sys.exit(not result.wasSuccessful())
