import sys, unittest
from pathlib import Path
import numpy as np
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from inference import decode

class InferenceTests(unittest.TestCase):
    def outputs(self):
        logits=np.full((1,100,2),[[-20.,20.]],dtype=np.float32)
        boxes=np.tile([.5,.5,.2,.8],(1,100,1)).astype(np.float32)
        return logits,boxes
    def test_empty_background(self):
        x,b=self.outputs();self.assertEqual(decode(x,b,600,256),[])
    def test_equal_confidence_is_excluded(self):
        x,b=self.outputs();x[0,0]=[0,0];self.assertEqual(decode(x,b,600,256,.5),[])
    def test_ng_foreground_and_xyxy(self):
        x,b=self.outputs();x[0,0]=[20,-20];r=decode(x,b,600,256)
        self.assertEqual(len(r),1);np.testing.assert_allclose(r[0]['xyxy'],[240,25.6,360,230.4],atol=1e-4)
    def test_no_nms_and_clip(self):
        x,b=self.outputs();x[0,:2]=[20,-20];b[0,:2]=[.5,.5,2,2];r=decode(x,b,600,256)
        self.assertEqual(len(r),2);self.assertEqual(r[0]['xyxy'],[0,0,600,256])
    def test_invalid_output_is_error(self):
        x,b=self.outputs();x[0,0,0]=np.nan
        with self.assertRaises(ValueError):decode(x,b,600,256)
    def test_wrong_class_count_is_error(self):
        x,b=self.outputs()
        with self.assertRaises(ValueError):decode(x[:,:,:1],b,600,256)

if __name__=='__main__':unittest.main()
