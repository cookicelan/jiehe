#!/usr/bin/env python
r"""把当前文件夹下各个子文件夹里的所有 TDMS 通道转换成 WAV 文件。

依赖安装：
    pip install nptdms soundfile numpy

使用示例：
    python tdms_to_wav.py
    python tdms_to_wav.py "D:\data"
    python tdms_to_wav.py "D:\data" -o "D:\data\wav_out"

默认行为：
    1. 默认把当前目录当作根目录，逐个扫描根目录下含 TDMS 的一级子文件夹。
    2. 每个子文件夹内部会递归查找所有 .tdms / .TDMS 文件。
    3. 每个 TDMS 通道单独写成一个 WAV 文件。
    4. 不指定 -o 时，每个输入子文件夹会输出到同级的“子文件夹名_wav”目录。
    5. 文件名包含“TDMS 文件名 + 组名 + 通道名”，避免不同文件/通道互相覆盖。
    6. 浮点 TDMS 通道会写成浮点 WAV，不会转换成整数 PCM。

特别注意：
    这个脚本的目标是“保持采样率和每个采样点的存储格式”。因此遇到 WAV
    原生不支持的数据类型时，会直接报错，而不是偷偷帮你转换成别的类型。
"""

from __future__ import annotations

import argparse
from contextlib import contextmanager
import io
import re
import sys
from pathlib import Path
from typing import Iterable

import numpy as np
import soundfile as sf
from nptdms import TdmsFile


# TDMS 文件里采样率字段的命名不一定统一，不同采集软件/设备可能写成
# sample_rate、wf_samples_per_second、fs、rate 等。这里列出一批常见的
# “直接表示采样率 Hz”的属性名。比较前会先做 normalize_key() 标准化，
# 所以大小写、下划线、空格等差异不会影响匹配。
DIRECT_SAMPLE_RATE_KEYS = {
    "samplerate",
    "samplingrate",
    "samplespersecond",
    "wfsamplespersecond",
    "nisamplerate",
    "nisamplingrate",
    "fs",
    "rate",
    "hz",
}

# 有些 TDMS 文件不直接存采样率，而是存“采样间隔”，最常见的是
# NI TDMS 波形属性 wf_increment，含义是相邻两个采样点之间的秒数。
# 采样率 = 1 / 采样间隔。例如 wf_increment=1.953125e-05 时，
# 采样率就是 51200 Hz。
SAMPLE_INTERVAL_KEYS = {
    "wfincrement",
    "sampleinterval",
    "samplinginterval",
    "dt",
}

TDMS_SIGNATURE = b"TDSm"
TDMS_BIG_ENDIAN_TOC_FLAG = 0x40
KNOWN_TDMS_VERSIONS = {4712, 4713}


def normalize_key(key: str) -> str:
    """把属性名标准化，方便兼容不同写法。

    例如：
        "wf_increment" -> "wfincrement"
        "Sample Rate" -> "samplerate"
        "NI.SampleRate" -> "nisamplerate"
    """
    return re.sub(r"[^a-z0-9]", "", key.lower())


def number_from_property(value: object) -> float | None:
    """尽量从 TDMS 属性值里提取一个浮点数。

    TDMS 属性可能是 Python 数字、numpy 标量、bytes，甚至是带单位的字符串。
    这里统一转成 float，转不了就返回 None，避免采样率识别阶段直接崩掉。
    """
    if isinstance(value, np.generic):
        # numpy 标量例如 np.float64(1.0) 先转成普通 Python 数值，便于后续处理。
        value = value.item()

    if isinstance(value, bytes):
        # 少数属性可能以 bytes 形式存储；忽略无法解码的字节，尽量提取数字。
        value = value.decode("utf-8", errors="ignore")

    if isinstance(value, str):
        # 如果属性值类似 "51200 Hz"，只提取其中的数字部分。
        match = re.search(r"[-+]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][-+]?\d+)?", value)
        if not match:
            return None
        value = match.group(0)

    try:
        number = float(value)  # type: ignore[arg-type]
    except (TypeError, ValueError):
        return None

    if not np.isfinite(number):
        return None
    return number


