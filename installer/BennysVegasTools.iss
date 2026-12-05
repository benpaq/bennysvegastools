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
OutputBaseFilename=BennysVegasToolsSetup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
; Companion app (built by: dotnet build app -c Release)
Source: "..\app\bin\Release\net48\*"; DestDir: "{app}"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

; Tools: generated from tools\*\tool.json
#include "tools.generated.iss"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; Normal install: offer to open the app on the last page.
Filename: "{app}\{#AppExe}"; Description: "Open {#AppName}"; Flags: nowait postinstall skipifsilent
; Silent install (an update started from the app): reopen it automatically.
Filename: "{app}\{#AppExe}"; Flags: nowait; Check: WizardSilent

[UninstallDelete]
Type: dirifempty; Name: "{app}"
