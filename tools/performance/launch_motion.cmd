@echo off
setlocal
set "OMNI_MOTION_ROOT=%~dp0..\.."
"%OMNI_MOTION_ROOT%\.venv\Scripts\pythonw.exe" "%~dp0launch_isolated.py" --root "%OMNI_MOTION_ROOT%" --client "%OMNI_MOTION_ROOT%\windows\build\motion-release\OmniDownloader_WinUI.exe"
