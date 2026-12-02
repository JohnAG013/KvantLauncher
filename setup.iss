[Setup]
AppId={{KVANT-LAUNCHER-UUID}}
AppName=KVANT Launcher
; C2: версия установщика. Источник правды — CurrentVersion в MainWindow.xaml.cs:
; релизный CI передаёт её через ISCC /DAppVersion=..., здесь — дефолт для
; локальной сборки установщика.
#ifndef AppVersion
  #define AppVersion "1.2.0_Alpha"
#endif
AppVersion={#AppVersion}
; Ставим в локальную папку пользователя: не нужны права админа,
; не пишем в системные папки, SmartScreen и антивирусы меньше триггерятся
DefaultDirName={localappdata}\KVANTLauncher
DefaultGroupName=KVANT Launcher
UninstallDisplayIcon={app}\logo.ico
SetupIconFile=logo.ico
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=Installer
OutputBaseFilename=KVANT_Launcher_Setup
; lowest = установка без требований администратора
PrivilegesRequired=lowest
; D1: подпись деинсталлятора (unins000.exe) на этапе компиляции.
; Включается ТОЛЬКО когда сборщик передал /SMySign=... и /DSignToolName=MySign
; (CI с секретом WINDOWS_CERT_BASE64); локальная сборка без этих параметров
; работает как раньше и сертификат не требует.
#ifdef SignToolName
SignTool={#SignToolName}
SignedUninstaller=yes
#endif

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительно:";

[Files]
; Копируем все файлы приложения
Source: "bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "icon.png"; DestDir: "{app}"; Flags: ignoreversion
Source: "logo_green.png"; DestDir: "{app}"; Flags: ignoreversion
Source: "bg_minecraft_launcher.png"; DestDir: "{app}"; Flags: ignoreversion
Source: "logo.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\KVANT Launcher"; Filename: "{app}\KVANTLauncher.exe"; IconFilename: "{app}\logo.ico"
Name: "{autodesktop}\KVANT Launcher"; Filename: "{app}\KVANTLauncher.exe"; Tasks: desktopicon; IconFilename: "{app}\logo.ico"

[Run]
Filename: "{app}\KVANTLauncher.exe"; Description: "Запустить лаунчер"; Flags: nowait postinstall skipifsilent

[Code]
// Данные игры (saves/mods/screenshots) удаляем ТОЛЬКО по явному согласию пользователя:
// они копались часами, молча удалять их нельзя. При тихой деинсталляции (/SILENT)
// вопрос подавляется и возвращается Default = IDNO, т.е. данные сохраняются.
var
  DeleteGameData: Boolean;

function InitializeUninstall(): Boolean;
begin
  DeleteGameData := False;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    DeleteGameData := SuppressibleMsgBox(
      'Удалить данные игры (миры, моды, ресурсы, скриншоты)?' + #13#10 + #13#10 +
      'Эти файлы восстановить невозможно. Если выбрать «Нет», миры, моды и скриншоты' +
      ' останутся в папке — их можно сохранить или скопировать.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    AppDir := ExpandConstant('{app}');

    // Системные папки лаунчера (versions/libraries/assets/runtime лежат в {app} —
    // DefaultDirName={localappdata}\KVANTLauncher, там же живут данные игры)
    DelTree(AppDir + '\versions', True, True, True);
    DelTree(AppDir + '\libraries', True, True, True);
    DelTree(AppDir + '\assets', True, True, True);
    DelTree(AppDir + '\runtime', True, True, True);
    // Скачанная лаунчером Java (~180 МБ) — раньше из списка очистки выпала
    DelTree(AppDir + '\java-runtime', True, True, True);
    // DelTree(AppDir + '\logs', True, True, True); // оставляем логи для диагностики

    // Конфиги удаляем (путь абсолютный: %LOCALAPPDATA%\KVANTLauncher\launcher_config.json = {app})
    DeleteFile(AppDir + '\launcher_config.json');
    DeleteFile(AppDir + '\dev_log.txt');

    if DeleteGameData then
      // Согласие получено: полная очистка {app}, включая saves/mods/resourcepacks/shaderpacks/screenshots
      DelTree(AppDir, True, True, True)
    else
      // Данные игры не трогаем: корень удалится сам, только если пользователь
      // уже почистил миры/моды вручную
      RemoveDir(AppDir);
  end;
end;