def sample_rate_from_properties(properties: dict[str, object]) -> float | None:
    """从一个 TDMS 通道的属性里自动识别采样率。

    优先级：
        1. 如果有采样间隔字段，例如 wf_increment，则返回 1 / interval。
        2. 如果有直接采样率字段，例如 sample_rate / fs，则直接返回它。
        3. 都找不到时返回 None，由调用者决定是否使用 --default-sample-rate。
    """
    normalized = {normalize_key(str(key)): value for key, value in properties.items()}

    # 先检查采样间隔。TDMS 波形数据常见的是 wf_increment，而不是 sample_rate。
    for key in SAMPLE_INTERVAL_KEYS:
        interval = number_from_property(normalized.get(key))
        if interval is not None and interval > 0:
            return 1.0 / interval

    # 再检查直接写明的采样率字段。
    for key in DIRECT_SAMPLE_RATE_KEYS:
        rate = number_from_property(normalized.get(key))
        if rate is not None and rate > 0:
            return rate

    return None


def has_mislabeled_big_endian_flag(source: Path) -> bool:
    """Detect TDMS files whose header says big-endian but version bytes are little-endian.

    Some acquisition tools write ToC flag 0x40 while the segment metadata is actually
    little-endian. nptdms then reads version 4713 as 1762787328 and returns no groups.
    """
    with source.open("rb") as fh:
        header = fh.read(12)

    if len(header) < 12 or header[:4] != TDMS_SIGNATURE:
        return False
    if not (header[4] & TDMS_BIG_ENDIAN_TOC_FLAG):
        return False

    little_version = int.from_bytes(header[8:12], "little")
    big_version = int.from_bytes(header[8:12], "big")
    return little_version in KNOWN_TDMS_VERSIONS and big_version not in KNOWN_TDMS_VERSIONS


def tdms_bytes_with_little_endian_toc(source: Path) -> io.BytesIO:
    """Return an in-memory TDMS stream with the incorrect big-endian ToC flag cleared."""
    data = bytearray(source.read_bytes())
    offset = 0
    fixed_segments = 0

    while True:
        offset = data.find(TDMS_SIGNATURE, offset)
        if offset < 0:
            break
        if offset + 12 <= len(data):
            little_version = int.from_bytes(data[offset + 8 : offset + 12], "little")
            big_version = int.from_bytes(data[offset + 8 : offset + 12], "big")
            if (
                data[offset + 4] & TDMS_BIG_ENDIAN_TOC_FLAG
                and little_version in KNOWN_TDMS_VERSIONS
                and big_version not in KNOWN_TDMS_VERSIONS
            ):
                data[offset + 4] &= ~TDMS_BIG_ENDIAN_TOC_FLAG
                fixed_segments += 1
        offset += len(TDMS_SIGNATURE)

    stream = io.BytesIO(data)
    stream.name = str(source)
    print(f"INFO: {source}: fixed TDMS endian flag in memory ({fixed_segments} segment(s)).")
    return stream


@contextmanager
def open_tdms_compatible(source: Path):
    """Open a TDMS file, correcting known metadata endian-flag mistakes in memory."""
    stream = None
    try:
        if has_mislabeled_big_endian_flag(source):
            stream = tdms_bytes_with_little_endian_toc(source)
            with TdmsFile.open(stream) as tdms:
                yield tdms
        else:
            with TdmsFile.open(source) as tdms:
                yield tdms
    finally:
        if stream is not None:
            stream.close()


def wav_sample_rate(rate: float, source: Path, group_name: str, channel_name: str) -> int:
    """把采样率整理成 WAV 文件头需要的整数 Hz。

    WAV 标准里的 sample rate 字段是整数。绝大多数采集数据本来就是整数采样率，
    例如 51200.0、48000.0。如果 TDMS 里算出来是非常接近整数的小数，
    这里会四舍五入；如果偏差明显，会打印警告。
    """
    rounded = int(round(rate))
    if rounded <= 0:
        raise ValueError(f"invalid sample rate {rate!r}")

    tolerance = max(1e-9, abs(rate) * 1e-7)
    if abs(rate - rounded) > tolerance:
        print(
            "WARNING: WAV sample rate must be an integer; "
            f"{source.name}/{group_name}/{channel_name} has {rate}, writing {rounded}.",
            file=sys.stderr,
        )
    return rounded


