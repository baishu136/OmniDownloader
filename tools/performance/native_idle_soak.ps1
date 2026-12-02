param([Parameter(Mandatory=$true)][int]$ClientPid,[Parameter(Mandatory=$true)][string]$Output,[int]$StageSeconds=30,[int]$HiddenSeconds=0)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class NativeIdleWindows {
 [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window,int command);
 [DllImport("user32.dll")] public static extern bool GetWindowDisplayAffinity(IntPtr window,out uint affinity);
}
'@
$condition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$ClientPid)
$windows=@([System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$condition) | Where-Object {$_.Current.ClassName -eq 'WinUIDesktopWin32WindowClass'})
if($windows.Count -ne 2){throw 'Expected one owned main and one owned mini window'}
$handles=@($windows | ForEach-Object {[IntPtr]$_.Current.NativeWindowHandle})
$samples=@();$phases=@()
try {
 foreach($stage in @('visible','minimized','hidden','restored')) {
  $command=switch($stage){'minimized'{6};'hidden'{0};default{1}}
  foreach($handle in $handles){[NativeIdleWindows]::ShowWindow($handle,$command)|Out-Null}
  Start-Sleep -Seconds 1
  $process=Get-Process -Id $ClientPid;$startCpu=$process.TotalProcessorTime.TotalMilliseconds;$clock=[Diagnostics.Stopwatch]::StartNew()
  for($second=0;$second -lt $(if($stage -eq 'hidden' -and $HiddenSeconds -gt 0){$HiddenSeconds}else{$StageSeconds});$second++) {
   $process.Refresh();$samples+=@{stage=$stage;elapsedMs=$clock.Elapsed.TotalMilliseconds;cpuMs=$process.TotalProcessorTime.TotalMilliseconds;privateMiB=$process.PrivateMemorySize64/1MB;workingMiB=$process.WorkingSet64/1MB}
   Start-Sleep -Seconds 1
  }
  $affinities=@(foreach($handle in $handles){[uint32]$affinity=0;[NativeIdleWindows]::GetWindowDisplayAffinity($handle,[ref]$affinity)|Out-Null;$affinity})
  $process.Refresh();$phases+=@{stage=$stage;elapsedMs=$clock.Elapsed.TotalMilliseconds;cpuMs=$process.TotalProcessorTime.TotalMilliseconds-$startCpu;privateMiB=$process.PrivateMemorySize64/1MB;captureAffinities=$affinities}
 }
} finally {
 foreach($handle in $handles){[NativeIdleWindows]::ShowWindow($handle,1)|Out-Null}
 @{clientPid=$ClientPid;windows=2;phases=$phases;samples=$samples} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Output -Encoding utf8
}
$phases | ConvertTo-Json -Compress
