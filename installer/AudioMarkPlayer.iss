; Установщик «AudioMark Плеер» (Inno Setup 6). Сборка: build.ps1
; Отдельная программа со своим идентификатором: ставится и удаляется независимо от AudioMark.
#ifndef AppVersion
  #define AppVersion "1.8.0"
#endif

[Setup]
AppId={{3E7B9D52-6A1C-4F08-B2D4-91C5A7E0F3B6}
AppName=AudioMark Плеер
AppVersion={#AppVersion}
AppVerName=AudioMark Плеер {#AppVersion}
AppPublisher=AudioMark
DefaultDirName={autopf}\AudioMark Player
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
  #define OutName "AudioMarkPlayer-Setup"
#endif
OutputBaseFilename={#OutName}
SetupIconFile=..\assets\icon\AudioMark.ico
UninstallDisplayIcon={app}\AudioMarkPlayer.exe
UninstallDisplayName=AudioMark Плеер
WizardStyle=modern
ShowLanguageDialog=no
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
LZMADictionarySize=524288
LZMANumFastBytes=273
ChangesAssociations=yes
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription=Установка AudioMark Плеер

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Ярлыки:"
Name: "startmenuicon"; Description: "Создать ярлык в меню «Пуск»"; GroupDescription: "Ярлыки:"

[Files]
Source: "..\build\publish-player\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Registry]
; Значок файлов .amtrack. Открытие двойным щелчком включается в настройках самого плеера.
Root: HKA; Subkey: "Software\Classes\.amtrack"; ValueType: string; ValueData: "AudioMark.Track"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\AudioMark.Track"; ValueType: string; ValueData: "Отрезок AudioMark"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\AudioMark.Track\DefaultIcon"; ValueType: string; ValueData: "{app}\amtrack.ico"

[Icons]
Name: "{autoprograms}\AudioMark Плеер"; Filename: "{app}\AudioMarkPlayer.exe"; Tasks: startmenuicon
Name: "{autodesktop}\AudioMark Плеер"; Filename: "{app}\AudioMarkPlayer.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\AudioMarkPlayer.exe"; Description: "Запустить AudioMark Плеер"; Flags: nowait postinstall skipifsilent
; после обновления «Установить сейчас» плеер запускается снова (установщик вызван с /RELAUNCH=1)
Filename: "{app}\AudioMarkPlayer.exe"; Flags: nowait; Check: WantsRelaunch

[UninstallDelete]
; Удаляется только временная папка плеера. Отрезки, настройки и скачанные голоса не затрагиваются.
Type: filesandordirs; Name: "{localappdata}\AudioMark\player-cache"

[Code]
function WantsRelaunch: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpFinished then
    WizardForm.FinishedLabel.Caption :=
      'AudioMark Плеер установлен в папку:' + #13#10 + ExpandConstant('{app}') + #13#10#13#10 +
      'Плеер показывает отрезки, экспортированные из AudioMark. Папки с отрезками задаются кнопкой «Папки…».' + #13#10#13#10 +
      'При удалении программы ваши отрезки не затрагиваются.';
end;
