param([Parameter(Mandatory=$true)][string]$Metadata,[Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference='Stop'
$taskMeta=Get-Content -LiteralPath $Metadata -Raw | ConvertFrom-Json
$taskExpectedParent=[IO.Path]::GetFullPath((Join-Path $taskMeta.root '.local/performance')).TrimEnd('\')
if((Split-Path ([IO.Path]::GetFullPath($taskMeta.state)) -Parent).TrimEnd('\') -ne $taskExpectedParent){throw 'Only a fresh isolated test profile is allowed'}
$clientPid=[int]$taskMeta.clientPid
if((Get-Process -Id $clientPid).Path -ne $taskMeta.executable){throw 'Owned client path mismatch'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class PaperUiCapture {
 [DllImport("user32.dll")] public static extern bool GetWindowDisplayAffinity(IntPtr window,out uint affinity);
}
'@
function ById($parent,$id){$parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))}
$owner=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$clientPid)
$main=$null
for($attempt=0;$attempt -lt 100 -and !$main;$attempt++){
 foreach($candidate in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owner)){
  if(ById $candidate 'NavSettings'){$main=$candidate;break}
 }
 if(!$main){Start-Sleep -Milliseconds 100}
}
if(!$main){throw 'Owned main UI not ready'}
$statePath=Join-Path $taskMeta.state 'winui_state.json'
$state=Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
if($state.BackdropStyle -ne 'halftone' -or $state.Theme -ne 'dark'){throw 'Expected a migrated legacy preference and dark saved theme'}
$toggle=ById $main 'TitleThemeToggleBtn'
$toggle.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke();Start-Sleep -Milliseconds 400
if((Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).Theme -ne 'light'){throw 'Paper toolbar did not switch the saved preference to light'}
$toggle.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke();Start-Sleep -Milliseconds 400
if((Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).Theme -ne 'dark'){throw 'Paper toolbar did not switch back to dark'}
(ById $main 'NavSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 300
$combo=ById $main 'BackdropStyleCombo';$expand=$combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
$expand.Expand();Start-Sleep -Milliseconds 150
$items=$combo.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem))
$names=@($items | ForEach-Object {$_.Current.Name})
if($items.Count -ne 5 -or @($names | Where-Object {$_ -match '彩色半调|Color Halftone'}).Count){throw 'Expected exactly five choices without color halftone'}
$items[4].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();$expand.Collapse();Start-Sleep -Milliseconds 650
[uint32]$affinity=0
[PaperUiCapture]::GetWindowDisplayAffinity([IntPtr]$main.Current.NativeWindowHandle,[ref]$affinity)|Out-Null
if($affinity -ne 17){throw 'Live sampling did not survive the native settings popup'}
if(Test-Path -LiteralPath (Join-Path $taskMeta.state 'winui_crash.log')){throw 'Unexpected exception log in fresh profile'}
@{legacyPreferenceMigrated=$true;savedThemeTogglePassed=$true;fiveChoices=$names;captureAffinity=$affinity} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $Output -Encoding utf8
$names | ConvertTo-Json -Compress
