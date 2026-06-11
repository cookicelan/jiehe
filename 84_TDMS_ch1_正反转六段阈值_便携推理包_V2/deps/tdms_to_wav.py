# -*- coding: utf-8 -*-
"""Small TDMS helper focused on this motor dataset.

The files in this workspace are valid TDMS containers, but some readers do not
recover the channel list. This module parses the lead-in/metadata we need and
returns only ch1 data.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from pathlib import Path
import struct
from typing import Any

import numpy as np


@dataclass
class TdmsCh1ReadResult:
    path: Path
    data: np.ndarray
    sample_rate: float
    channel_name: str
    channel_count: int
    point_count: int
    raw_offset: int
    raw_bytes: int
    properties: dict[str, Any] = field(default_factory=dict)
    channel_properties: dict[str, Any] = field(default_factory=dict)
    warnings: list[str] = field(default_factory=list)


def _read_u32(buf: bytes, pos: int) -> tuple[int, int]:
    return struct.unpack_from("<I", buf, pos)[0], pos + 4


def _read_i32(buf: bytes, pos: int) -> tuple[int, int]:
    return struct.unpack_from("<i", buf, pos)[0], pos + 4


def _read_u64(buf: bytes, pos: int) -> tuple[int, int]:
    return struct.unpack_from("<Q", buf, pos)[0], pos + 8


def _read_i64(buf: bytes, pos: int) -> tuple[int, int]:
    return struct.unpack_from("<q", buf, pos)[0], pos + 8


def _read_f64(buf: bytes, pos: int) -> tuple[float, int]:
    return struct.unpack_from("<d", buf, pos)[0], pos + 8


def _read_string(buf: bytes, pos: int) -> tuple[str, int]:
    length, pos = _read_u32(buf, pos)
    raw = buf[pos : pos + length]
    return raw.decode("utf-8", errors="replace"), pos + length


def _read_property_value(buf: bytes, pos: int, data_type: int) -> tuple[Any, int]:
    # TDMS type ids used by these files plus the common scalar/string ids.
    if data_type == 1:
        return struct.unpack_from("<b", buf, pos)[0], pos + 1
    if data_type == 2:
        return struct.unpack_from("<h", buf, pos)[0], pos + 2
    if data_type == 3:
        return _read_i32(buf, pos)
    if data_type == 4:
        return _read_i64(buf, pos)
    if data_type == 5:
        return struct.unpack_from("<B", buf, pos)[0], pos + 1
    if data_type == 6:
        return struct.unpack_from("<H", buf, pos)[0], pos + 2
    if data_type == 7:
        return _read_u32(buf, pos)
    if data_type == 8:
        return _read_u64(buf, pos)
    if data_type == 9:
        return struct.unpack_from("<f", buf, pos)[0], pos + 4
    if data_type == 10:
        return _read_f64(buf, pos)
    if data_type == 0x20:
        return _read_string(buf, pos)
    raise ValueError(f"unsupported TDMS property data type: {data_type}")


def parse_tdms_metadata(path: str | Path) -> dict[str, Any]:
    path = Path(path)
    with path.open("rb") as f:
        leadin = f.read(28)
        if len(leadin) != 28:
            raise ValueError(f"file too small to be TDMS: {path}")
        tag, toc, version, next_segment_offset, raw_data_offset = struct.unpack("<4sIIQQ", leadin)
        if tag != b"TDSm":
            raise ValueError(f"not a TDMS file: {path}")
        f.seek(28)
        meta = f.read(raw_data_offset)

    pos = 0
    object_count, pos = _read_u32(meta, pos)
    objects: list[dict[str, Any]] = []
    for _ in range(object_count):
        object_path, pos = _read_string(meta, pos)
        raw_index_len, pos = _read_u32(meta, pos)
        raw_index: dict[str, Any] = {"raw_index_len": raw_index_len}
        if raw_index_len == 0xFFFFFFFF:
            raw_index["kind"] = "no_raw_data"
        elif raw_index_len == 0:
            raw_index["kind"] = "same_as_previous"
        else:
            raw_index["kind"] = "new_raw_data"
            raw_index_end = pos + max(0, raw_index_len - 4)
            if raw_index_end - pos >= 16:
                data_type, pos2 = _read_u32(meta, pos)
                dimension, pos2 = _read_u32(meta, pos2)
                num_values, pos2 = _read_u64(meta, pos2)
                raw_index.update(
                    {
                        "data_type": data_type,
                        "dimension": dimension,
                        "num_values": num_values,
                    }
                )
            pos = raw_index_end

        properties: dict[str, Any] = {}
        prop_count, pos = _read_u32(meta, pos)
        for _prop_idx in range(prop_count):
            name, pos = _read_string(meta, pos)
            data_type, pos = _read_u32(meta, pos)
            value, pos = _read_property_value(meta, pos, data_type)
            properties[name] = value

        objects.append(
            {
                "path": object_path,
                "raw_index": raw_index,
                "properties": properties,
            }
        )

    return {
        "toc": toc,
        "version": version,
        "next_segment_offset": next_segment_offset,
        "raw_data_offset": raw_data_offset,
        "raw_start": 28 + raw_data_offset,
        "objects": objects,
    }


def read_tdms_ch1(
    path: str | Path,
    default_sample_rate: float | None = None,
    channel_number: int = 1,
) -> TdmsCh1ReadResult:
    path = Path(path)
    warnings: list[str] = []
    meta = parse_tdms_metadata(path)
    objects = meta["objects"]

    root_props: dict[str, Any] = {}
    motor_props: dict[str, Any] = {}
    channel_objects: list[dict[str, Any]] = []
    for obj in objects:
        if obj["path"] == "/":
            root_props = obj["properties"]
        elif obj["path"].endswith("'Motor'"):
            motor_props = obj["properties"]
        elif "'ch" in obj["path"].lower():
            channel_objects.append(obj)

    if not channel_objects:
        raise ValueError(f"no channel metadata found in TDMS: {path}")

    channel_objects.sort(key=lambda obj: obj["path"].lower())
    ch1_idx = channel_number - 1
    if ch1_idx < 0 or ch1_idx >= len(channel_objects):
        raise ValueError(f"ch{channel_number} not found in TDMS: {path}")

    ch_obj = channel_objects[ch1_idx]
    ch_props = ch_obj["properties"]
    channel_name = str(ch_props.get("NI_ChannelName") or f"ch{channel_number}")

    sample_rate = motor_props.get("sample_rate_hz")
    if sample_rate is None:
        increment = ch_props.get("wf_increment")
        if increment:
            sample_rate = 1.0 / float(increment)
    if sample_rate is None:
        if default_sample_rate is None:
            raise ValueError(
                f"sample rate missing in TDMS metadata; pass --default-sample-rate: {path}"
            )
        sample_rate = float(default_sample_rate)
        warnings.append("used_default_sample_rate")
    sample_rate = float(sample_rate)

    channel_count = len(channel_objects)
    raw_start = int(meta["raw_start"])
    next_segment_offset = int(meta["next_segment_offset"])
    raw_data_offset = int(meta["raw_data_offset"])
    raw_bytes_from_header = max(0, next_segment_offset - raw_data_offset)
    file_size = path.stat().st_size
    available_raw_bytes = max(0, file_size - raw_start)
    raw_bytes = min(raw_bytes_from_header, available_raw_bytes) if raw_bytes_from_header else available_raw_bytes
    if raw_bytes < available_raw_bytes:
        warnings.append("ignored_bytes_after_first_segment")

    bytes_per_value = 8
    usable_raw_bytes = raw_bytes - (raw_bytes % (channel_count * bytes_per_value))
    if usable_raw_bytes != raw_bytes:
        warnings.append("truncated_partial_raw_scan")

    raw = np.memmap(
        path,
        dtype="<f8",
        mode="r",
        offset=raw_start,
        shape=(usable_raw_bytes // bytes_per_value,),
    )
    if raw.size == 0:
        raise ValueError(f"empty TDMS raw data: {path}")
    point_count = raw.size // channel_count
    data = np.array(raw.reshape(point_count, channel_count)[:, ch1_idx], dtype=np.float64, copy=True)
    data = np.nan_to_num(data, copy=False)

    declared_count = ch_props.get("sample_count") or ch_obj["raw_index"].get("num_values")
    if declared_count is not None and int(declared_count) != point_count:
        warnings.append(f"declared_sample_count_{declared_count}_actual_{point_count}")

    return TdmsCh1ReadResult(
        path=path,
        data=data,
        sample_rate=sample_rate,
        channel_name=channel_name,
        channel_count=channel_count,
        point_count=point_count,
        raw_offset=raw_start,
        raw_bytes=usable_raw_bytes,
        properties={**root_props, **motor_props},
        channel_properties=ch_props,
        warnings=warnings,
    )


def read_tdms_ch1_array(
    path: str | Path,
    default_sample_rate: float | None = None,
) -> tuple[np.ndarray, float, str]:
    result = read_tdms_ch1(path, default_sample_rate=default_sample_rate)
    return result.data, result.sample_rate, result.channel_name
