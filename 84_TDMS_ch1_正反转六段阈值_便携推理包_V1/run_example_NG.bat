@echo off
setlocal
cd /d "%~dp0"
python infer_tdms_ch1_pair_six_band.py ".\example_tdms\NG209_正转.tdms" ".\example_tdms\NG209_反转.tdms" --output-csv ".\outputs\example_NG_result.csv"
pause
