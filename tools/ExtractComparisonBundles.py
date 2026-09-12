"""Read .NET single-file manifests using the layout documented by ILSpy SingleFileBundle."""
from pathlib import Path
import hashlib, json, struct, zlib

root = Path(__file__).resolve().parents[1]
project = root.parent.parent
cases = {
    'v50': root / 'build/publish_v50_app/BRCDAQdemo.Avalonia.exe',
    'v60': project / 'publish/20260910_104905_v60_电机图片归档与六段结果/MotorInspection.exe',
    'v62': root / 'build/disabled_detr_v62/publish/BRCDAQdemo.Avalonia.exe',
}
signature = bytes([139,18,2,185,106,97,32,56,114,123,147,2,20,215,160,50,19,245,185,230,239,174,51,24,238,59,45,206,36,179,106,174])
manifests = {}
for name, source in cases.items():
    data = source.read_bytes()
    index = data.index(signature)
    cursor = struct.unpack_from('<q', data, index - 8)[0]
    def read(fmt):
        global cursor
        values = struct.unpack_from(fmt, data, cursor); cursor += struct.calcsize(fmt)
        return values[0] if len(values) == 1 else values
    def string():
        global cursor
        size = shift = 0
        while True:
            b = read('<B'); size |= (b & 127) << shift
            if b < 128: break
            shift += 7
        result = data[cursor:cursor+size].decode('utf-8'); cursor += size
        return result
    major, minor, count = read('<IIi')
    assert 1 <= major <= 6
    bundle_id = string()
    if major >= 2: read('<qqqqQ')
    out = (root / 'build/disabled_detr_v62/comparison' / name).resolve()
    out.mkdir(parents=True, exist_ok=True)
    rows = {}
    for _ in range(count):
        offset, size = read('<qq')
        compressed = read('<q') if major >= 6 else 0
        kind = read('<B'); relative = string()
        payload = data[offset:offset+(compressed or size)]
        if compressed: payload = zlib.decompress(payload, -15)
        assert len(payload) == size
        rows[relative] = hashlib.sha256(payload).hexdigest()
        if kind == 1:
            dest = (out / relative).resolve()
            assert dest.is_relative_to(out)
            dest.parent.mkdir(parents=True, exist_ok=True); dest.write_bytes(payload)
    manifests[name] = rows
    (out / 'manifest.json').write_text(json.dumps(rows, indent=2), encoding='utf-8')
    print(name, 'entries', len(rows), 'source sha256', hashlib.sha256(data).hexdigest())
for left, right in [('v50','v60'), ('v60','v62')]:
    names = sorted(set(manifests[left]) | set(manifests[right]))
    changed = [n for n in names if manifests[left].get(n) != manifests[right].get(n)]
    print(left, right, 'changed bundle entries:', changed)
