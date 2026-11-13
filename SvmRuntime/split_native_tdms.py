"""Split committed Algocade capture channels. Refuse ambiguous scope layouts."""
from pathlib import Path
import hashlib
import json
import os
import sys
import uuid

import numpy as np
from nptdms import TdmsFile, TdmsWriter, RootObject, GroupObject, ChannelObject


def digest(values):
    return hashlib.sha256(np.asarray(values, dtype='<f8').tobytes()).hexdigest().upper()


def split(plan):
    source = Path(plan['source'])
    manifest = json.loads(source.with_name('run.json').read_text('utf-8-sig'))
    if manifest['runId'] != plan['run_id']:
        raise ValueError('Native Run ID mismatch')
    tdms = TdmsFile.read(source)
    channels = [c for g in tdms.groups() for c in g.channels()
                if c.properties.get('channelId') == plan['endpoint']]
    if len(channels) != 1:
        raise ValueError('Expected one native capture channel')
    channel = channels[0]
    rate = float(channel.properties['sampleRateHz'])
    if not np.isfinite(rate) or rate < 1000 or rate > 192000 or channel.properties.get('unit_string') != 'g':
        raise ValueError('Native channel rate/unit invalid')
    events = [e for e in manifest['recordingEvents'] if e['recordingId'] == plan['endpoint']]
    # Offsets are into the appended capture channel, never into the continuous channel.
    scopes = {}
    offset = 0
    if len(events) % 2:
        raise ValueError('Unclosed native scope')
    for start, end in zip(events[::2], events[1::2]):
        if (start['kind'] != 'ScopeStarted' or end['kind'] != 'ScopeEnded' or
                start['scopeId'] != end['scopeId'] or start['scopeIndex'] != end['scopeIndex'] or
                str(start['scopeKind']).lower() != 'capture' or start['scopeId'] in scopes):
            raise ValueError('Ambiguous native scope ordering')
        duration = (float(end['timeSeconds']) - float(start['timeSeconds'])) * rate
        count = round(duration)
        if count <= 0 or abs(duration-count) > .001:
            raise ValueError('Invalid native scope sample count')
        scopes[start['scopeId']] = (offset, count, start)
        offset += count
    if offset != len(channel):
        raise ValueError('Native scope counts do not cover capture channel exactly')
    staged = []
    try:
        # Validate every requested scope against the received calibrated waveform before publishing any.
        for capture in plan['captures']:
            offset, count, start = scopes[capture['scope_id']]
            values = channel[offset:offset+count]
            if (count != capture['samples'] or count != round(rate*3) or rate != capture['rate'] or
                    not np.isfinite(values).all() or digest(values) != capture['sha256']):
                raise ValueError('Native samples differ from expected capture: '+capture['scope_id'])
            destination = Path(capture['destination'])
            if destination.exists():
                with TdmsFile.open(destination) as saved:
                    if saved.properties.get('source_run_id') != plan['run_id'] or saved.properties.get('source_scope_id') != capture['scope_id']:
                        raise ValueError('Existing output identity conflict')
                    np.testing.assert_array_equal(saved['Motor']['ch1'][:], values)
                continue
            temporary = destination.with_name(destination.name+'.'+uuid.uuid4().hex+'.tmp')
            staged.append((temporary, destination))
            with TdmsWriter(temporary) as writer:
                writer.write_segment([RootObject(properties={'source_run_id':plan['run_id'],
                    'source_scope_id':capture['scope_id'], 'source_scope_index':start['scopeIndex'],
                    'source':'Algocade native TDMS', 'direction':capture['direction']}), GroupObject('Motor'),
                    ChannelObject('Motor','ch1',values,properties={'unit_string':'g', 'wf_increment':1/rate,
                        'wf_start_offset':0., 'wf_samples':count, 'source_channel':channel.name})])
            with TdmsFile.open(temporary) as saved:
                np.testing.assert_array_equal(saved['Motor']['ch1'][:], values)
                if saved['Motor']['ch1'].properties['wf_increment'] != 1/rate:
                    raise ValueError('Written sample rate mismatch')
            with temporary.open('rb+') as file:
                os.fsync(file.fileno())
        for temporary, destination in staged:
            os.rename(temporary, destination)  # Windows refuses an existing destination.
    finally:
        for temporary, _ in staged:
            if temporary.exists():
                temporary.unlink()


if __name__ == '__main__':
    split(json.loads(Path(sys.argv[1]).read_text('utf-8-sig')))
