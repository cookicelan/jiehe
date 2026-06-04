@echo off
if "%~1"=="" (
  echo Usage: run_infer.bat "D:\path\file.tdms"
  exit /b 1
)
python "%~dp0tdms_ch1_stft_rtdetr_full_pipeline.py" "%~1" --output-dir "%~dp0outputs"
