@echo off
setlocal
cd /d "%~dp0"
python -c "import torch,torchvision; print(torch.__version__, torchvision.__version__)"
if errorlevel 1 (
  python -m pip install torch==2.11.0 torchvision==0.26.0 --index-url https://download.pytorch.org/whl/cpu
  if errorlevel 1 goto failed
)
python -m pip install Pillow matplotlib nptdms soundfile openpyxl scipy numpy
if errorlevel 1 goto failed
python -c "import torch,torchvision,nptdms,numpy,scipy,matplotlib,openpyxl,soundfile; print('DETR dependencies ready. CUDA:', torch.cuda.is_available())"
if errorlevel 1 goto failed
echo DETR environment check passed. Restart the application.
pause
exit /b 0
:failed
echo DETR dependency setup failed. See the error above.
pause
exit /b 1
