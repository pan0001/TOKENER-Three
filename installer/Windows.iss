#define Product "TOKENER 三环版"
#define ProductVersion GetFileVersion(SourcePath + "..\dist\TOKENER.exe")
#define AgyURL "https://storage.googleapis.com/antigravity-public/antigravity-cli/1.6.4-4620199824064512/windows-x64/cli_windows_x64.exe"
#define AgySHA "a96005a611213c9136a0d54c3b842076c2ee93ee7fd40455e24bd84da1203018"
#ifdef SmokeBuild
  #define ProductId "TOKENER-Three-Installer-Test"
#else
  #define ProductId "TOKENER-Three"
#endif

[Setup]
AppId={#ProductId}
AppName={#Product}
AppVersion={#ProductVersion}
AppVerName={#Product} {#ProductVersion}
AppPublisher=pan0001
AppSupportURL=https://github.com/pan0001/TOKENER-Three
VersionInfoVersion={#ProductVersion}
VersionInfoDescription={#Product} 安装程序
DefaultDirName={localappdata}\Programs\{#ProductId}
UsePreviousAppDir=no
UsePreviousPrivileges=no
PrivilegesRequired=lowest
MinVersion=10.0.22000
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupMutex=Local\{#ProductId}-Installer
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\TOKENER.exe
UninstallDisplayName={#Product}
Uninstallable=not Portable
CreateUninstallRegKey=not Portable
UninstallFilesDir={app}\uninstall
SetupIconFile=..\assets\TOKENER.ico
OutputDir=..\dist
#ifdef SmokeBuild
OutputBaseFilename=TOKENER-Three-Integration-Test
#else
OutputBaseFilename=TOKENER-Three-{#ProductVersion}-Setup-x64
#endif
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=no
DisableFinishedPage=yes
ShowLanguageDialog=no
ShowTasksTreeLines=no
AllowNoIcons=yes
ShowComponentSizes=no
DisableStartupPrompt=yes

[Messages]
SetupAppTitle=安装程序
SetupWindowTitle=安装 %1
WizardReady=安装 {#Product}
ReadyLabel1=在任务栏查看 Codex、Antigravity（Gemini）和 Claude 桌面版的额度。
ReadyLabel2a=安装后会自动启动。首次使用时，请阅读并确认服务条款和隐私协议。
ReadyLabel2b=安装后会自动启动。首次使用时，请阅读并确认服务条款和隐私协议。
ButtonInstall=立即安装(&I)
ButtonNext=下一步(&N)
ButtonBack=上一步(&B)
ButtonCancel=取消
ButtonOK=确定
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonFinish=完成
ButtonStopDownload=跳过组件下载
RetryCancelRetry=重试
AbortRetryIgnoreRetry=重试
AbortRetryIgnoreIgnore=忽略并继续
WizardPreparing=正在准备安装
PreparingDesc=正在准备安装 [name]。
WizardInstalling=正在安装
InstallingLabel=正在安装 [name]，请稍候。
StatusCreateDirs=正在准备目录…
StatusExtractFiles=正在安装文件…
StatusDownloadFiles=正在下载组件…
StatusCreateIcons=正在创建开始菜单快捷方式…
StatusCreateRegistryEntries=正在保存启动设置…
StatusSavingUninstall=正在保存卸载信息…
StatusRunProgram=正在启动三环版…
StatusRollback=正在还原…
DownloadingLabel2=正在下载…
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。确定退出吗？
ConfirmTitle=确认
InformationTitle=提示
ErrorTitle=错误
UninstallAppTitle=卸载
UninstallAppFullTitle=卸载 %1
ConfirmUninstall=卸载 %1 吗？本机偏好设置、用量缓存和登录信息将保留。
WizardUninstalling=正在卸载
StatusUninstalling=正在卸载 %1…
UninstallStatusLabel=正在移除 %1，请稍候。
UninstalledAll=已卸载 %1。
UninstalledMost=已卸载 %1。部分正在使用的文件可能需要稍后手动移除。

[Files]
Source: "..\dist\TOKENER.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; DestName: "TOKENER-Three.md"; Flags: ignoreversion
Source: "{tmp}\agy.exe"; DestDir: "{app}\tools"; Flags: external skipifsourcedoesntexist onlyifdoesntexist; ExternalSize: 335365632; Check: CopyGoogle
Source: "..\dist\TOKENER.exe"; Flags: dontcopy

[Icons]
#ifdef SmokeBuild
Name: "{app}\TestShortcut"; Filename: "{app}\TOKENER.exe"; WorkingDir: "{app}"; Check: Registered
#else
Name: "{userprograms}\{#Product}"; Filename: "{app}\TOKENER.exe"; WorkingDir: "{app}"; Check: Registered
#endif

[Run]
Filename: "{app}\TOKENER.exe"; WorkingDir: "{app}"; Flags: nowait; Check: LaunchMeter

[Code]
const
#ifdef SmokeBuild
  RunKey = 'Software\TOKENER-Three-Installer-Test';
#else
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
#endif
  RunName = 'TOKENER';
  MeterMutex = 'Local\TOKENER.Instance.v1';
var
  Download: TDownloadWizardPage;
  AddGoogle, AddStartup: TNewCheckBox;
  HaveGoogle, Downloaded, InstallStartup: Boolean;

function Portable: Boolean;
begin
  Result := ExpandConstant('{param:PORTABLE|0}') = '1';
end;

function Registered: Boolean;
begin
  Result := not Portable;
end;

function LaunchMeter: Boolean;
begin
#ifdef SmokeBuild
  Result := False;
#else
  Result := Registered and (ExpandConstant('{param:LAUNCH|1}') <> '0');
#endif
end;

function CopyGoogle: Boolean;
begin
  Result := Downloaded;
end;

function HasGoogle: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\tools\agy.exe')) or
    FileExists(ExpandConstant('{localappdata}\agy\bin\agy.exe'));
end;

function ActiveMeter: Boolean;
begin
#ifdef SmokeBuild
  Result := False;
#else
  Result := CheckForMutexes(MeterMutex);
#endif
end;

function TargetsMeter(const Command, MeterPath: String): Boolean;
begin
  Result := CompareText(RemoveQuotes(Trim(Command)), MeterPath) = 0;
end;

function StartupIsOurs: Boolean;
var
  Command: String;
begin
  Result := RegQueryStringValue(HKCU, RunKey, RunName, Command) and
    TargetsMeter(Command, ExpandConstant('{app}\TOKENER.exe'));
end;

function DefaultStartup: Boolean;
var
  Command: String;
begin
  if RegQueryStringValue(HKCU, RunKey, RunName, Command) then
    Result := TargetsMeter(Command, ExpandConstant('{app}\TOKENER.exe')) or
      TargetsMeter(Command, ExpandConstant('{localappdata}\Programs\TOKENER\TOKENER.exe'))
  else
    Result := not FileExists(ExpandConstant('{app}\TOKENER.exe'));
end;

procedure InitializeWizard;
begin
  Download := CreateDownloadPage('正在准备 Gemini 查询组件',
    '从 Google 下载官方 agy 命令行工具，完成后自动校验文件。', nil);
  AddGoogle := TNewCheckBox.Create(WizardForm);
  AddGoogle.Parent := WizardForm.ReadyPage;
  AddGoogle.Left := WizardForm.ReadyMemo.Left;
  AddGoogle.Width := WizardForm.ReadyMemo.Width;
  AddGoogle.Caption := '补齐 Gemini 查询组件（从 Google 下载约 320 MB）';
  AddStartup := TNewCheckBox.Create(WizardForm);
  AddStartup.Parent := WizardForm.ReadyPage;
  AddStartup.Left := AddGoogle.Left;
  AddStartup.Width := AddGoogle.Width;
  AddStartup.Caption := '登录 Windows 后自动启动三环版';
  AddStartup.Top := WizardForm.ReadyMemo.Top + WizardForm.ReadyMemo.Height - AddStartup.Height;
  AddGoogle.Top := AddStartup.Top - AddGoogle.Height - ScaleY(6);
  WizardForm.ReadyMemo.Height := AddGoogle.Top - WizardForm.ReadyMemo.Top - ScaleY(12);
  WizardForm.ReadyMemo.Color := WizardForm.ReadyPage.Color;
  WizardForm.ReadyMemo.BorderStyle := bsNone;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpReady then begin
    HaveGoogle := HasGoogle;
    AddGoogle.Checked := HaveGoogle or (ExpandConstant('{param:GOOGLE|1}') <> '0');
    AddGoogle.Enabled := not HaveGoogle;
    if HaveGoogle then AddGoogle.Caption := '已找到 Gemini 查询组件，沿用本机版本';
    AddStartup.Checked := Registered and DefaultStartup;
    AddStartup.Visible := Registered;
  end;
end;

function UpdateReadyMemo(Space, NewLine, UserInfo, DirInfo, TypeInfo, Components,
  GroupInfo, TasksInfo: String): String;
begin
  Result := 'Windows 11   /   x64      ·      v{#ProductVersion}' + NewLine + NewLine +
    '安装到当前用户目录' + NewLine + ExpandConstant('{app}') + NewLine + NewLine +
    '保留偏好设置和用量缓存，不包含任何账户凭据。';
  if Registered and ActiveMeter then
    Result := Result + NewLine + '安装前会先正常退出正在运行的 TOKENER。';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitCode, Attempt: Integer;
  OfflineTool: String;
begin
  Result := '';
  OfflineTool := ExpandConstant('{src}\agy.exe');
  if Portable and (CompareText(ExpandConstant('{app}'), ExpandConstant('{localappdata}\Programs\TOKENER-Three')) = 0) then begin
    Result := '解包模式请通过 /DIR 指定独立目录。';
    Exit;
  end;
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{localappdata}\Programs\TOKENER')) = 0 then begin
    Result := '请使用三环版独立目录，避免覆盖原版。';
    Exit;
  end;
  if WizardSilent then begin
    AddGoogle.Checked := ExpandConstant('{param:GOOGLE|1}') <> '0';
    AddStartup.Checked := DefaultStartup;
  end;
  InstallStartup := Registered and AddStartup.Checked;
  // Support an optional offline companion from Google, never execute a file
  // placed beside Setup. Only copy the exact same pinned release.
  if AddGoogle.Checked and not HasGoogle and FileExists(OfflineTool) then begin
    try
      if CopyFile(OfflineTool, ExpandConstant('{tmp}\agy.exe'), False) then
        Downloaded := CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\agy.exe')), '{#AgySHA}') = 0;
    except
      Downloaded := False;
    end;
    if not Downloaded then DeleteFile(ExpandConstant('{tmp}\agy.exe'));
  end;
  if not Downloaded and AddGoogle.Checked and not HasGoogle then begin
    Download.Clear;
    Download.Add('{#AgyURL}', 'agy.exe', '{#AgySHA}');
    Download.Show;
    try
      try
        Download.Download;
        Downloaded := True;
      except
        Log('Google component unavailable. Continuing with the local meter.');
        if not WizardSilent then
          MsgBox('未能下载或校验 Gemini 查询组件。将继续安装三环版。联网后重新运行本安装包即可补齐。', mbInformation, MB_OK);
      end;
    finally
      Download.Hide;
    end;
  end;
  if Registered and ActiveMeter then begin
    // Only execute the verified payload extracted by Setup, never an existing
    // executable found at a user-supplied installation path.
    if not FileExists(ExpandConstant('{tmp}\TOKENER.exe')) then ExtractTemporaryFile('TOKENER.exe');
    if not Exec(ExpandConstant('{tmp}\TOKENER.exe'), '/exit', ExpandConstant('{tmp}'),
        SW_HIDE, ewWaitUntilTerminated, ExitCode) then begin
      Result := '无法退出 TOKENER。请先从托盘退出后重试。';
      Exit;
    end;
    for Attempt := 1 to 120 do begin
      if not ActiveMeter then Break;
      Sleep(100);
    end;
    if ActiveMeter then Result := 'TOKENER 仍在运行，请先从托盘退出后重试。';
  end;
end;

// Compress only this install's verified CLI. A system-wide agy.exe and
// custom versions are never modified. WOF is optional on unsupported volumes.
procedure CompactGoogle;
var
  Tool: String;
  Code: Integer;
begin
  Tool := ExpandConstant('{app}\tools\agy.exe');
  if not FileExists(Tool) or (ExpandConstant('{param:COMPACT|1}') = '0') then Exit;
  try
    if CompareText(GetSHA256OfFile(Tool), '{#AgySHA}') <> 0 then Exit;
    if Exec(ExpandConstant('{sys}\compact.exe'), '/C /EXE:XPRESS8K /A /Q "' + Tool + '"',
        ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
      Log('Requested Windows executable compression for the dedicated Google CLI.')
    else Log('Windows compression unavailable. Keeping the official CLI.');
  except
    Log('Optional Google CLI compression skipped.');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Command: String;
begin
  if CurStep = ssPostInstall then CompactGoogle;
  if (CurStep = ssPostInstall) and Registered then begin
    if InstallStartup then begin
      if not RegQueryStringValue(HKCU, RunKey, RunName, Command) or StartupIsOurs or
        TargetsMeter(Command, ExpandConstant('{localappdata}\Programs\TOKENER\TOKENER.exe')) then
        RegWriteStringValue(HKCU, RunKey, RunName, '"' + ExpandConstant('{app}\TOKENER.exe') + '"');
    end else if StartupIsOurs then RegDeleteValue(HKCU, RunKey, RunName);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode, Attempt: Integer;
begin
  if CurUninstallStep = usUninstall then begin
    if StartupIsOurs then RegDeleteValue(HKCU, RunKey, RunName);
    if ActiveMeter and FileExists(ExpandConstant('{app}\TOKENER.exe')) then begin
      Exec(ExpandConstant('{app}\TOKENER.exe'), '/exit', ExpandConstant('{app}'),
        SW_HIDE, ewWaitUntilTerminated, ExitCode);
      for Attempt := 1 to 120 do begin
        if not ActiveMeter then Break;
        Sleep(100);
      end;
    end;
#ifdef SmokeBuild
    RegDeleteKeyIfEmpty(HKCU, RunKey);
#endif
  end;
end;
