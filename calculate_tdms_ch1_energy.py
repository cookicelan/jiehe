#!/usr/bin/env python
from __future__ import annotations

import argparse
import csv
from pathlib import Path

import numpy as np
from nptdms import TdmsFile


# 直接在这里填写你的 TDMS 文件夹路径，然后点击 VSCode 右上角三角按钮运行。
TDMS_FOLDER = r"E:\李\BRC公司记录\公司安排\捷和电机测试\2026-6-4采集"

# 是否递归搜索子文件夹。True 表示搜索所有子文件夹，False 表示只搜索当前文件夹。
RECURSIVE = False

# 结果 CSV 保存路径。留空则默认保存到 TDMS_FOLDER 下的 tdms_ch1_energy.csv。
OUTPUT_CSV = r"E:\李\BRC公司记录\公司安排\捷和电机测试\2026-6-4采集\tdms_ch1_energy.csv"


def find_first_channel(tdms: TdmsFile):
    for group in tdms.groups():
        for channel in group.channels():
            return group.name, channel.name, channel[:]
    raise RuntimeError("TDMS 文件中没有找到任何通道")


def calc_energy(tdms_path: Path) -> tuple[str, str, int, float]:
    with TdmsFile.open(tdms_path) as tdms:
        group_name, channel_name, data = find_first_channel(tdms)

    values = np.asarray(data, dtype=np.float64).ravel()
    energy = float(np.sum(values * values))
    return group_name, channel_name, int(values.size), energy


def main() -> int:
    parser = argparse.ArgumentParser(description="计算指定文件夹下 TDMS 数据第一个通道的总能量 sum(x^2)。")
    parser.add_argument("folder", type=Path, nargs="?", default=None, help="包含 TDMS 文件的文件夹")
    parser.add_argument("--recursive", action="store_true", help="递归搜索子文件夹")
    parser.add_argument("--output", type=Path, default=None, help="输出 CSV 路径，默认保存到输入文件夹")
    args = parser.parse_args()

    folder = args.folder or Path(TDMS_FOLDER)
    recursive = args.recursive or RECURSIVE
    if not folder.is_dir():
        raise SystemExit(f"文件夹不存在：{folder}")

    tdms_files = sorted(folder.rglob("*.tdms") if recursive else folder.glob("*.tdms"))
    if not tdms_files:
        raise SystemExit(f"没有找到 TDMS 文件：{folder}")

    output_csv = args.output or (Path(OUTPUT_CSV) if OUTPUT_CSV.strip() else folder / "tdms_ch1_energy.csv")
    output_csv.parent.mkdir(parents=True, exist_ok=True)

    rows = []
    for tdms_path in tdms_files:
        try:
            group_name, channel_name, sample_count, energy = calc_energy(tdms_path)
            rows.append([str(tdms_path), group_name, channel_name, sample_count, energy, ""])
            print(f"OK  {tdms_path.name}  CH1总能量={energy:.12g}")
        except Exception as ex:
            rows.append([str(tdms_path), "", "", 0, "", str(ex)])
            print(f"FAIL {tdms_path.name}  {ex}")

    with output_csv.open("w", newline="", encoding="utf-8-sig") as f:
        writer = csv.writer(f)
        writer.writerow(["文件路径", "组名", "通道名", "采样点数", "第一个通道总能量_sum_x2", "错误信息"])
        writer.writerows(rows)

    print(f"\n结果已保存：{output_csv}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
