; Установщик AudioMark (Inno Setup 6). Сборка: build.ps1
#ifndef AppVersion
  #define AppVersion "1.6.0"
#endif

[Setup]
AppId={{8C2F4E1A-5B7D-4A9E-9C31-7E2D6F0A41B5}
AppName=AudioMark
AppVersion={#AppVersion}
AppVerName=AudioMark {#AppVersion}
AppPublisher=AudioMark
DefaultDirName={autopf}\AudioMark
DefaultGroupName=AudioMark
DisableDirPage=no
DisableProgramGroupPage=yes
DisableWelcomePage=no
UsePreviousAppDir=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\dist
#ifndef OutName
  #define OutName "Setup"
#endif
OutputBaseFilename={#OutName}
SetupIconFile=..\assets\icon\AudioMark.ico
UninstallDisplayIcon={app}\AudioMark.exe
UninstallDisplayName=AudioMark
WizardStyle=modern
ShowLanguageDialog=no
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMADictionarySize=524288
LZMANumFastBytes=273
ChangesAssociations=yes
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription=Установка AudioMark

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Ярлыки:"
Name: "startmenuicon"; Description: "Создать ярлык в меню «Пуск»"; GroupDescription: "Ярлыки:"
Name: "assoc"; Description: "Открывать проекты AudioMark (.amproj) двойным щелчком"; GroupDescription: "Файлы:"

[Files]
Source: "..\build\publish\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{autoprograms}\AudioMark"; Filename: "{app}\AudioMark.exe"; Tasks: startmenuicon
Name: "{autodesktop}\AudioMark"; Filename: "{app}\AudioMark.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.amproj"; ValueType: string; ValueData: "AudioMark.Project"; Flags: uninsdeletevalue; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\AudioMark.Project"; ValueType: string; ValueData: "Проект AudioMark"; Flags: uninsdeletekey; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\AudioMark.Project\DefaultIcon"; ValueType: string; ValueData: "{app}\AudioMark.exe,0"; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\AudioMark.Project\shell\open\command"; ValueType: string; ValueData: """{app}\AudioMark.exe"" ""%1"""; Tasks: assoc
; Значок файлов .amtrack. Открытие двойным щелчком включается в настройках плеера.
Root: HKA; Subkey: "Software\Classes\.amtrack"; ValueType: string; ValueData: "AudioMark.Track"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\AudioMark.Track"; ValueType: string; ValueData: "Отрезок AudioMark"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\AudioMark.Track\DefaultIcon"; ValueType: string; ValueData: "{app}\player\amtrack.ico"

[Run]
Filename: "{app}\AudioMark.exe"; Description: "Запустить AudioMark"; Flags: nowait postinstall skipifsilent
; после обновления «Установить сейчас» программа запускается снова (установщик вызван с /RELAUNCH=1)
Filename: "{app}\AudioMark.exe"; Flags: nowait; Check: WantsRelaunch
Filename: "{app}\docs\Инструкция.html"; Description: "Открыть инструкцию"; Flags: nowait postinstall skipifsilent shellexec unchecked

[UninstallDelete]
; Удаляется только рабочий кеш волны. Лекции, проекты, экспортированные файлы и настройки пользователя не затрагиваются.
Type: filesandordirs; Name: "{localappdata}\AudioMark\cache"

[Code]
function WantsRelaunch: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpFinished then
    WizardForm.FinishedLabel.Caption :=
      'AudioMark установлен в папку:' + #13#10 + ExpandConstant('{app}') + #13#10#13#10 +
      'Инструкция на русском языке: ' + ExpandConstant('{app}') + '\docs\Инструкция.html' + #13#10#13#10 +
      'При удалении программы ваши лекции, проекты и экспортированные файлы не затрагиваются.';
end;
