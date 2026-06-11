@echo off
setlocal
cd /d "%~dp0"
python -m pip install --upgrade pip
python -m pip install --target "%~dp0vendor" -r "%~dp0requirements.txt"
echo.
echo Done. Dependencies were installed into "%~dp0vendor".
pause
