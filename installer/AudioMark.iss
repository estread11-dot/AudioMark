; Установщик редактора AudioMark (Inno Setup 6). Сборка: build.ps1
; Плеер ставится отдельно (AudioMarkPlayer.iss): каждый качает только то, что ему нужно.
#ifndef AppVersion
  #define AppVersion "1.8.3"
#endif

[Setup]
AppId={{8C2F4E1A-5B7D-4A9E-9C31-7E2D6F0A41B5}
AppName=AudioMark
AppVersion={#AppVersion}
AppVerName=AudioMark — редактор {#AppVersion}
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
  #define OutName "AudioMarkEditor-Setup"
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
VersionInfoDescription=Установка AudioMark — редактор

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Ярлыки:"
Name: "startmenuicon"; Description: "Создать ярлык в меню «Пуск»"; GroupDescription: "Ярлыки:"
Name: "assoc"; Description: "Открывать проекты AudioMark (.amproj) двойным щелчком"; GroupDescription: "Файлы:"

[Files]
Source: "..\build\publish\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[InstallDelete]
; до 1.7.0 плеер шёл вместе с редактором: при обновлении прежняя копия убирается
Type: filesandordirs; Name: "{app}\player"
; прежний рисунок значка .amtrack
Type: files; Name: "{app}\amtrack.ico"
Type: files; Name: "{app}\amtrack-2.ico"

[Icons]
Name: "{autoprograms}\AudioMark"; Filename: "{app}\AudioMark.exe"; Tasks: startmenuicon
Name: "{autodesktop}\AudioMark"; Filename: "{app}\AudioMark.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.amproj"; ValueType: string; ValueData: "AudioMark.Project"; Flags: uninsdeletevalue; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\AudioMark.Project"; ValueType: string; ValueData: "Проект AudioMark"; Flags: uninsdeletekey; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\AudioMark.Project\DefaultIcon"; ValueType: string; ValueData: "{app}\AudioMark.exe,0"; Tasks: assoc
Root: HKA; Subkey: "Software\Classes\AudioMark.Project\shell\open\command"; ValueType: string; ValueData: """{app}\AudioMark.exe"" ""%1"""; Tasks: assoc
; Файлы .amtrack: значок и двойной щелчок, который открывает отрезок в редакторе (выключается в меню «Файл»).
Root: HKA; Subkey: "Software\Classes\.amtrack"; ValueType: string; ValueData: "AudioMark.Track"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\AudioMark.Track"; ValueType: string; ValueData: "Отрезок AudioMark"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\AudioMark.Track\DefaultIcon"; ValueType: string; ValueData: "{app}\amtrack-3.ico"
Root: HKA; Subkey: "Software\Classes\AudioMark.Track\shell"; ValueType: string; ValueData: "edit"
Root: HKA; Subkey: "Software\Classes\AudioMark.Track\shell\edit"; ValueType: string; ValueData: "Изменить в AudioMark"
Root: HKA; Subkey: "Software\Classes\AudioMark.Track\shell\edit\command"; ValueType: string; ValueData: """{app}\AudioMark.exe"" ""%1"""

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

// Если двойной щелчок по .amtrack вёл в копию плеера из прежней папки редактора, запись убирается:
// отдельный плеер при запуске пропишет себя сам.
procedure CurStepChanged(CurStep: TSetupStep);
var
  Command: String;
begin
  if (CurStep = ssPostInstall)
    and RegQueryStringValue(HKCU, 'Software\Classes\AudioMark.Track\shell\open\command', '', Command)
    and (Pos(Lowercase(ExpandConstant('{app}\player\')), Lowercase(Command)) > 0) then
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\AudioMark.Track\shell\open');
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpFinished then
    WizardForm.FinishedLabel.Caption :=
      'AudioMark установлен в папку:' + #13#10 + ExpandConstant('{app}') + #13#10#13#10 +
      'Инструкция на русском языке: ' + ExpandConstant('{app}') + '\docs\Инструкция.html' + #13#10#13#10 +
      'Плеер для прослушивания отрезков ставится отдельно: AudioMarkPlayer-Setup.exe на той же странице загрузки.' + #13#10#13#10 +
      'При удалении программы ваши лекции, проекты и экспортированные файлы не затрагиваются.';
end;
