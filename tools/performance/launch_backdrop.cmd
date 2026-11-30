@echo off
setlocal
set "OMNI_BACKDROP_ROOT=%~dp0..\.."
"%OMNI_BACKDROP_ROOT%\.venv\Scripts\pythonw.exe" "%~dp0launch_isolated.py" --root "%OMNI_BACKDROP_ROOT%" --client "%OMNI_BACKDROP_ROOT%\windows\build\backdrop-release\OmniDownloader_WinUI.exe"
