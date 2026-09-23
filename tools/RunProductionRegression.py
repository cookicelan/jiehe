"""Run release checks in an isolated artifacts directory; record unavailable historical fixtures."""
from datetime import datetime
from pathlib import Path
import json
import re
import subprocess
import sys

source = Path(__file__).resolve().parents[1]
output = source / "build" / "stability_v69" / ("regression_" + datetime.now().strftime("%Y%m%d_%H%M%S"))
output.mkdir(parents=True)
artifacts = output / "artifacts"
baseline = source.parent.parent / "publish" / "20260914_161354_v65_低负载波形"
results = []


def save():
    (output / "results.json").write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf-8")
    (source / "build/stability_v69/regression_path.txt").write_text(str(output), encoding="utf-8")


def run(name, args=(), report=None):
    command = ["dotnet", "run", "--project", str(source / "tools" / name / (name + ".csproj")),
               "-c", "Release", "-p:Platform=x64", "-p:DisableDetrForComparison=false",
               "--artifacts-path", str(artifacts)]
    if args:
        command += ["--", *map(str, args)]
    print("RUN " + name, flush=True)
    try:
        process = subprocess.run(command, cwd=source, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=300)
        log = process.stdout + "\n" + process.stderr
        (output / (name + ".log")).write_text(log, encoding="utf-8")
        report_text = ""
        if report and (source / report).is_file():
            report_text = (source / report).read_text(encoding="utf-8-sig")
            (output / (name + "_checks.txt")).write_text(report_text, encoding="utf-8")
        passed = process.returncode == 0
        if name == "MotionDllCheck":
            passed = passed and "DLL加载通过" in log
        count = len(re.findall(r"^PASS[: ]", report_text or log, re.M))
        record = {"suite": name, "status": "passed" if passed else "failed", "exit_code": process.returncode,
                  "printed_pass_assertions": count}
        if not passed:
            print(log[-4000:], flush=True)
    except subprocess.TimeoutExpired as ex:
        record = {"suite": name, "status": "execution_error", "reason": "300秒超时"}
        (output / (name + ".log")).write_text(str(ex), encoding="utf-8")
    results.append(record)
    save()
    print(json.dumps(record, ensure_ascii=False), flush=True)


run("StabilityLogicCheck")
run("WaveformDisplayCheck")
run("AcquisitionUiCheck", ["--offline"], "build/waveform_v65/ui/checks.txt")
run("LiveAudioCheck", ["--device-smoke"])
run("LiveAudioUiCheck", ["--offline"], "build/live_audio_v63/ui/checks.txt")
run("ResultWorkbookCheck", [output / "workbooks"])
run("DiagnosticsCheck")
run("DisabledDetrCheck", ["--normal-policy-only"])
run("MotionDllCheck", [baseline])

# The release-native module supplies the bundled service without depending on old build/source folders.
confidence_code = ("import sys,runpy; sys.path.insert(0," + repr(str(baseline / "ImpactModel"))
                   + "); import inspection_runtime; runpy.run_path('tools/DetrR101/check_confidence.py',run_name='__main__')")
print("RUN DetrR101_check_confidence", flush=True)
confidence = subprocess.run([sys.executable, "-c", confidence_code], cwd=source,
                            capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=180)
confidence_log = confidence.stdout + "\n" + confidence.stderr
(output / "DetrR101_check_confidence.log").write_text(confidence_log, encoding="utf-8")
results.append({"suite": "DetrR101_check_confidence", "status": "passed" if confidence.returncode == 0 else "failed",
                "exit_code": confidence.returncode, "printed_pass_assertions": len(re.findall(r"^PASS:", confidence_log, re.M))})
save()

# Do not substitute generated values for frozen expected predictions or use private customer data.
for suite, reason in [
    ("DetrCheck", "缺少旧golden.json及其脱敏TDMS基准；其断言绑定历史样本分数，不能用合成数据冒充"),
    ("TransientRuleCheck", "缺少旧rms_numeric_qa.json脱敏基准，历史工具依赖客户训练集"),
    ("DisabledDetrCheck_停用版完整模型链路", "本次为DETR启用版；历史停用版完整链路另依赖缺失的golden.json，已运行正常构建策略检查"),
    ("DetrR101_check_parity", "旧脚本绑定客户TDMS样本；本次不使用真实客户数据进行回归"),
    ("NativeRuntime_validate_training", "依赖旧native_v55构建目录和客户训练样本；本次模型及训练组件按哈希复用，不重训"),
]:
    results.append({"suite": suite, "status": "not_run", "reason": reason})
save()
summary = {status: sum(item["status"] == status for item in results)
           for status in ["passed", "failed", "not_run", "execution_error"]}
print("SUMMARY " + json.dumps(summary), flush=True)
print("REPORT " + str(output), flush=True)
sys.exit(1 if summary["failed"] or summary["execution_error"] else 0)
