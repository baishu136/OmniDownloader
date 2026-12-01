param([Parameter(Mandatory=$true)][int]$ClientPid)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class OwnedClientExit {
 public delegate bool EnumProc(IntPtr h,IntPtr p);
 [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback,IntPtr p);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h,StringBuilder name,int size);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint msg,IntPtr w,IntPtr l);
 [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
 [StructLayout(LayoutKind.Sequential)] public struct Mouse { public int X,Y;public uint Data,Flags,Time;public UIntPtr Extra; }
 [StructLayout(LayoutKind.Sequential)] public struct Input { public uint Type;public Mouse Mouse; }
 [DllImport("user32.dll")] public static extern bool GetPhysicalCursorPos(out Point point);
 [DllImport("user32.dll")] public static extern bool SetPhysicalCursorPos(int x,int y);
 [DllImport("user32.dll")] public static extern IntPtr WindowFromPhysicalPoint(Point point);
 [DllImport("user32.dll")] public static extern uint SendInput(uint count,Input[] input,int size);
 public static void ClickOwned(uint owner,int x,int y) {
  var point=new Point{X=x,Y=y};uint actual;GetWindowThreadProcessId(WindowFromPhysicalPoint(point),out actual);
  if(actual!=owner)throw new InvalidOperationException("Owned exit menu is obscured");
  Point previous;GetPhysicalCursorPos(out previous);SetPhysicalCursorPos(x,y);
  try {var input=new[]{new Input{Mouse=new Mouse{Flags=2}},new Input{Mouse=new Mouse{Flags=4}}};if(SendInput(2,input,Marshal.SizeOf<Input>())!=2)throw new InvalidOperationException("Owned exit click failed");System.Threading.Thread.Sleep(40);}
  finally{SetPhysicalCursorPos(previous.X,previous.Y);}
 }
 public static IntPtr Tray(uint owner) {
  IntPtr found=IntPtr.Zero;
  EnumWindows((h,p)=>{uint id;GetWindowThreadProcessId(h,out id);var c=new StringBuilder(256);GetClassName(h,c,256);if(id==owner&&c.ToString().StartsWith("OmniWinUITrayHost_")){found=h;return false;}return true;},IntPtr.Zero);
  return found;
 }
 public static void CancelMode(uint owner) {
  EnumWindows((h,p)=>{uint id;GetWindowThreadProcessId(h,out id);if(id==owner)PostMessage(h,0x001f,IntPtr.Zero,IntPtr.Zero);return true;},IntPtr.Zero);
 }
}
'@
$process=Get-Process -Id $ClientPid
if($process.ProcessName -ne 'OmniDownloader_WinUI'){throw 'Target is not OmniDownloader'}
$tray=[OwnedClientExit]::Tray([uint32]$ClientPid)
if($tray -eq [IntPtr]::Zero){throw 'No owned tray window'}
$owner=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$ClientPid)
$exitLabel=[string]::Concat([char]0x9000,[char]0x51FA,[char]0x7A0B,[char]0x5E8F)
$exit=$null
foreach($openAttempt in 1..2){
[OwnedClientExit]::CancelMode([uint32]$ClientPid)
Start-Sleep -Milliseconds 200
[OwnedClientExit]::PostMessage($tray,0x8001,[IntPtr]1,[IntPtr]0x0205) | Out-Null
foreach($attempt in 1..40){
 Start-Sleep -Milliseconds 100
 $windows=[System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owner)
 foreach($window in $windows){
  if($window.Current.ClassName -ne '#32768'){continue}
  $exit=$window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$exitLabel))
  if($exit){break}
 }
 if($exit){break}
}
if($exit){break}
}
if(!$exit){throw 'Owned tray exit menu unavailable'}
$rectangle=$exit.Current.BoundingRectangle
[OwnedClientExit]::ClickOwned([uint32]$ClientPid,[int]($rectangle.X+$rectangle.Width/2),[int]($rectangle.Y+$rectangle.Height/2))
if(!$process.WaitForExit(15000)){throw 'Client did not exit gracefully'}
Write-Output "Client $ClientPid exited gracefully"
exit 0
