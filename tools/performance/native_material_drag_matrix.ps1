param([Parameter(Mandatory=$true)][int]$ClientPid, [Parameter(Mandatory=$true)][string]$OutputDirectory, [ValidateSet('blank','title','icon')][string[]]$Areas=@('blank','title','icon'))
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$owner=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$ClientPid)
function ById($element,$id) {
 $condition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id)
 $element.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
}
$main=$null
foreach($candidate in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$owner)) {
 if((ById $candidate 'TitleMiniModeBtn')){$main=$candidate;break}
}
if(!$main){throw 'Owned main window unavailable'}
$nav=ById $main 'NavSettings'
if(!$nav){throw 'Owned settings navigation unavailable'}
$nav.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
Start-Sleep -Milliseconds 450
$combo=ById $main 'BackdropStyleCombo'
if(!$combo){throw 'Owned material selector unavailable'}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$results=@()
$styles=@('auto','solid','acrylic','aero','halftone','halftone_color')
for($index=0;$index -lt $styles.Count;$index++) {
 $expand=$combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
 $expand.Expand();Start-Sleep -Milliseconds 100
 $items=$combo.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem))
 if($items.Count -ne 6){throw "Expected six owned material options, got $($items.Count)"}
 $items[$index].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
 $expand.Collapse();Start-Sleep -Milliseconds 450
 foreach($area in $Areas) {
  $file=Join-Path $OutputDirectory ($styles[$index]+'-'+$area+'.json')
  $arguments=@{ClientPid=$ClientPid;Output=$file;DragArea=$area;KeepOpen=$true}
  if($area -eq 'blank'){$arguments.Resize=$true}
  & "$PSScriptRoot/native_mini_drag.ps1" @arguments | Out-Null
  $sample=Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
  if(!$sample.moved -or !$sample.mainUnchanged -or $sample.pinButtonPassthrough -ne $true -or @($sample.resize | Where-Object {$_ -and !$_.changed}).Count){throw "Native input failed: $file"}
  $directions=if($sample.resize){@($sample.resize).Count}else{0}
  $results+=@{style=$styles[$index];area=$area;moved=$sample.moved;resizeDirections=$directions}
 }
}
$results | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'matrix.json') -Encoding utf8
$results | ConvertTo-Json -Compress