def wav_subtype_for_dtype(dtype: np.dtype) -> str:
    """根据 numpy dtype 选择 WAV 的 subtype，尽量保持每个采样点的存储格式。

    关键映射：
        float32 -> FLOAT   ：32 位浮点 WAV
        float64 -> DOUBLE  ：64 位浮点 WAV
        int16   -> PCM_16  ：16 位有符号整数 PCM
        int32   -> PCM_32  ：32 位有符号整数 PCM
        uint8   -> PCM_U8  ：8 位无符号整数 PCM

    这里故意不做“自动降级/自动转换”。例如遇到 int8、uint16、float16 等
    WAV 原生不支持或 soundfile 不适合原样写入的格式时，直接抛异常。
    这样可以避免把浮点数据悄悄写成整数，或者把位深改掉而用户不知道。
    """
    dtype = np.dtype(dtype)

    if dtype.byteorder not in ("=", "|"):
        # WAV 写出时使用本机字节序的数据；这里只调整 dtype 的字节序描述，
        # 实际数组数据会在 native_endian_array() 里处理。
        dtype = dtype.newbyteorder("=")

    if dtype.kind == "f":
        if dtype.itemsize == 4:
            return "FLOAT"
        if dtype.itemsize == 8:
            return "DOUBLE"

    if dtype.kind == "i":
        if dtype.itemsize == 2:
            return "PCM_16"
        if dtype.itemsize == 4:
            return "PCM_32"

    if dtype.kind == "u" and dtype.itemsize == 1:
        return "PCM_U8"

    raise TypeError(
        f"WAV does not natively support dtype {dtype}. "
        "Refusing to convert it because this script is configured to preserve sample format."
    )


def native_endian_array(data: np.ndarray) -> np.ndarray:
    """确保数组是本机字节序，避免写 WAV 时因大小端不一致导致错误。

    dtype.byteorder:
        "=" 表示本机字节序
        "|" 表示与字节序无关，例如 uint8
        ">" / "<" 分别表示大端/小端
    """
    array = np.asarray(data)
    if array.dtype.byteorder in ("=", "|"):
        return array
    return array.astype(array.dtype.newbyteorder("="), copy=False)


def safe_name(text: str, fallback: str) -> str:
    """把 TDMS 文件名、组名、通道名清洗成 Windows 可用的文件名片段。"""
    cleaned = re.sub(r'[<>:"/\\|?*\x00-\x1f]+', "_", text).strip(" ._")
    cleaned = re.sub(r"\s+", " ", cleaned)
    return cleaned or fallback


def tdms_files(input_dir: Path, recursive: bool) -> Iterable[Path]:
    """查找输入目录下的 TDMS 文件。

    Windows 文件系统通常大小写不敏感，*.tdms 和 *.TDMS 可能匹配到同一个文件。
    递归模式下用 seen 去重，避免同一个文件被转换两次。
    """
    patterns = ("*.tdms", "*.TDMS")
    if recursive:
        seen: set[Path] = set()
        for pattern in patterns:
            for path in input_dir.rglob(pattern):
                resolved = path.resolve()
                if resolved not in seen:
                    seen.add(resolved)
                    yield path
    else:
        for pattern in patterns:
            yield from input_dir.glob(pattern)


def contains_tdms(input_dir: Path, recursive: bool) -> bool:
    """判断目录下是否存在 TDMS 文件。"""
    return any(tdms_files(input_dir, recursive=recursive))


def is_generated_wav_dir(path: Path) -> bool:
    """跳过脚本生成的 WAV 输出目录，避免下一次批处理把输出目录当作输入。"""
    return path.name.lower().endswith("_wav")


def input_subdirs(root_dir: Path, recursive: bool) -> list[Path]:
    """收集根目录下含 TDMS 文件的一级子文件夹。"""
    folders: list[Path] = []
    for path in sorted(root_dir.iterdir()):
        if not path.is_dir() or is_generated_wav_dir(path):
            continue
        if contains_tdms(path, recursive=recursive):
            folders.append(path)
    return folders


