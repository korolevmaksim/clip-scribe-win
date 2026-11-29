#define AppName "ClipScribe"
#define AppExe "ClipScribe.exe"

#ifndef AppVersion
  #define AppVersion "1.0.2"
#endif

#ifndef PublishDir
  #define PublishDir "..\artifacts\installer-publish"
#endif

[Setup]
AppId={{762C4ABE-43BB-4F54-82F3-1A0B2148A17C}
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
MinVersion=10.0.22000
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
AppMutex={code:UninstallAppMutex}
CloseApplications=no
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\src\ClipScribe\Assets\ClipScribe.ico
OutputDir=..\artifacts
OutputBaseFilename=ClipScribe-{#AppVersion}-win-x64-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.CloseForUpdate=ClipScribe is running. Finish any active recording before continuing.%n%nClose ClipScribe and continue updating?
english.UpdateNeedsExit=The update was paused. ClipScribe must be closed before its files can be replaced.
russian.CloseForUpdate=ClipScribe запущен. Если идёт запись, сначала завершите её.%n%nЗакрыть ClipScribe и продолжить обновление?
russian.UpdateNeedsExit=Обновление приостановлено. Для замены файлов нужно закрыть ClipScribe.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
#include "CloseForUpdate.iss"

function UninstallAppMutex(Param: String): String;
begin
  Result := '';
  if IsUninstaller then
    Result := 'Local\ClipScribe.Windows';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StartupCommand: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;

  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ClipScribe', StartupCommand) and
     (CompareText(StartupCommand, '"' + ExpandConstant('{app}\{#AppExe}') + '" --tray') = 0) then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'ClipScribe');
end;
