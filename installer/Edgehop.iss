; Inno Setup 6 script for the Edgehop installer. Don't compile it directly: run installer\build.ps1,
; which publishes the app into ..\publish first and passes the version.
;
; Per-user install (no admin rights), the same way the app runs: %LocalAppData%\Programs\Edgehop,
; Start menu shortcut, uninstaller in Settings > Apps. Settings, pairings and the device certificate in
; %AppData%\Edgehop are left alone, so an upgrade or reinstall needs no new pairing. (The app itself moves
; them there from %AppData%\DeviceShare, the folder of its former name, on first start.)

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#define AppName "Edgehop"
#define AppExe "Edgehop.exe"
#define PublishDir "..\publish"

[Setup]
; Never change AppId: upgrades and the uninstaller find earlier installs through it.
AppId={{E1489B90-0DB5-4E96-ADF3-25BFAE412C81}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; App.xaml.cs SingleInstanceMutexName and FormerInstanceMutexName (DeviceShare, the former name) without
; "Local\" (the session namespace is the default). While either runs, even hidden in the tray, setup
; and the uninstaller ask the user to exit it first.
AppMutex=Edgehop-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47,DeviceShare-7C1E4A52-3B0F-4C38-9E8B-2D5A6F1C9B47
OutputDir=..\dist
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\Edgehop\Assets\Edgehop.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Messages]
; The defaults name only Edgehop, but AppMutex also catches the app under its former name.
SetupAppRunningError=Setup has detected that %1 (or DeviceShare, its former name) is running.%n%nExit it from its icon in the notification area, then click OK to continue, or Cancel to exit.
UninstallAppRunningError=Uninstall has detected that %1 (or DeviceShare, its former name) is running.%n%nExit it from its icon in the notification area, then click OK to continue, or Cancel to exit.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; The app writes this value itself when "Start with Windows" is on (Config\Autostart.cs). Never create
; it here, but remove it on uninstall so Windows doesn't try to start a deleted program.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Edgehop"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; A silent install is the app updating itself (Update\Updater.cs, App.InstallUpdate): start it again, in the tray.
Filename: "{app}\{#AppExe}"; Parameters: "--tray"; Flags: nowait skipifnotsilent
