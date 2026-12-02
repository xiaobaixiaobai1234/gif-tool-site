@echo off
chcp 65001 >nul
cd /d "%~dp0desktop"
echo.
echo   Rebuilding GIF recorder...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "build.ps1"
echo.
if exist "%~dp0GIF录制器.exe" (
  echo   Done. New EXE:
  dir "%~dp0GIF录制器.exe" | find "GIF"
) else (
  echo   FAILED. See error above.
)
echo.
echo   Press any key to close...
pause >nul
