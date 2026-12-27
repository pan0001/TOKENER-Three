param([Parameter(Mandatory)][string]$Setup,[Parameter(Mandatory)][string]$Meter,
    [Parameter(Mandatory)][string]$Scratch)
$ErrorActionPreference='Stop'
$Setup=(Resolve-Path -LiteralPath $Setup).Path
if((Split-Path $Setup -Leaf) -ne 'TOKENER-Three-Integration-Test.exe'){throw 'Expected the isolated test build.'}
$Scratch=(Resolve-Path -LiteralPath $Scratch).Path
$install=Join-Path $Scratch 'install-test'
$runKey='HKCU:\Software\TOKENER-Three-Installer-Test'
$uninstallKey='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TOKENER-Three-Installer-Test_is1'
$run='HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$previous=(Get-Item -LiteralPath $run -ErrorAction SilentlyContinue)?.GetValue('TOKENER')
foreach($p in $runKey,$uninstallKey,$install){
    if(Test-Path -LiteralPath $p){throw "Use clean test locations. Occupied $p"}
}
function Invoke-InstallerTest([string]$Path,[string]$Name,[string[]]$Params){
    $log=Join-Path $Scratch "$Name.log"
    $options=@('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/GOOGLE=0',('/LOG="'+$log+'"')) + $Params
    $process=Start-Process -WindowStyle Hidden -FilePath $Path -ArgumentList $options -PassThru -Wait
    if($process.ExitCode -ne 0){throw "Installer exit code $($process.ExitCode). Inspect $log"}
}
$location=@('/DIR="'+$install+'"')
Invoke-InstallerTest $Setup 'install' $location
$exe=Join-Path $install 'TOKENER.exe'
$shortcut=Join-Path $install 'TestShortcut.lnk'
if((Get-FileHash -LiteralPath $exe).Hash -ne (Get-FileHash -LiteralPath $Meter).Hash){throw 'Wrong installed binary'}
if((Get-ItemPropertyValue -LiteralPath $runKey -Name TOKENER) -ne ('"'+$exe+'"')){throw 'Wrong startup path'}
if(!(Test-Path -LiteralPath $uninstallKey)){throw 'Uninstall registration missing'}
if(!(Test-Path -LiteralPath $shortcut) -or (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath -ne $exe){throw 'Wrong shortcut'}
'PASS per-user registration, startup, shortcut and application hash'
Remove-ItemProperty -LiteralPath $runKey -Name TOKENER
$sentinel=Join-Path $install 'keep.txt'
Set-Content -LiteralPath $sentinel -Encoding utf8 -Value 'retain this'
Invoke-InstallerTest $Setup 'upgrade' $location
if((Get-FileHash -LiteralPath $exe).Hash -ne (Get-FileHash -LiteralPath $Meter).Hash -or
   ((Get-Item -LiteralPath $runKey -ErrorAction SilentlyContinue)?.GetValue('TOKENER')) -or
   (Get-Content -LiteralPath $sentinel) -ne 'retain this'){throw 'Unexpected upgrade changes'}
'PASS upgrade retains unrelated files and respects disabled autostart'
Set-ItemProperty -LiteralPath $runKey -Name TOKENER -Value ('"'+$exe+'"')
Invoke-InstallerTest "$install\uninstall\unins000.exe" 'uninstall' @()
if((Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath $shortcut) -or (Test-Path -LiteralPath $uninstallKey) -or
   (Test-Path -LiteralPath $runKey) -or (Get-Content -LiteralPath $sentinel) -ne 'retain this'){throw 'Unexpected uninstall result'}
if($previous -ne ((Get-Item -LiteralPath $run -ErrorAction SilentlyContinue)?.GetValue('TOKENER'))){throw 'Real startup entry changed'}
'PASS uninstall removes only installer-owned entries and files'
