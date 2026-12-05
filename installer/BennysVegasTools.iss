; Benny's VEGAS Tools installer (Inno Setup 6).
;
; Build:  python build/gen_tools_iss.py        (writes installer/tools.generated.iss from tools/*/tool.json)
;         ISCC.exe /DAppVersion=1.2.3 installer\BennysVegasTools.iss
;
; Per-user install, no admin prompt:
;   app + tool helpers  -> %LOCALAPPDATA%\BennysVegasTools\  (helpers in <ToolId>\ subfolders)
;   VEGAS scripts       -> Documents\Vegas Script Menu\      (VEGAS shows them under Tools > Scripting)
;
; The companion app runs this installer with /SILENT to update; [Run] reopens the app afterwards.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#define AppName "Benny's VEGAS Tools"
#define AppExe  "BennysVegasTools.exe"

[Setup]
; Never change AppId: it is how Windows knows a new version replaces the old one.
AppId={{7A0AD19C-12DB-4BD6-95A9-B84D6655D472}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=benpaq
DefaultDirName={localappdata}\BennysVegasTools
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=BennysVegasToolsSetup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked
Name: "plugins"; Description: "Install the Audition/Premiere audio plug-in (asks for admin)"

[Files]
; Companion app (built by: dotnet build app -c Release)
Source: "..\app\bin\Release\net48\*"; DestDir: "{app}"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

; Tools: generated from tools\*\tool.json
#include "tools.generated.iss"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autoprograms}\Sync Lav Mics"; Filename: "{app}\{#AppExe}"; Parameters: "--sync-mics"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; Copy VST3 plug-ins into C:\Program Files\Common Files\VST3 (needs admin; the app can do it later too).
Filename: "{app}\{#AppExe}"; Parameters: "--install-plugins"; Tasks: plugins; StatusMsg: "Installing the audio plug-in..."; Flags: waituntilterminated skipifsilent
; Normal install: offer to open the app on the last page.
Filename: "{app}\{#AppExe}"; Description: "Open {#AppName}"; Flags: nowait postinstall skipifsilent
; Silent install (an update started from the app): reopen it automatically.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: WizardSilent

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--uninstall-plugins"; Flags: waituntilterminated; RunOnceId: "RemovePlugins"

[UninstallDelete]
Type: dirifempty; Name: "{app}"
