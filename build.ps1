param([string]$Compiler,[switch]$Test,[switch]$Live)
$ErrorActionPreference='Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    if(!$Compiler){ $Compiler=(Get-Command csc.exe -ErrorAction Stop).Source }
    $Compiler=(Resolve-Path -LiteralPath $Compiler).Path
    $fx=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $flags=@('/nologo','/langversion:7.3','/utf8output','/codepage:65001','/optimize+','/deterministic','/platform:anycpu','/noconfig','/nostdlib+',"/lib:$fx,$fx\WPF",
        '/r:mscorlib.dll,System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll',
        '/r:WindowsBase.dll,PresentationCore.dll,PresentationFramework.dll,System.Xaml.dll,System.Xml.dll',
        '/r:System.Web.Extensions.dll,System.Runtime.Serialization.dll,System.Security.dll,UIAutomationClient.dll,UIAutomationTypes.dll')
    New-Item -ItemType Directory -Force -Path '.dev','.dev\assets','dist' | Out-Null
    # Local release 3.5.3 embeds the original sheets used by the upstream build.
    $app=Join-Path $env:LOCALAPPDATA 'Programs\TOKENER\TOKENER.exe'
    if((Get-FileHash -LiteralPath $app).Hash -ne '4B00DFC81CE54DEF0667921410520009CF1076A119C6D5C41035676D39FEF72E'){throw "Expected the verified TOKENER 3.5.3 executable at $app"}
    $assembly=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($app))
    foreach($name in $assembly.GetManifestResourceNames() | Where-Object {$_ -match '^Pet[A-Za-z]+\.png$'}){
        $stream=$assembly.GetManifestResourceStream($name)
        $dest=[IO.File]::Create((Join-Path $PSScriptRoot ".dev\assets\$name"))
        try{$stream.CopyTo($dest)}finally{$stream.Dispose();$dest.Dispose()}
    }
    & $Compiler @flags '/target:exe' '/out:.dev\PetFrames.exe' 'assets\PetFrames.cs'
    if($LASTEXITCODE){throw 'Pet resource compiler failed'}
    Push-Location -LiteralPath '.dev'
    try{
        $frames=& .\PetFrames.exe
        if($LASTEXITCODE -or $frames.Count -ne 117){throw 'Pet resources incomplete'}
    }finally{Pop-Location}
    $resources=@('/resource:assets\TOKENER.ico,TOKENER.ico','/resource:.dev\assets\PetThumbs.png,PetThumbs.png')
    $resources += $frames | ForEach-Object {"/resource:.dev\.dev\PetFrames\$_,$_"}
    $resources += (Get-ChildItem 'src\*.xaml' -Name | Sort-Object) | ForEach-Object {"/resource:src\$_,$_"}
    $resources += 'PRIVACY.md','TERMS.md','TERMS.en.md','PRIVACY.en.md' | ForEach-Object {"/resource:docs\legal\$_,$_"}
    $code=Get-ChildItem 'src\*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }
    & $Compiler @flags @resources '/target:winexe' '/win32icon:assets\TOKENER.ico' '/win32manifest:src\app.manifest' '/out:dist\TOKENER.exe' @code
    if($LASTEXITCODE){throw 'TOKENER compilation failed'}
    if($Test -or $Live){
        & $Compiler @flags @resources '/target:exe' '/main:ThreeTests' '/define:RING_TEST' '/out:.dev\ThreeTests.exe' @code 'tests\ThreeTests.cs'
        if($LASTEXITCODE){throw 'Test compilation failed'}
        if($Live){ & .\.dev\ThreeTests.exe --live }else{ & .\.dev\ThreeTests.exe }
        if($LASTEXITCODE){throw 'Three-ring tests failed'}
        foreach($name in 'AnalysisTests','AlertTests','QuotaTests'){
            $entry=if($name -eq 'QuotaTests'){'TOKENER.QuotaTests'}else{$name}
            & $Compiler @flags '/target:exe' "/main:$entry" "/out:.dev\$name.exe" @code "tests\$name.cs"
            if($LASTEXITCODE){throw "$name compiler failed"}
            & ".\.dev\$name.exe"
            if($LASTEXITCODE){throw "$name failed"}
        }
    }
    Get-Item -LiteralPath 'dist\TOKENER.exe' | Select-Object Name,Length
}finally{Pop-Location}
