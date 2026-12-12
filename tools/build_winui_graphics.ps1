param([Parameter(Mandatory=$true)][string]$Root,[Parameter(Mandatory=$true)][string]$Output,[Parameter(Mandatory=$true)][string]$Win2DInclude)
$ErrorActionPreference='Stop'
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$installation=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if(!$installation){throw 'Visual Studio C++ x64 build tools are required for the native graphics bridge'}
$setup=Join-Path $installation 'VC/Auxiliary/Build/vcvars64.bat'
$directory=Split-Path $Output -Parent
New-Item -ItemType Directory -Force -Path $directory | Out-Null
$source=Join-Path $Root 'windows/winui3/src/OmniDownloader.WinUI/Native/CompositionImage.cpp'
$difference=Join-Path $Root 'windows/winui3/src/OmniDownloader.WinUI/Native/BackgroundDifference.cpp'
$batch=Join-Path $directory 'build-native.cmd'
$body=@"
@echo off
chcp 65001 >nul
call "$setup" >nul
chcp 65001 >nul
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++17 /EHsc /utf-8 /O2 /MT /c /I"$Win2DInclude" "$source" /Fo"$directory\CompositionImage.obj"
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++17 /EHsc /utf-8 /O2 /MT /c /I"$Win2DInclude" "$difference" /Fo"$directory\BackgroundDifference.obj"
if errorlevel 1 exit /b 1
cl.exe /nologo /std:c++17 /EHsc /utf-8 /O2 /MT /c /I"$Root\windows\build\media-x64\include" "$Root\windows\winui3\src\OmniDownloader.WinUI\Native\MpvSwapChainHost.cpp" /Fo"$directory\MpvSwapChainHost.obj"
if errorlevel 1 exit /b 1
link.exe "$directory\MpvSwapChainHost.obj" dxgi.lib /nologo /DLL /OUT:"$Output" "$directory\CompositionImage.obj" "$directory\BackgroundDifference.obj" windowsapp.lib d2d1.lib d3d11.lib windowscodecs.lib ole32.lib /IMPLIB:"$directory\OmniGraphics.lib"
"@
[IO.File]::WriteAllText($batch, $body.Replace("`r`n","`n").Replace("`n","`r`n"), [Text.UTF8Encoding]::new($false))
& $env:ComSpec /d /c $batch
if($LASTEXITCODE){throw 'Native graphics bridge compilation failed'}
