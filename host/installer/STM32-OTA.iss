#ifndef AppVersion
  #error AppVersion must be set by Build-Installer.ps1
#endif
#ifndef PublishDir
  #error PublishDir must be set by Build-Installer.ps1
#endif

#ifdef InternalTest
  #define AppName "STM32 OTA 联调版"
  #define SetupName "STM32-OTA-InternalTest-Setup"
  #define PackageProgId "Stm32Ota.InternalTest.FirmwarePackage"
#else
  #define AppName "STM32 OTA"
  #define SetupName "STM32-OTA-Setup"
  #define PackageProgId "Stm32Ota.FirmwarePackage"
#endif
#define AppExe "Stm32Ota.Gui.exe"

[Setup]
#ifdef InternalTest
AppId={{6100F307-5ECA-4B39-AD75-DAD1BC078511}
#else
AppId={{C4EBF029-96E7-4AF3-A703-7782FA88E831}
#endif
AppName={#AppName}
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.17134
OutputBaseFilename={#SetupName}
SetupIconFile=..\gui\Assets\Stm32Ota.ico
ShowLanguageDialog=no
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes

[Languages]
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKCU; Subkey: "Software\Classes\{#PackageProgId}"; ValueType: string; ValueName: ""; ValueData: "{#AppName} 离线固件包"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\{#PackageProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"",0"
Root: HKCU; Subkey: "Software\Classes\{#PackageProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" --import ""%1"""
Root: HKCU; Subkey: "Software\Classes\.otapkg\OpenWithProgids"; ValueType: string; ValueName: "{#PackageProgId}"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
const
  PackageExtension = 'Software\Classes\.otapkg';
  PackageChoice = 'Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.otapkg\UserChoice';

procedure CurStepChanged(CurStep: TSetupStep);
var
  DefaultHandler: String;
begin
  if CurStep <> ssPostInstall then Exit;
  { Respect both Explorer's explicit choice and the merged per-user/system default. }
  if RegValueExists(HKCU, PackageChoice, 'ProgId') then Exit;
  if RegQueryStringValue(HKCR, '.otapkg', '', DefaultHandler) and (DefaultHandler <> '') then Exit;
  if not RegWriteStringValue(HKCU, PackageExtension, '', '{#PackageProgId}') then
    Log('Could not register the default .otapkg handler.');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DefaultHandler: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  if RegQueryStringValue(HKCU, PackageExtension, '', DefaultHandler) and
     (CompareText(DefaultHandler, '{#PackageProgId}') = 0) then
  begin
    RegDeleteValue(HKCU, PackageExtension, '');
    RegDeleteKeyIfEmpty(HKCU, PackageExtension);
  end;
end;
