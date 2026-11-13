from pathlib import Path
import json
import sys
import tempfile
import unittest

import numpy as np
from nptdms import TdmsWriter, TdmsFile, GroupObject, ChannelObject

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'SvmRuntime'))
from split_native_tdms import split, digest


class NativeSplitTests(unittest.TestCase):
    def setup_case(self, folder):
        root = Path(folder)
        first = np.arange(3000, dtype=float)/1000
        second = -first-.125
        source = root/'recording.tdms'
        with TdmsWriter(source) as writer:
            writer.write_segment([GroupObject('Signal'), ChannelObject('Signal','trigger',
                np.concatenate([first,second]),properties={'channelId':'endpoint','sampleRateHz':1000.,'unit_string':'g'}),
                ChannelObject('Signal','continuous',np.zeros(12000))])
        events = []
        for index, start_time in enumerate([1.,8.]):
            for kind, t in [('ScopeStarted',start_time),('ScopeEnded',start_time+3)]:
                events.append(dict(recordingId='endpoint',scopeId=str(index),scopeIndex=index,
                                   scopeKind='Capture',kind=kind,timeSeconds=t))
        manifest = dict(runId='run',recordingEvents=events)
        (root/'run.json').write_text(json.dumps(manifest))
        captures = [dict(scope_id=str(i),samples=3000,rate=1000.,sha256=digest(values),
                         direction=['Forward','Reverse'][i],destination=str(root/f'{i}.tdms'))
                    for i,values in enumerate([first,second])]
        return dict(source=str(source),run_id='run',endpoint='endpoint',captures=captures), [first,second]

    def test_gaps_do_not_shift_direction_and_retry_keeps_exact_values(self):
        with tempfile.TemporaryDirectory() as folder:
            plan, values = self.setup_case(folder)
            split(plan)
            split(plan)
            for capture, expected in zip(plan['captures'],values):
                tdms = TdmsFile.read(capture['destination'])
                self.assertEqual(len(tdms.groups()),1)
                self.assertEqual(len(tdms['Motor'].channels()),1)
                np.testing.assert_array_equal(tdms['Motor']['ch1'][:],expected)
                self.assertEqual(tdms['Motor']['ch1'].properties['wf_increment'],.001)

    def test_wrong_native_values_publish_no_direction(self):
        with tempfile.TemporaryDirectory() as folder:
            plan, _ = self.setup_case(folder)
            plan['captures'][1]['sha256'] = 'WRONG'
            with self.assertRaises(ValueError): split(plan)
            self.assertFalse(any(Path(folder).glob('[01].tdms')))
            self.assertFalse(any(Path(folder).glob('*.tmp')))
            self.assertTrue(Path(plan['source']).exists())

    def test_missing_scope_and_extra_native_samples_rejected(self):
        for fault in ['scope','count','rate','run']:
            with self.subTest(fault=fault), tempfile.TemporaryDirectory() as folder:
                plan, _ = self.setup_case(folder)
                if fault == 'scope': plan['captures'][0]['scope_id'] = 'absent'
                elif fault == 'count': plan['captures'][0]['samples'] = 2999
                elif fault == 'rate': plan['captures'][0]['rate'] = 2000
                else: plan['run_id'] = 'other'
                with self.assertRaises((ValueError,KeyError)): split(plan)

    def test_conflicting_output_preserved(self):
        with tempfile.TemporaryDirectory() as folder:
            plan, _ = self.setup_case(folder)
            target = Path(plan['captures'][0]['destination'])
            target.write_bytes(b'original')
            with self.assertRaises(Exception): split(plan)
            self.assertEqual(target.read_bytes(),b'original')


if __name__ == '__main__': unittest.main()
