param([Parameter(Mandatory=$true)][string]$Metadata,[Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference='Stop'
$taskMeta=Get-Content -LiteralPath $Metadata -Raw | ConvertFrom-Json
$expected=[IO.Path]::GetFullPath((Join-Path $taskMeta.root '.local/performance')).TrimEnd('\')
if((Split-Path ([IO.Path]::GetFullPath($taskMeta.state)) -Parent).TrimEnd('\') -ne $expected){throw 'Only an isolated profile is authorized'}
if((Get-Process -Id $taskMeta.clientPid).Path -ne $taskMeta.executable){throw 'Owned client path mismatch'}
Add-Type -AssemblyName System.Windows.Forms,UIAutomationClient,UIAutomationTypes
if([Threading.Thread]::CurrentThread.ApartmentState -ne 'STA'){throw 'Run with -STA'}
# Clone every advertised payload before writing. Unknown delayed/private objects
# cause a skip; no clipboard payload or format name is written to the report.
$original=[Windows.Forms.Clipboard]::GetDataObject()
$backup=New-Object Windows.Forms.DataObject
$empty=$null -eq $original
$formatCount=0
if(!$empty){
 foreach($format in $original.GetFormats($false)){
  try{$value=$original.GetData($format,$false)}catch{ @{skipped=$true;reason='Clipboard payload could not be safely cloned'}|ConvertTo-Json|Set-Content -LiteralPath $Output -Encoding utf8;exit 0 }
  if($null -eq $value){@{skipped=$true;reason='Clipboard format could not be fully cloned; left unchanged'}|ConvertTo-Json|Set-Content -LiteralPath $Output -Encoding utf8;exit 0}
  if($value -is [IO.MemoryStream]){$value=[IO.MemoryStream]::new($value.ToArray())}
  elseif($value -is [byte[]]){$value=$value.Clone()}
  elseif($value -is [string[]]){$value=$value.Clone()}
  elseif($value -is [string]){}
  elseif($value -is [Drawing.Image]){$value=$value.Clone()}
  else{@{skipped=$true;reason='Unsupported clipboard payload; left unchanged'}|ConvertTo-Json|Set-Content -LiteralPath $Output -Encoding utf8;exit 0}
  $backup.SetData($format,$false,$value);$formatCount++
 }
}
function ById($parent,$id){$parent.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id))}
$owner=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,[int]$taskMeta.clientPid)
$main=$null
foreach($window in [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$owner)){if(ById $window 'NavHome'){$main=$window;break}}
if(!$main){throw 'Owned main window unavailable'}
(ById $main 'NavHome').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select();Start-Sleep -Milliseconds 350
$inputBox=ById $main 'UrlInputBox';$valuePattern=$inputBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern);$prior=$valuePattern.Current.Value
$result=@{skipped=$false;clipboardRestored=$false}
try{
 $valuePattern.SetValue('');[Windows.Forms.Clipboard]::SetText('https://example.invalid/omni-local-clipboard-fixture')
 (ById $main 'InlinePasteClearBtn').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke();Start-Sleep -Milliseconds 250
 if($valuePattern.Current.Value -ne 'https://example.invalid/omni-local-clipboard-fixture'){throw 'Native clipboard paste did not populate the input'}
 $result.nativePastePassed=$true
}finally{
 $valuePattern.SetValue($prior)
 if($empty){[Windows.Forms.Clipboard]::Clear()}else{[Windows.Forms.Clipboard]::SetDataObject($backup,$true,5,100)}
 $result.clipboardRestored=$true;$result.clonedFormats=$formatCount
 $result|ConvertTo-Json|Set-Content -LiteralPath $Output -Encoding utf8
}
