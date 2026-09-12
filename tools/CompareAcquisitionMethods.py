from pathlib import Path
import re, difflib, json
root = Path(__file__).resolve().parents[1] / 'build/disabled_detr_v62/comparison'
def method(text, name):
    match = re.search(r'^\s*(?:public|private|protected|internal)[^\n]*\b' + re.escape(name) + r'\([^\n]*\)\s*\n\s*\{', text, re.M)
    if not match: return None
    start = text.index('{', match.start())
    # The compared methods have balanced braces, including interpolation/JSON literals.
    depth = 1; end = start + 1
    while depth and end < len(text):
        depth += (text[end] == '{') - (text[end] == '}'); end += 1
    return text[match.start():end].strip()
groups = {
 'BRCDAQdemo.Core.ViewModels.ScopeWindowViewModel': ['CaptureDirectionAsync','WaitForStableAsync','EnsureFixtureAtWorkAsync','WaitForInputAsync','EnsureMotorPresentAsync','SafeStopDevice','AppendEnabledChannels','BuildRenderBuffer','PreloadInferenceServiceAsync','EvaluateCaptureQuality'],
 'BRCDAQdemo.Avalonia.Views.ScopeWindow': ['Render','ClearWaveformsAsync','CreateDisplayData'],
 'BRCDAQdemo.Avalonia.Controls.AvaPlot': ['Refresh'],
}
summary = []
for type_name, names in groups.items():
    versions = {v:(root/v/'source'/(type_name+'.decompiled.cs')).read_text(encoding='utf-8-sig') for v in ['v50','v60','v62']}
    for name in names:
        blocks = {v:method(text,name) for v,text in versions.items()}
        for a,b in [('v50','v60'),('v60','v62')]:
            if blocks[a] is None or blocks[b] is None: continue
            same = re.sub(r'\s+', '', blocks[a]) == re.sub(r'\s+', '', blocks[b])
            item = dict(type=type_name,method=name,left=a,right=b,same=same)
            summary.append(item)
            if not same:
                diff = '\n'.join(difflib.unified_diff(blocks[a].splitlines(),blocks[b].splitlines(),fromfile=a,tofile=b))
                (root/f'{a}_{b}_{type_name.split(".")[-1]}_{name}.diff').write_text(diff, encoding='utf-8')
            print(a,b,type_name.split('.')[-1],name, 'SAME' if same else 'DIFFERENT')
(root/'methods.json').write_text(json.dumps(summary,indent=2),encoding='utf-8')
