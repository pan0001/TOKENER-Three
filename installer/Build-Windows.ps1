#requires -Version 7.0
param([string]$ISCC,[switch]$Test)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$root=Split-Path $PSScriptRoot -Parent
$meter=Join-Path $root 'dist\TOKENER.exe'
if(!(Test-Path -LiteralPath $meter -PathType Leaf)){throw 'Build TOKENER.exe with build.ps1 first.'}
$version=(Get-Item -LiteralPath $meter).VersionInfo.FileVersion
if($version -notmatch '^\d+\.\d+\.\d+\.\d+$'){throw 'Expected numeric application version'}
$setup=Join-Path $root "dist\TOKENER-Three-$version-Setup-x64.exe"
$temp=Join-Path ([IO.Path]::GetTempPath()) ('TokenerSetup-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory -Path $temp
Write-Output "Temporary build files: $temp"
if(!$ISCC){
    $zip=Join-Path $temp 'tools.zip'
    $url='https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg'
    Invoke-WebRequest -Uri $url -OutFile $zip
    if((Get-FileHash -LiteralPath $zip).Hash -ne 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4'){
        throw 'Inno Setup package hash mismatch'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath (Join-Path $temp 'compiler')
    $ISCC=Join-Path $temp 'compiler\tools\ISCC.exe'
}
$ISCC=(Resolve-Path -LiteralPath $ISCC).Path
$signature=Get-AuthenticodeSignature -LiteralPath $ISCC
if($signature.Status -ne 'Valid' -or $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Pyrsys B.V.'){
    throw 'Expected a valid Inno Setup compiler signature.'
}
$script=Join-Path $PSScriptRoot 'Windows.iss'
function Invoke-WindowsCompiler([string[]]$Flags){
    $messages=& $ISCC @Flags $script 2>&1
    if($LASTEXITCODE -ne 0 -or ($messages -match '^Warning:')){
        $messages | Select-Object -Last 15 | Write-Host
        throw 'Resolve setup compiler errors or warnings before release.'
    }
}
$destination=$setup
$setup=Join-Path $temp (Split-Path $destination -Leaf)
Invoke-WindowsCompiler @(('/O'+$temp))
if($Test){
    Invoke-WindowsCompiler @('/DSmokeBuild=1',('/O'+$temp))
    & "$PSScriptRoot\Test-Windows.ps1" -Setup "$temp\TOKENER-Three-Integration-Test.exe" -Meter $meter -Scratch $temp
    $plain=Join-Path $temp 'portable'
    $proc=Start-Process -WindowStyle Hidden -FilePath $setup -PassThru -Wait -ArgumentList @(
        '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/PORTABLE=1','/GOOGLE=0',('/DIR="'+$plain+'"'))
    if($proc.ExitCode -ne 0 -or (Test-Path -LiteralPath "$plain\uninstall") -or
        (Get-FileHash -LiteralPath "$plain\TOKENER.exe").Hash -ne (Get-FileHash -LiteralPath $meter).Hash){
        throw 'Offline package extraction check failed.'
    }
    'PASS release package contains the exact meter executable'
}
$digest=(Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$setup.sha256",($digest+'  '+(Split-Path $setup -Leaf)+[Environment]::NewLine),[Text.Encoding]::ASCII)
Copy-Item -LiteralPath $setup -Destination $destination -Force
Copy-Item -LiteralPath "$setup.sha256" -Destination "$destination.sha256" -Force
Get-Item -LiteralPath $destination,"$destination.sha256" | Select-Object Name,Length
