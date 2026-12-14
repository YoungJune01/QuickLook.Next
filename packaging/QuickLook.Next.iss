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
