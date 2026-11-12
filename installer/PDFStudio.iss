; PDF Studio for Windows — Inno Setup 6 script.
; Build:  ISCC.exe /DAppVersion=1.0.0 /DSourceDir=..\publish\win-x64 installer\PDFStudio.iss
; Installs per-user by default (no admin prompt); "Install for all users" is offered on the first page.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef Arch
  #define Arch "x64"
#endif

#define AppName "PDF Studio"
#define AppExe "PDFStudio.exe"
#define ProgId "PDFStudio.Document"

[Setup]
AppId={{6C1F5B0E-2D8A-4E0B-9A57-3B2E1C9D7F41}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=PDF Studio
DefaultDirName={autopf}\PDF Studio
DefaultGroupName=PDF Studio
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.19041
OutputDir=..\artifacts
OutputBaseFilename=PDFStudio-Setup-{#AppVersion}-{#Arch}
SetupIconFile=..\src\PdfStudio.App\Assets\PDFStudio.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ChangesAssociations=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked
Name: "assoc"; Description: "Register PDF Studio for PDF files (adds it to “Open with” and Default apps)"
Name: "defaultapp"; Description: "Open Windows Settings to make PDF Studio the &default PDF app"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; ProgID — HKA is HKCU for per-user installs and HKLM for all-users installs.
Root: HKA; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: ""; ValueData: "PDF Document"; Flags: uninsdeletekey; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\{#ProgId}"; ValueType: string; ValueName: "FriendlyTypeName"; ValueData: "PDF Document"; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\{#ProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\Assets\pdf-document.ico"""; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\{#ProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: none; ValueName: "{#ProgId}"; Flags: uninsdeletevalue; Tasks: assoc
; Default-apps capabilities (Windows lists PDF Studio under Settings ▸ Apps ▸ Default apps).
Root: HKA; Subkey: "Software\PDF Studio\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#AppName}"; Flags: uninsdeletekey; Tasks: assoc
Root: HKA; Subkey: "Software\PDF Studio\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "View, edit, organise and convert PDF documents."; Tasks: assoc
Root: HKA; Subkey: "Software\PDF Studio\Capabilities"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: """{app}\{#AppExe}"",0"; Tasks: assoc
Root: HKA; Subkey: "Software\PDF Studio\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "{#ProgId}"; Tasks: assoc
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "{#AppName}"; ValueData: "Software\PDF Studio\Capabilities"; Flags: uninsdeletevalue; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#AppName}"; Flags: uninsdeletekey; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".pdf"; ValueData: ""; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\Applications\{#AppExe}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExe}"" ""%1"""; Tasks: assoc
; App Paths so "PDFStudio" works from Run / the command line.
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\{#AppExe}"; ValueType: string; ValueName: ""; ValueData: "{app}\{#AppExe}"; Flags: uninsdeletekey

[Run]
; Windows 10/11 don't let installers silently take over a file type; the user confirms in Settings.
Filename: "ms-settings:defaultapps?registeredAppUser=PDF%20Studio"; Flags: shellexec postinstall skipifsilent nowait; Description: "Choose PDF Studio as the default PDF app"; Tasks: defaultapp
Filename: "{app}\{#AppExe}"; Flags: postinstall skipifsilent nowait; Description: "Launch PDF Studio"

[UninstallDelete]
; Caches only. Settings, signatures, the encrypted API key and recovery files in %LOCALAPPDATA%\PDF Studio are kept
; unless the user removes them (Settings ▸ Privacy ▸ “Delete all local data”).
Type: filesandordirs; Name: "{localappdata}\PDF Studio\Thumbs"