def output_dir_for_folder(
    input_folder: Path,
    output_root: Path | None,
    batch_mode: bool,
) -> Path:
    """计算某个输入文件夹对应的 WAV 输出目录。"""
    if output_root is None:
        return input_folder.with_name(f"{input_folder.name}_wav").resolve()
    if batch_mode:
        return (output_root / input_folder.name).resolve()
    return output_root.resolve()


def write_wav(
    data: np.ndarray,
    sample_rate: int,
    output_path: Path,
) -> str:
    """把一个通道的数据写成单通道 WAV，并返回实际使用的 WAV subtype。"""
    if data.ndim != 1:
        # 正常 TDMS 通道是一维数组。这里做兜底处理：如果读到多维数据，
        # 展平成一维再写入单通道 WAV。
        data = np.ravel(data)

    if data.size == 0:
        raise ValueError("channel has no samples")

    data = native_endian_array(data)
    subtype = wav_subtype_for_dtype(data.dtype)

    output_path.parent.mkdir(parents=True, exist_ok=True)
    # 注意：subtype 是这里保证“浮点还是浮点、整数还是对应 PCM”的关键。
    # 如果不指定 subtype，库可能按默认规则写成别的位深。
    sf.write(output_path, data, samplerate=sample_rate, format="WAV", subtype=subtype)
    return subtype


def channel_arrays(channel, raw: bool) -> list[tuple[str, np.ndarray]]:
    """读取 TDMS 通道数据。

    raw=False：
        使用 nptdms 的默认 scaled 数据，也就是应用 TDMS 缩放后的通道值。
        对你当前这批文件，scaled 和 raw 都是 float64，数值一致。

    raw=True：
        读取未缩放的原始数据。DAQmx TDMS 有时会返回多个 scaler 的 dict，
        这种情况下每个 scaler 单独写一个 WAV，并在文件名后追加 raw_scale。
    """
    if not raw:
        return [("", channel[:])]

    raw_data = channel.read_data(scaled=False)
    if isinstance(raw_data, dict):
        return [(f"__raw_scale_{scale_id}", np.asarray(values)) for scale_id, values in raw_data.items()]
    return [("__raw", np.asarray(raw_data))]


def convert_file(
    source: Path,
    input_root: Path,
    output_root: Path,
    default_sample_rate: float | None,
    raw: bool,
) -> tuple[int, int]:
    """转换单个 TDMS 文件，返回成功通道数和失败通道数。"""
    converted = 0
    failed = 0

    # 如果输入目录下还有子目录，relative_parent 会保留原来的相对层级。
    # 对于你当前的用法，TDMS 都直接在输入目录下，所以 relative_parent 是 "."，
    # 输出 WAV 会直接放到 output_root 里，不再按每个 TDMS 建子文件夹。
    relative_parent = source.parent.relative_to(input_root)
    tdms_output_dir = output_root / relative_parent

    with open_tdms_compatible(source) as tdms:
        # TDMS 结构通常是：文件 -> 组 group -> 通道 channel。
        for group in tdms.groups():
            group_name = group.name
            for channel in group.channels():
                channel_name = channel.name

                # 每个通道可以有自己的采样率属性，所以按通道读取，而不是按文件读取。
                rate = sample_rate_from_properties(channel.properties)
                if rate is None:
                    rate = default_sample_rate
                if rate is None:
                    print(
                        f"ERROR: {source} / {group_name} / {channel_name}: "
                        "sample rate not found. TDMS needs wf_increment or a sample-rate property; "
                        "or pass --default-sample-rate.",
                        file=sys.stderr,
                    )
                    failed += 1
                    continue

                try:
                    sr = wav_sample_rate(rate, source, group_name, channel_name)
                    for suffix, data in channel_arrays(channel, raw=raw):
                        # 文件名包含 TDMS 文件名、组名、通道名：
                        #   NG1侧面_part1__test__ch0.wav
                        # 这样所有 WAV 可以平铺在同一个输出文件夹里，也不会重名。
                        output_name = "__".join(
                            [
                                safe_name(source.stem, "tdms"),
                                safe_name(group_name, "group"),
                                safe_name(channel_name, "channel"),
                            ]
                        )
                        output_path = tdms_output_dir / f"{output_name}{suffix}.wav"
                        subtype = write_wav(np.asarray(data), sr, output_path)
                        print(
                            f"OK: {source.name} / {group_name} / {channel_name}{suffix} "
                            f"-> {output_path} [{sr} Hz, {np.asarray(data).dtype}, {subtype}]"
                        )
                        converted += 1
                except Exception as exc:  # noqa: BLE001 - keep batch conversion running.
                    # 批量转换时，一个通道失败不应该中断其它文件/通道，所以这里记录
                    # 错误后继续处理后续通道。最后 main() 会用失败数决定退出码。
                    print(
                        f"ERROR: {source} / {group_name} / {channel_name}: {exc}",
                        file=sys.stderr,
                    )
                    failed += 1

    return converted, failed


