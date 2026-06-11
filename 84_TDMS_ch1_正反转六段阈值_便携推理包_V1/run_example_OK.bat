@echo off
setlocal
cd /d "%~dp0"
python infer_tdms_ch1_pair_six_band.py ".\example_tdms\OK0604-03_正转.tdms" ".\example_tdms\OK0604-03_反转.tdms" --output-csv ".\outputs\example_OK_result.csv"
pause
