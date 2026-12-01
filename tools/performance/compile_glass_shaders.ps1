param([string]$Root = (Resolve-Path "$PSScriptRoot/../..").Path)
$ErrorActionPreference='Stop'
$kits=Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$compiler=Get-ChildItem -LiteralPath (Join-Path $kits 'bin') -Directory | Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'x64/fxc.exe' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if(!$compiler){throw 'Windows SDK fxc.exe is required to build the GPU materials'}
$version=Split-Path (Split-Path (Split-Path $compiler -Parent) -Parent) -Leaf
$includes=Join-Path $kits "Include/$version/um"
$directory=Join-Path $Root 'windows/winui3/src/OmniDownloader.WinUI/Assets/Shaders'
foreach($name in 'RealtimeHalftone') {
 $source=Join-Path $directory "$name.hlsl"
 $library=Join-Path ([IO.Path]::GetTempPath()) "$name-$PID.fxlib"
 try {
  & $compiler $source /nologo /T lib_4_0_level_9_3_ps_only /D D2D_FUNCTION /D D2D_ENTRY=main /Fl $library /I $includes
  if($LASTEXITCODE){throw "Shader library failed: $name"}
  & $compiler $source /nologo /O3 /T ps_4_0_level_9_3 /D D2D_FULL_SHADER /D D2D_ENTRY=main /E main /setprivate $library /Fo (Join-Path $directory "$name.bin") /I $includes
  if($LASTEXITCODE){throw "Shader compilation failed: $name"}
 } finally {if(Test-Path -LiteralPath $library){Remove-Item -LiteralPath $library}}
}
& $compiler (Join-Path $directory 'BackgroundDifference.hlsl') /nologo /O3 /T cs_5_0 /E main /Fo (Join-Path $directory 'BackgroundDifference.bin')
if($LASTEXITCODE){throw 'GPU background change detector compilation failed'}
