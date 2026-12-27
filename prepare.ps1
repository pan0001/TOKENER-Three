$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$revision='e4a2f8013244400ae9e4ba058f3bc709922134104974ee63afcbbc3c59760af7'
Push-Location -LiteralPath $PSScriptRoot
try{
    if(Test-Path -LiteralPath 'src\App.cs'){throw 'Use a fresh checkout. Existing source files were left alone.'}
    $work=Join-Path ([IO.Path]::GetTempPath()) ("TokenerSource-"+[Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work | Out-Null
    $archive=Join-Path $work 'upstream.zip'
    Invoke-WebRequest -Uri "https://codeload.github.com/Pengluxin/TOKENER/zip/$revision" -OutFile $archive
    if((Get-FileHash -LiteralPath $archive).Hash -ne '044441119C0E49F2F92DE37F010CFB9D78C6B11AC3AA099EC7171760A50280A4'){throw 'Unexpected upstream archive hash'}
    Expand-Archive -LiteralPath $archive -DestinationPath $work
    $up=Join-Path $work "TOKENER-$revision\01-Repository"
    Push-Location -LiteralPath $up
    try{
        foreach($source in 'Alerts.cs','Analysis.cs','App.cs','Badge.xaml','FocusPlanner.cs','GoalView.cs','Inbox.cs','Navigation.cs','Panel.xaml','PetRings.cs','PetSettings.cs','PlannerView.cs','Preferences.cs','Quota.cs','ReadingTip.cs','Replay.cs','ReplayView.cs','ReportView.cs','Sync.cs','Taskbar.cs','TokenChart.cs','Ui.cs','Visuals.cs','app.manifest'){
            $path=Join-Path $up "src\$source"
            $text=[IO.File]::ReadAllText($path).Replace([string][char]13,'')
            [IO.File]::WriteAllText($path,$text,[Text.UTF8Encoding]::new($false))
        }
        & git -c core.autocrlf=false apply --whitespace=nowarn --check "$PSScriptRoot\upstream.patch"
        if($LASTEXITCODE){throw 'Patch does not match upstream'}
        & git -c core.autocrlf=false apply --whitespace=nowarn "$PSScriptRoot\upstream.patch"
        if($LASTEXITCODE){throw 'Patch failed'}
    }finally{Pop-Location}
    foreach($sub in 'src','assets','docs','tests'){
        $null=New-Item -ItemType Directory -Force -Path $sub
        foreach($entry in Get-ChildItem -LiteralPath "$up\$sub"){
            $dest=Join-Path $PSScriptRoot "$sub\$($entry.Name)"
            if(Test-Path -LiteralPath $dest){throw "Existing file: $dest"}
            Copy-Item -LiteralPath $entry.FullName -Destination $dest -Recurse
        }
    }
    Write-Output 'Prepared pinned upstream source and three-ring changes.'
}finally{Pop-Location}
