param([Parameter(Mandatory=$true)][string]$Metadata,[Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference='Stop'
$meta=Get-Content -LiteralPath $Metadata -Raw|ConvertFrom-Json
$expected=[IO.Path]::GetFullPath((Join-Path $meta.root '.local/performance')).TrimEnd('\')
if((Split-Path ([IO.Path]::GetFullPath($meta.state)) -Parent).TrimEnd('\') -ne $expected){throw 'Only isolated data is allowed'}
if((Get-Process -Id $meta.clientPid).Path -ne $meta.executable){throw 'Executable ownership mismatch'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;using System.Runtime.InteropServices;using System.Text;
public static class FocusCasesNative {
 [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
 [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int height,uint flags);
 [DllImport("user32.dll")] public static extern void keybd_event(byte key,byte scan,uint flags,UIntPtr extra);
 [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
 [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h,StringBuilder text,int count);
 [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,uint d,UIntPtr e);
 [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h,uint m,IntPtr w,IntPtr l,uint f,uint ms,out IntPtr result);
}
'@
function ById($parent,$id){$parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))}
$main=[System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$meta.hwnd)
$results=[Collections.Generic.List[object]]::new()
function Record($stage,$style){
 $r=[IntPtr]::Zero;$sw=[Diagnostics.Stopwatch]::StartNew()
 if([FocusCasesNative]::SendMessageTimeout([IntPtr]$meta.hwnd,0,[IntPtr]::Zero,[IntPtr]::Zero,2,1500,[ref]$r)-eq [IntPtr]::Zero){throw 'UI did not respond'}
 $results.Add(@{stage=$stage;style=$style;foreground=[FocusCasesNative]::GetForegroundWindow().ToInt64();messageMs=$sw.Elapsed.TotalMilliseconds;mainVisible=[FocusCasesNative]::IsWindowVisible([IntPtr]$meta.hwnd);mainMinimized=[FocusCasesNative]::IsIconic([IntPtr]$meta.hwnd)})
}
function FocusOwned([IntPtr]$handle){
 $owner=[uint32]0;[FocusCasesNative]::GetWindowThreadProcessId($handle,[ref]$owner)|Out-Null
 if($owner -ne $meta.clientPid){throw 'Foreign focus target rejected'}
 [FocusCasesNative]::SetForegroundWindow($handle)|Out-Null;Start-Sleep -Milliseconds 60
 if([FocusCasesNative]::GetForegroundWindow()-ne $handle){throw 'Requested owned window did not receive actual focus'}
}
function Key([byte]$key,[bool]$up=$false){[FocusCasesNative]::keybd_event($key,0,$(if($up){2}else{0}),[UIntPtr]::Zero)}
function ShellCase([string]$name,[string]$style){
 FocusOwned ([IntPtr]$meta.hwnd)
 switch($name){
  'start' {Key 0x5b;Key 0x5b $true}
  'action-center' {Key 0x5b;Key 0x41;Key 0x41 $true;Key 0x5b $true}
  'alt-tab' {Key 0x12;Key 0x09;Key 0x09 $true;Key 0x12 $true}
 }
 Start-Sleep -Milliseconds 400
 if([FocusCasesNative]::GetForegroundWindow()-eq [IntPtr]$meta.hwnd){throw "$name did not deactivate the main window"}
 Record $name $style
 Key 0x1b;Key 0x1b $true;Start-Sleep -Milliseconds 150
 FocusOwned ([IntPtr]$meta.hwnd)
}
try {
 (ById $main 'TitleMiniModeBtn').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke();Start-Sleep -Milliseconds 400
 $ownerCondition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,[int]$meta.clientPid)
 $mini=@([System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$ownerCondition)|Where-Object {$_.Current.ClassName -eq 'WinUIDesktopWin32WindowClass' -and $_.Current.NativeWindowHandle -ne $meta.hwnd})[0]
 if(!$mini){throw 'Independent mini window unavailable'}
 $miniHandle=[IntPtr]$mini.Current.NativeWindowHandle
 (ById $main 'NavSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 250
 $combo=ById $main 'BackdropStyleCombo';$theme=(ById $main 'TitleThemeToggleBtn').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
 $styles=@('auto','solid','acrylic','aero','halftone')
 foreach($i in 0..4){
  $expand=$combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern);$expand.Expand()
  $items=$combo.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem))
  if($items.Count-ne 5){throw 'Expected five materials'}
  $items[$i].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();$expand.Collapse();Start-Sleep -Milliseconds 400
  for($j=0;$j-lt 10;$j++){FocusOwned ([IntPtr]$meta.hwnd);Record 'main-focus' $styles[$i];FocusOwned $miniHandle;Record 'mini-focus' $styles[$i]}
  # InvokePattern may focus its button as part of normal UI automation. Record
  # the actual foreground instead of assuming it stayed on the mini window;
  # the other window must still receive the shared theme/material correctly.
  $theme.Invoke();Start-Sleep -Milliseconds 250
  Record 'dual-theme-change' $styles[$i]
  $theme.Invoke();Start-Sleep -Milliseconds 250
  foreach($case in @('start','action-center','alt-tab')){ShellCase $case $styles[$i]}
 }
 # Only click the desktop if its shell window really owns this point.
 $point=[FocusCasesNative+Point]::new();$point.X=2;$point.Y=2
 $desktop=[FocusCasesNative]::WindowFromPoint($point);$class=[Text.StringBuilder]::new(256);[FocusCasesNative]::GetClassName($desktop,$class,256)|Out-Null
 if($class.ToString()-in @('WorkerW','Progman','SHELLDLL_DefView')){
  $old=[FocusCasesNative+Point]::new();[FocusCasesNative]::GetCursorPos([ref]$old)|Out-Null
  try{[FocusCasesNative]::SetCursorPos(2,2)|Out-Null;[FocusCasesNative]::mouse_event(2,0,0,0,[UIntPtr]::Zero);[FocusCasesNative]::mouse_event(4,0,0,0,[UIntPtr]::Zero);Start-Sleep -Milliseconds 300;Record 'desktop-click' 'halftone'}finally{[FocusCasesNative]::SetCursorPos($old.X,$old.Y)|Out-Null}
 }else{$results.Add(@{stage='desktop-click-unavailable';reason='Another window owns the test point'})}
 $results.Add(@{stage='complete';focusRoundTrips=50;dual=$true})
} finally {$results|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Output -Encoding utf8}
