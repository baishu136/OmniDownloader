param([Parameter(Mandatory=$true)][int]$ClientPid,[ValidateSet('auto','solid','acrylic','aero','halftone','halftone_color')][string]$Style='auto')
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$condition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$ClientPid)
function ById($parent,$id){$parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))}
$main=$null
for($attempt=0;$attempt -lt 100 -and !$main;$attempt++){
 $owned=[System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$condition)
 foreach($candidate in $owned){if(ById $candidate 'NavSettings'){$main=$candidate;break}}
 if(!$main){Start-Sleep -Milliseconds 100}
}
if(!$main){throw 'Owned main window unavailable'}
(ById $main 'NavSettings').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
Start-Sleep -Milliseconds 250
$combo=ById $main 'BackdropStyleCombo';$expand=$combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
$expand.Expand();Start-Sleep -Milliseconds 100
$items=$combo.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem))
if($items.Count -ne 6){throw 'Expected six material options'}
$styles=@('auto','solid','acrylic','aero','halftone','halftone_color')
$items[[array]::IndexOf($styles,$Style)].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
$expand.Collapse()
Start-Sleep -Milliseconds 400
(ById $main 'NavHome').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
