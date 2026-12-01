param([Parameter(Mandatory=$true)][int]$ClientPid, [Parameter(Mandatory=$true)][string]$Output, [switch]$CloseClient, [switch]$Resize, [switch]$KeepOpen, [ValidateSet('blank','title','icon')][string]$DragArea='blank')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class MiniDragInput {
 [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint id);
 [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
 [DllImport("user32.dll",EntryPoint="GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h,int index);
 [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int width,int height,uint flags);
 [DllImport("user32.dll")] public static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr extra);
 [DllImport("user32.dll")] public static extern int GetSystemMetrics(int id);
 public static void MoveTo(int x,int y) {
  var left=GetSystemMetrics(76);var top=GetSystemMetrics(77);
  var width=GetSystemMetrics(78);var height=GetSystemMetrics(79);
  mouse_event(0xC001,(uint)((long)(x-left)*65535/(width-1)),(uint)((long)(y-top)*65535/(height-1)),0,UIntPtr.Zero);
 }
}
'@
$process=Get-Process -Id $ClientPid
$condition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'TitleMiniModeBtn')
$owner=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$ClientPid)
$main=$null;$button=$null
foreach($candidate in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owner)) {
 if($candidate.Current.ClassName -ne 'WinUIDesktopWin32WindowClass'){continue}
 $button=$candidate.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
 if($button){$main=$candidate;break}
}
if($null -eq $button){throw 'Owned main window mini button unavailable'}
$mainBefore=$main.Current.BoundingRectangle
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep -Milliseconds 600
$owner=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$ClientPid)
$windows=[System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owner)
$mini=@($windows | Where-Object { $_.Current.NativeWindowHandle -ne $main.Current.NativeWindowHandle -and $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window })[0]
if($null -eq $mini){throw 'No owned mini window'}
$handle=[IntPtr]$mini.Current.NativeWindowHandle
[MiniDragInput]::SetForegroundWindow($handle) | Out-Null
Start-Sleep -Milliseconds 100
if([MiniDragInput]::GetForegroundWindow() -ne $handle){throw 'Owned mini is not foreground'}
$before=$mini.Current.BoundingRectangle
$scale=[MiniDragInput]::GetDpiForWindow($handle)/96.0
$dragX=switch($DragArea){'icon'{22};'title'{100};default{190}}
$x=[int]($before.X+$dragX*$scale);$y=[int]($before.Y+21*$scale)
$point=[MiniDragInput+Point]::new();$point.X=$x;$point.Y=$y
[uint32]$targetOwner=0
[MiniDragInput]::GetWindowThreadProcessId([MiniDragInput]::WindowFromPoint($point),[ref]$targetOwner) | Out-Null
if($targetOwner -ne $ClientPid){throw 'Drag hit would target a foreign process'}
try {
 [MiniDragInput]::MoveTo($x,$y)
 [MiniDragInput]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
 Start-Sleep -Milliseconds 50
 foreach($step in 1..12){[MiniDragInput]::MoveTo($x+5*$step,$y+3*$step);Start-Sleep -Milliseconds 16}
} finally { [MiniDragInput]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
Start-Sleep -Milliseconds 200
$after=$mini.Current.BoundingRectangle
$mainAfter=$main.Current.BoundingRectangle
$result=@{clientPid=$ClientPid;hwnd=$handle.ToInt64();dragArea=$DragArea;scale=$scale;before=@($before.X,$before.Y,$before.Width,$before.Height);after=@($after.X,$after.Y,$after.Width,$after.Height);moved=([Math]::Abs($after.X-$before.X) -gt 20);mainBefore=@($mainBefore.X,$mainBefore.Y,$mainBefore.Width,$mainBefore.Height);mainAfter=@($mainAfter.X,$mainAfter.Y,$mainAfter.Width,$mainAfter.Height);mainUnchanged=($mainBefore -eq $mainAfter)}
if($Resize) {
 $resizeResults=@()
 foreach($edge in @('left','right','top','bottom','top-left','top-right','bottom-left','bottom-right')) {
  [MiniDragInput]::SetWindowPos($handle,[IntPtr]::Zero,300,250,735,550,0x14) | Out-Null
  Start-Sleep -Milliseconds 100
  $rect=$mini.Current.BoundingRectangle
  $cx=[int]($rect.X+$rect.Width/2);$cy=[int]($rect.Y+$rect.Height/2)
  $dx=0;$dy=0
  if($edge.Contains('left')){$cx=[int]$rect.X+3;$dx=-36}
  if($edge.Contains('right')){$cx=[int]$rect.Right-3;$dx=36}
  if($edge.Contains('top')){$cy=[int]$rect.Y+3;$dy=-28}
  if($edge.Contains('bottom')){$cy=[int]$rect.Bottom-3;$dy=28}
  $point.X=$cx;$point.Y=$cy
  [MiniDragInput]::GetWindowThreadProcessId([MiniDragInput]::WindowFromPoint($point),[ref]$targetOwner) | Out-Null
  if($targetOwner -ne $ClientPid){throw 'Resize hit would target a foreign process'}
  try {
   [MiniDragInput]::MoveTo($cx,$cy)
   [MiniDragInput]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
   Start-Sleep -Milliseconds 50
   foreach($step in 1..12){[MiniDragInput]::MoveTo($cx+[int]($dx*$step/12),$cy+[int]($dy*$step/12));Start-Sleep -Milliseconds 16}
  }finally{[MiniDragInput]::mouse_event(4,0,0,0,[UIntPtr]::Zero)}
  Start-Sleep -Milliseconds 100
  $end=$mini.Current.BoundingRectangle
  $resizeResults+=@{edge=$edge;widthDelta=$end.Width-$rect.Width;heightDelta=$end.Height-$rect.Height;changed=($end.Width-ne$rect.Width-or$end.Height-ne$rect.Height)}
 }
 $result.resize=$resizeResults
}
$pinCondition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,'PinButton')
$pin=$mini.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$pinCondition)
if($pin) {
 $pinBefore=[MiniDragInput]::GetWindowLongPtr($handle,-20).ToInt64() -band 8
 $mainPin=[MiniDragInput]::GetWindowLongPtr([IntPtr]$main.Current.NativeWindowHandle,-20).ToInt64() -band 8
 $origin=$mini.Current.BoundingRectangle
 foreach($click in 1..2) {
  $bounds=$pin.Current.BoundingRectangle
  $point.X=[int]($bounds.X+$bounds.Width/2);$point.Y=[int]($bounds.Y+$bounds.Height/2)
  [MiniDragInput]::GetWindowThreadProcessId([MiniDragInput]::WindowFromPoint($point),[ref]$targetOwner) | Out-Null
  if($targetOwner -ne $ClientPid){throw 'Pin hit would target a foreign process'}
  [MiniDragInput]::MoveTo($point.X,$point.Y)
  [MiniDragInput]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
  [MiniDragInput]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
  Start-Sleep -Milliseconds 120
  if($click -eq 1){$pinAfter=[MiniDragInput]::GetWindowLongPtr($handle,-20).ToInt64() -band 8}
 }
 $end=$mini.Current.BoundingRectangle
 $result.pinButtonPassthrough=($pinBefore -ne $pinAfter -and $end.X -eq $origin.X -and $end.Y -eq $origin.Y -and ([MiniDragInput]::GetWindowLongPtr([IntPtr]$main.Current.NativeWindowHandle,-20).ToInt64() -band 8) -eq $mainPin)
}
$result | ConvertTo-Json | Set-Content -LiteralPath $Output -Encoding utf8
if(!$KeepOpen){$mini.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()}
if($CloseClient){& "$PSScriptRoot/native_client_exit.ps1" -ClientPid $ClientPid}
$result | ConvertTo-Json -Compress
