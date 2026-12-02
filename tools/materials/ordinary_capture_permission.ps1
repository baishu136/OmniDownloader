param([Parameter(Mandatory=$true)][string]$Metadata,[Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference='Stop'
$meta=Get-Content -LiteralPath $Metadata -Raw|ConvertFrom-Json
if((Split-Path ([IO.Path]::GetFullPath($meta.state)) -Parent).TrimEnd('\')-ne ([IO.Path]::GetFullPath((Join-Path $meta.root '.local/performance'))).TrimEnd('\')){throw 'Only an isolated profile is allowed'}
if((Get-Process -Id $meta.clientPid).Path-ne $meta.executable){throw 'Owned executable mismatch'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CapturePermissionNative {
 [DllImport("user32.dll")]public static extern bool GetWindowDisplayAffinity(IntPtr h,out uint value);
}
'@
$main=[System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$meta.hwnd)
$nav=$main.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'NavSettings'))
$nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 250
$heading=$main.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,'允许实时黑白半调采样'))
if(!$heading){throw 'Capture permission heading missing'}
$toggles=$main.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::IsTogglePatternAvailableProperty,$true))
$target=@($toggles|Sort-Object {[Math]::Abs($_.Current.BoundingRectangle.Y-$heading.Current.BoundingRectangle.Y)})[0]
if([Math]::Abs($target.Current.BoundingRectangle.Y-$heading.Current.BoundingRectangle.Y)-gt 160){throw 'No unambiguous permission control'}
$pattern=$target.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
$initial=$pattern.Current.ToggleState
$path=Join-Path $meta.state 'winui_state.json';$before=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json
if(!$before.HalftoneCaptureAuthorized-or $before.BackdropStyle-ne 'halftone'){throw 'Expected an already authorized half-tone profile'}
try {
 $pattern.Toggle();Start-Sleep -Milliseconds 700
 $denied=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json
 if($denied.HalftoneCaptureAuthorized){throw 'The selected control was not the permission switch'}
 [uint32]$off=0;[CapturePermissionNative]::GetWindowDisplayAffinity([IntPtr]$meta.hwnd,[ref]$off)|Out-Null
 if($off-ne 0){throw 'Revoked capture retained self-exclusion'}
 if($denied.BackdropStyle-ne $before.BackdropStyle-or $denied.Theme-ne $before.Theme){throw 'Permission revoke overwrote material or theme'}
 $pattern.Toggle();Start-Sleep -Milliseconds 1100
 $restored=Get-Content -LiteralPath $path -Raw|ConvertFrom-Json
 [uint32]$on=0;[CapturePermissionNative]::GetWindowDisplayAffinity([IntPtr]$meta.hwnd,[ref]$on)|Out-Null
 if(!$restored.HalftoneCaptureAuthorized-or $on-ne 17-or $restored.BackdropStyle-ne $before.BackdropStyle-or $restored.Theme-ne $before.Theme){throw 'Permission restore failed or changed preferences'}
 @{revokedStopsCapture=$true;reauthorizedExcludesWindows=$true;materialAndThemePreserved=$true;nativeToggleUsed=$true}|ConvertTo-Json|Set-Content -LiteralPath $Output -Encoding utf8
} finally {
 if($pattern.Current.ToggleState-ne $initial){$pattern.Toggle()}
}
