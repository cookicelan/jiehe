@echo off
chcp 65001 >nul
REM 把下面两个路径改成你的 TDMS 文件路径。
python infer_tdms_ch1_pair_six_band.py "正转.tdms" "反转.tdms" --output-csv outputs\result.csv --output-feature-csv outputs\features.csv
pause