def parse_args() -> argparse.Namespace:
    """解析命令行参数。"""
    parser = argparse.ArgumentParser(
        description=(
            "Convert every channel in every TDMS file under a folder to WAV. "
            "Float channels stay float WAV; integer channels stay matching PCM when WAV supports it."
        )
    )
    parser.add_argument(
        "input_dir",
        nargs="?",
        type=Path,
        default=Path("."),
        help="Root folder. Default: current folder; each immediate subfolder is converted separately.",
    )
    parser.add_argument(
        "-o",
        "--output-dir",
        type=Path,
        help=(
            "Output root. Default: create <subfolder>_wav beside each input subfolder. "
            "In batch mode, an explicit output root gets one folder per input subfolder."
        ),
    )
    parser.add_argument(
        "--non-recursive",
        action="store_true",
        help="Only convert TDMS files directly inside each selected input folder.",
    )
    parser.add_argument(
        "--single-folder",
        action="store_true",
        help="Convert input_dir itself instead of converting each immediate subfolder.",
    )
    parser.add_argument(
        "--default-sample-rate",
        type=float,
        help="Fallback sample rate in Hz when a TDMS channel has no sample-rate metadata.",
    )
    parser.add_argument(
        "--raw",
        action="store_true",
        help="Write raw unscaled TDMS samples instead of nptdms scaled channel values.",
    )
    return parser.parse_args()


def main() -> int:
    """程序入口。返回值会作为命令行退出码。"""
    args = parse_args()
    root_dir = args.input_dir.resolve()
    if not root_dir.is_dir():
        print(f"ERROR: input folder does not exist: {root_dir}", file=sys.stderr)
        return 2

    recursive = not args.non_recursive
    if args.single_folder:
        input_folders = [root_dir]
    else:
        input_folders = input_subdirs(root_dir, recursive=recursive)

    if not input_folders:
        print(f"No TDMS files found under immediate subfolders of {root_dir}")
        return 0

    output_root = args.output_dir.resolve() if args.output_dir is not None else None
    batch_mode = len(input_folders) > 1 or not args.single_folder
    total_converted = 0
    total_failed = 0
    output_dirs: list[Path] = []

    for input_folder in input_folders:
        output_dir = output_dir_for_folder(
            input_folder=input_folder,
            output_root=output_root,
            batch_mode=batch_mode,
        )
        output_dirs.append(output_dir)

        files = sorted(tdms_files(input_folder, recursive=recursive))
        print(f"Folder: {input_folder} -> {output_dir} ({len(files)} TDMS file(s))")

        for source in files:
            # 逐个 TDMS 文件转换。每个文件内部再逐个 group/channel 处理。
            converted, failed = convert_file(
                source=source,
                input_root=input_folder,
                output_root=output_dir,
                default_sample_rate=args.default_sample_rate,
                raw=args.raw,
            )
            total_converted += converted
            total_failed += failed

    output_summary = ", ".join(str(path) for path in output_dirs)
    print(f"Done. Converted {total_converted} channel(s), failed {total_failed}. Output: {output_summary}")
    return 1 if total_failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
