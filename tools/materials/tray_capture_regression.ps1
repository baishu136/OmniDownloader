param([Parameter(Mandatory=$true)][string]$Metadata,[Parameter(Mandatory=$true)][string]$Output,[int]$Cycles=3,[switch]$RequireResume)
$ErrorActionPreference='Stop'
$meta=Get-Content -LiteralPath $Metadata -Raw|ConvertFrom-Json
$expected=[IO.Path]::GetFullPath((Join-Path $meta.root '.local/performance')).TrimEnd('\')
if((Split-Path ([IO.Path]::GetFullPath($meta.state)) -Parent).TrimEnd('\') -ne $expected){throw 'Only isolated data is allowed'}
if((Get-Process -Id $meta.clientPid).Path -ne $meta.executable){throw 'Executable ownership mismatch'}
$preferences=Get-Content -LiteralPath (Join-Path $meta.state 'winui_state.json') -Raw|ConvertFrom-Json
if($preferences.BackdropStyle-ne 'halftone'-or !$preferences.HalftoneCaptureAuthorized){throw 'This test requires the selected halftone material and explicit capture authorization'}
Add-Type @'
using System;using System.Text;using System.Runtime.InteropServices;
public static class TrayCaptureNative {
 public delegate bool Visit(IntPtr h,IntPtr p);
 [DllImport("user32.dll")] public static extern bool EnumWindows(Visit callback,IntPtr p);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h,StringBuilder text,int count);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint msg,IntPtr w,IntPtr l);
 [DllImport("user32.dll",SetLastError=true)] public static extern bool GetWindowDisplayAffinity(IntPtr h,out uint a);
 public static IntPtr Find(uint owner,string prefix,bool visible){IntPtr result=IntPtr.Zero;EnumWindows((h,p)=>{uint actual;GetWindowThreadProcessId(h,out actual);var name=new StringBuilder(256);GetClassName(h,name,256);if(actual==owner&&name.ToString().StartsWith(prefix)&&(!visible||IsWindowVisible(h))){result=h;return false;}return true;},IntPtr.Zero);return result;}
 public static void Cancel(uint owner){EnumWindows((h,p)=>{uint actual;GetWindowThreadProcessId(h,out actual);if(actual==owner)PostMessage(h,0x001f,IntPtr.Zero,IntPtr.Zero);return true;},IntPtr.Zero);}
}
'@
$tray=[TrayCaptureNative]::Find([uint32]$meta.clientPid,'OmniWinUITrayHost_',$false)
if($tray-eq [IntPtr]::Zero){throw 'Owned tray unavailable'}
$result=[Collections.Generic.List[object]]::new()
try {
 foreach($i in 1..$Cycles){
  [uint32]$before=0;[TrayCaptureNative]::GetWindowDisplayAffinity([IntPtr]$meta.hwnd,[ref]$before)|Out-Null
  [TrayCaptureNative]::PostMessage($tray,0x8001,[IntPtr]1,[IntPtr]0x0205)|Out-Null
  $menu=[IntPtr]::Zero
  for($j=0;$j-lt 100;$j++){$menu=[TrayCaptureNative]::Find([uint32]$meta.clientPid,'#32768',$true);if($menu-ne [IntPtr]::Zero){break};Start-Sleep -Milliseconds 20}
  if($menu-eq [IntPtr]::Zero){throw 'Owned tray menu did not open'}
  [uint32]$menuAffinity=0;$read=[TrayCaptureNative]::GetWindowDisplayAffinity($menu,[ref]$menuAffinity);$errorCode=[Runtime.InteropServices.Marshal]::GetLastWin32Error()
  Start-Sleep -Milliseconds 700
  [TrayCaptureNative]::Cancel([uint32]$meta.clientPid)
  for($j=0;$j-lt 100 -and [TrayCaptureNative]::IsWindowVisible($menu);$j++){Start-Sleep -Milliseconds 20}
  Start-Sleep -Milliseconds 1200
  [uint32]$after=0;[TrayCaptureNative]::GetWindowDisplayAffinity([IntPtr]$meta.hwnd,[ref]$after)|Out-Null
  $result.Add(@{iteration=$i;before=$before;after=$after;menuAffinityReadable=$read;menuReadError=$errorCode;menuClosed=![TrayCaptureNative]::IsWindowVisible($menu)})
  if($RequireResume -and ($before-ne 17 -or $after-ne 17)){throw 'Capture did not preserve/recover self-exclusion after native menu close'}
 }
} finally {[TrayCaptureNative]::Cancel([uint32]$meta.clientPid);$result|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $Output -Encoding utf8}
$result|ConvertTo-Json -Compress
