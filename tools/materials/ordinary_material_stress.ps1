param([Parameter(Mandatory=$true)][string]$Metadata,[Parameter(Mandatory=$true)][string]$Output,[int]$Cycles=200,[int]$Rapid=100,[int]$TrayPerMaterial=20,[switch]$Dual,[switch]$Interleave)
$ErrorActionPreference='Stop'
$meta=Get-Content -LiteralPath $Metadata -Raw | ConvertFrom-Json
$expected=[IO.Path]::GetFullPath((Join-Path $meta.root '.local/performance')).TrimEnd('\')
if((Split-Path ([IO.Path]::GetFullPath($meta.state)) -Parent).TrimEnd('\') -ne $expected){throw 'Only an isolated profile is allowed'}
if((Get-Process -Id $meta.clientPid).Path -ne $meta.executable){throw 'Owned executable mismatch'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class MaterialStressNative {
 public delegate bool Visit(IntPtr h,IntPtr p);
 [DllImport("user32.dll")] public static extern bool EnumWindows(Visit callback,IntPtr p);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h,StringBuilder n,int size);
 [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint m,IntPtr w,IntPtr l);
 [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h,int command);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
 [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int width,int height,uint flags);
 [DllImport("user32.dll")] public static extern bool GetWindowDisplayAffinity(IntPtr h,out uint value);
 [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h,uint m,IntPtr w,IntPtr l,uint flags,uint ms,out IntPtr result);
 public static IntPtr Tray(uint pid){IntPtr found=IntPtr.Zero;EnumWindows((h,p)=>{uint owner;GetWindowThreadProcessId(h,out owner);var name=new StringBuilder(256);GetClassName(h,name,256);if(owner==pid&&name.ToString().StartsWith("OmniWinUITrayHost_")){found=h;return false;}return true;},IntPtr.Zero);return found;}
}
'@
$handle=[IntPtr]$meta.hwnd
$owner=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,[int]$meta.clientPid)
$main=[System.Windows.Automation.AutomationElement]::FromHandle($handle)
function ById($parent,$id){$parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))}
$outputFull=[IO.Path]::GetFullPath($Output)
$writer=[IO.StreamWriter]::new($outputFull,$false,[Text.UTF8Encoding]::new($false));$writer.AutoFlush=$true
$styles=@('auto','solid','acrylic','aero','halftone');$count=0
function Record($stage,$data){$writer.WriteLine((@{stage=$stage;time=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds();data=$data}|ConvertTo-Json -Depth 8 -Compress))}
function Ping {
 $watch=[Diagnostics.Stopwatch]::StartNew();$result=[IntPtr]::Zero
 if([MaterialStressNative]::SendMessageTimeout($handle,0,[IntPtr]::Zero,[IntPtr]::Zero,2,1500,[ref]$result)-eq [IntPtr]::Zero){throw 'UI thread did not answer WM_NULL'}
 return $watch.Elapsed.TotalMilliseconds
}
function SelectStyle([int]$index,[string]$stage,[int]$settle=370){
 Record 'request' @{case=$stage;style=$styles[$index]}
 $watch=[Diagnostics.Stopwatch]::StartNew();$combo=$script:materialCombo;$expand=$combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern);$expand.Expand()
 $items=$combo.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem))
 if($items.Count-ne 5){throw 'Expected exactly five ordinary material choices'}
 $items[$index].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();$expand.Collapse();$requestMs=$watch.Elapsed.TotalMilliseconds
 if($settle){Start-Sleep -Milliseconds $settle}
 $process=Get-Process -Id $meta.clientPid
 Record 'settled' @{case=$stage;style=$styles[$index];requestMs=$requestMs;messageMs=(Ping);privateMiB=$process.PrivateMemorySize64/1MB;handles=$process.HandleCount}
}
try {
 (ById $main 'NavSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 300
 $script:materialCombo=ById $main 'BackdropStyleCombo'
 if($Dual){(ById $main 'TitleMiniModeBtn').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke();Start-Sleep -Milliseconds 400}
 foreach($from in 0..4){foreach($to in 0..4){if($from-eq $to){continue};SelectStyle $from "pair-$from-$to-from";SelectStyle $to "pair-$from-$to-to"}}
 for($i=0;$i-lt $Cycles;$i++){SelectStyle ($i%5) "cycle-$i"}
 $themePattern=(ById $main 'TitleThemeToggleBtn').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
 $random=[Random]::new(1602)
 for($i=0;$i-lt $Rapid;$i++){
  SelectStyle ($random.Next(5)) "rapid-$i" 0
  if($i%7-eq 0){$themePattern.Invoke()}
  if($i%11-eq 0){[MaterialStressNative]::SetWindowPos($handle,[IntPtr]::Zero,(80+$i%160),(60+$i%80),0,0,0x15)|Out-Null}
  if($Interleave){
   if($i%5-eq 0){[MaterialStressNative]::ShowWindow($handle,6)|Out-Null;[MaterialStressNative]::ShowWindow($handle,9)|Out-Null}
   if($i%13-eq 0){[MaterialStressNative]::ShowWindow($handle,3)|Out-Null;[MaterialStressNative]::ShowWindow($handle,9)|Out-Null}
   if($i%7-eq 0){[MaterialStressNative]::SetWindowPos($handle,[IntPtr]::Zero,0,0,(1880+$i%40),(1270+$i%40),0x16)|Out-Null}
  }
 }
 Start-Sleep -Milliseconds 500
 $tray=[MaterialStressNative]::Tray([uint32]$meta.clientPid);if($tray-eq [IntPtr]::Zero){throw 'Owned tray HWND missing'}
 foreach($style in $(if($TrayPerMaterial -gt 0){0..4}else{@()})){
  SelectStyle $style "tray-style-$style" 700
  for($i=0;$i-lt $TrayPerMaterial;$i++){
   Record 'hide-request' @{style=$styles[$style];iteration=$i}
   [MaterialStressNative]::PostMessage($handle,0x10,[IntPtr]::Zero,[IntPtr]::Zero)|Out-Null
   for($wait=0;$wait-lt 100-and [MaterialStressNative]::IsWindowVisible($handle);$wait++){Start-Sleep -Milliseconds 10}
   if([MaterialStressNative]::IsWindowVisible($handle)){throw 'Close-to-tray did not hide owned window'}
   [MaterialStressNative]::PostMessage($tray,0x8001,[IntPtr]1,[IntPtr]0x0202)|Out-Null
   for($wait=0;$wait-lt 100-and ![MaterialStressNative]::IsWindowVisible($handle);$wait++){Start-Sleep -Milliseconds 10}
   if(![MaterialStressNative]::IsWindowVisible($handle)){throw 'Tray did not restore owned window'}
   Start-Sleep -Milliseconds 400
   Record 'restored' @{style=$styles[$style];iteration=$i;messageMs=(Ping)}
  }
 }
 Record 'complete' @{directedPairs=20;cycles=$Cycles;rapid=$Rapid;trayPerMaterial=$TrayPerMaterial;dual=[bool]$Dual;interleaved=[bool]$Interleave}
} catch {Record 'failure' @{error=$_.Exception.ToString()};throw} finally {$writer.Dispose()}
