[Setup]
AppId={{D45BE135-F979-4357-ACBF-AD0E3E271483}
AppName=QuickLook Next
AppVersion={#ReleaseVersion}
VersionInfoVersion={#ReleaseVersion}
AppPublisher=YoungJune01
AppPublisherURL=https://github.com/YoungJune01/QuickLook.Next
AppUpdatesURL=https://github.com/YoungJune01/QuickLook.Next/releases
DefaultDirName={localappdata}\Programs\QuickLook Next
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousAppDir=yes
ShowLanguageDialog=yes
LanguageDetectionMethod=uilanguage
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
UninstallDisplayIcon={app}\App\QuickLook.Next.App.exe
SetupIconFile={#PayloadDir}\App\Assets\QuickLookNext.ico
OutputDir={#OutputDir}
OutputBaseFilename=QuickLook.Next-Setup-{#ReleaseVersion}-win-x64
Compression=lzma2
SolidCompression=yes
; The tray app and restricted preview hosts can keep installed binaries locked.
CloseApplications=force
RestartApplications=no
UsedUserAreasWarning=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zhCN"; MessagesFile: "languages\ChineseSimplified.isl"

[Files]
Source: "{#PayloadDir}\App\*"; DestDir: "{app}\App"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadDir}\Runtime\*"; DestDir: "{app}\Runtime"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadDir}\Licenses\*"; DestDir: "{app}\Licenses"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PayloadDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\ACKNOWLEDGEMENTS.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\QuickLook Next"; Filename: "{app}\App\QuickLook.Next.App.exe"; WorkingDir: "{app}\App"

[Run]
Filename: "{app}\App\QuickLook.Next.App.exe"; WorkingDir: "{app}\App"; Description: "{cm:LaunchProgram,QuickLook Next}"; Flags: nowait postinstall skipifsilent unchecked
Filename: "{app}\App\QuickLook.Next.App.exe"; WorkingDir: "{app}\App"; Flags: nowait skipifnotsilent runasoriginaluser; Check: IsAppUpdate

[CustomMessages]
en.UpdateWaitFailed=QuickLook Next did not exit in time. Exit the app and run Setup again.
zhCN.UpdateWaitFailed=QuickLook Next 未能及时退出。请退出程序后重新运行安装包。

[Code]
function OpenUpdateProcess(Access: LongWord; Inherit: Boolean; ProcessId: LongWord): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForUpdateProcess(Handle: THandle; Milliseconds: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseUpdateHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function UpdateProcessId: Integer;
begin
  Result := StrToIntDef(ExpandConstant('{param:QUICKLOOKUPDATEPID|0}'), 0);
end;

function IsAppUpdate: Boolean;
begin
  Result := WizardSilent and (UpdateProcessId > 0);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ProcessHandle: THandle;
begin
  Result := '';
  if not IsAppUpdate then Exit;

  { SYNCHRONIZE only. Wait for the App's normal shutdown before replacing its files. }
  ProcessHandle := OpenUpdateProcess($00100000, False, UpdateProcessId);
  if ProcessHandle = 0 then
  begin
    { ERROR_INVALID_PARAMETER: the process has already exited. }
    if DLLGetLastError <> 87 then Result := CustomMessage('UpdateWaitFailed');
    Exit;
  end;
  try
    if WaitForUpdateProcess(ProcessHandle, 20000) <> 0 then
      Result := CustomMessage('UpdateWaitFailed');
  finally
    CloseUpdateHandle(ProcessHandle);
  end;
end;
