using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Linq;
using System.Net.Http;
using Newtonsoft.Json;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.Version;
using CmlLib.Core.Installer.Forge;
using CmlLib.Core.Installers;
using CmlLib.Core.ProcessBuilder;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using System.Windows.Media.Media3D;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Controls;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using System.Text;
using System.Threading;
using Brushes = System.Windows.Media.Brushes;
using System.Windows.Interop;
using CmlLib.Core.Auth.Microsoft;
using CmlLib.Core.Auth.Microsoft.Sessions;
using System.Windows.Documents;

namespace KVANTLauncher;

/// <summary>
/// Логика взаимодействия для MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly MinecraftPath _path;
    private readonly MinecraftLauncher _launcher;
    private string? _currentSkinPath;
    private NotifyIcon? _trayIcon;
    private string? _currentViewedScreenshot;
    private Dictionary<string, int> _conflictStats = new Dictionary<string, int>();
    private int _restartCount = 0;
    private int _disabledModsCount = 0;
    private CancellationTokenSource? _launchCts;
    private bool _isSettingsLoading = false;
    private MSession? _session;
    private string _currentAuthType = "Offline";
    /// <summary>clientToken сессии Ely.by (A1/N3): без него валидацию токена при старте не выполняем.</summary>
    private string? _elyClientToken;
    // C8: EULA принято? Пока false — экран EULA открыт и «ЗАПУСТИТЬ» заблокирована.
    private bool _eulaAccepted = false;
    private HashSet<string> _availableOptiFineVersions = new();
    private HashSet<string> _availableNeoForgeVersions = new();
    private HashSet<string> _availableFabricVersions = new();
    private HashSet<string> _availableQuiltVersions = new();


    // --- Параметры для обновлений и хостинга ---
    // C2: ЕДИНСТВЕННЫЙ источник версии. XAML читает её через x:Static,
    // CI (release.yml) — при publish, сборке установщика и манифесте обновления.
    public const string CurrentVersion = "1.2.0 Alpha";
    // Ссылка на файл с информацией об обновлениях
    private const string UpdateInfoUrl = "https://raw.githubusercontent.com/JohnAG013/KvantLauncher/main/update_info.json";

    // ===== D8: СВОЙ Azure App Registration для Microsoft-входа =====
    // Пустая строка = публичный Client ID из библиотеки CmlLib (как раньше).
    // Как создать свой (рекомендуется для продукта):
    //  1. Azure Portal → App registrations → New registration.
    //  2. Supported account types: "Accounts in any organizational directory and
    //     personal Microsoft accounts" (значение common).
    //  3. Redirect URI (тип "Mobile and desktop applications"):
    //     https://login.microsoftonline.com/common/oauth2/nativeclient
    //  4. Вставить Application (client) ID сюда:
    private const string MicrosoftClientId = "";

    // Метод для логирования ошибок лаунчера (никогда не бросает исключений)
    private void LogError(string message, Exception? ex = null)
        => Services.LauncherLog.Error(message, ex);

    // ===== C10: статус-бар с двумя каналами =====
    // TxtStatus      — постоянное состояние (прогресс загрузок, ошибки, вход).
    // TxtStatusFlash — краткие подтверждения («Скопировано!», «Папка создана»):
    //                  показываются отдельной строкой и исчезают через несколько
    //                  секунд, поэтому больше не затирают прогресс/ошибки.
    private System.Windows.Threading.DispatcherTimer? _flashTimer;

    private void ShowFlashStatus(string message, int milliseconds = 4000)
    {
        if (TxtStatusFlash == null) return;
        TxtStatusFlash.Text = message;
        TxtStatusFlash.Visibility = Visibility.Visible;

        if (_flashTimer == null)
        {
            _flashTimer = new System.Windows.Threading.DispatcherTimer();
            _flashTimer.Tick += (_, _) =>
            {
                _flashTimer.Stop();
                TxtStatusFlash.Text = "";
                TxtStatusFlash.Visibility = Visibility.Collapsed;
            };
        }
        _flashTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _flashTimer.Stop();
        _flashTimer.Start();
    }

    // --- Миграция данных из старой установки в ProgramData ---
    private void MigrateFromProgramData(string newPath)
    {
        try
        {
            string oldPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "KVANTLauncher");
            if (!Directory.Exists(oldPath) || System.IO.Path.GetFullPath(oldPath) == System.IO.Path.GetFullPath(newPath))
                return;
            // Если новая папка уже существует с данными — не трогаем старую
            if (Directory.Exists(newPath) &&
                (Directory.GetFileSystemEntries(newPath).Length > 0 || !Directory.EnumerateFileSystemEntries(oldPath).Any()))
                return;

            Directory.CreateDirectory(newPath);
            foreach (var entry in Directory.GetFileSystemEntries(oldPath))
            {
                string name = System.IO.Path.GetFileName(entry);
                string dest = System.IO.Path.Combine(newPath, name);
                if (Directory.Exists(entry))
                {
                    if (Directory.Exists(dest)) continue;
                    Directory.Move(entry, dest);
                }
                else
                {
                    if (File.Exists(dest)) continue;
                    File.Move(entry, dest);
                }
            }
            Services.LauncherLog.Info($"Данные перенесены из {oldPath} в {newPath}");
        }
        catch (Exception ex)
        {
            LogError("Ошибка миграции из ProgramData", ex);
        }
    }

    // --- Счётчик модов, отключённых прошлой попыткой авто-исправления ---
    private void CountDisabledMods()
    {
        _disabledModsCount = 0;
        try
        {
            string modsPath = System.IO.Path.Combine(_path.BasePath, "mods");
            if (Directory.Exists(modsPath))
                _disabledModsCount = Directory.GetFiles(modsPath, "*.jar.disabled").Length;
        }
        catch (Exception ex)
        {
            LogError("Ошибка подсчёта отключённых модов", ex);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
        public MEMORYSTATUSEX()
        {
            this.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    // ===== DWM Dark Title Bar =====
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int useDarkMode = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDarkMode, sizeof(int));
        }
        catch { LogError("Необработанное исключение в блоке try"); }
    }

    public MainWindow()
    {
        InitializeComponent();
        Title = $"KVANT Launcher v{CurrentVersion}";
        Services.LauncherLog.Info($"Лаунчер запущен (v{CurrentVersion})");
        ApplyDarkTitleBar();
        
        // 1. Инициализация пути: папка KVANTLauncher в LOCALAPPDATA
        // Используем локальную папку приложения, чтобы не требовать админа и не писать в системные папки
        var localPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KVANTLauncher");
        MigrateFromProgramData(localPath);
        _path = new MinecraftPath(localPath);
        
        // 2. Инициализация лаунчера
        _launcher = new MinecraftLauncher(_path);
        
        // 3. Добавление обработчиков событий для прогресса (4.x стиль)
        _launcher.FileProgressChanged += (s, e) =>
        {
            Dispatcher.Invoke(() =>
            {
                TxtStatus.Text = $"{e.Name} - {e.ProgressedTasks}/{e.TotalTasks}";
            });
        };
        _launcher.ByteProgressChanged += (s, e) =>
        {
            Dispatcher.Invoke(() =>
            {
                if (e.TotalBytes > 0)
                    PbStatus.Value = (double)e.ProgressedBytes / e.TotalBytes * 100;
            });
        };

        EnsureStandardFolders();
        Loaded += MainWindow_Loaded;
        Loaded += async (s, e) => await CheckForUpdates(); // Проверка обновлений при запуске
        TxtNickname.TextChanged += TxtNickname_TextChanged;
        this.MouseMove += MainWindow_MouseMove;

        // Установка иконки окна программно для надежности (Taskbar & Alt-Tab)
        try {
            string icoPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logo.ico");
            if (System.IO.File.Exists(icoPath))
            {
                using (var stream = new System.IO.FileStream(icoPath, System.IO.FileMode.Open, System.IO.FileAccess.Read))
                {
                    this.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(stream, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                }
            }
            else
            {
                string assemblyName = System.Reflection.Assembly.GetExecutingAssembly().GetName().Name ?? "KVANTLauncher";
                this.Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri($"pack://application:,,,/{assemblyName};component/logo_green.png"));
            }
        } catch { LogError("Необработанное исключение в блоке try"); }
    }

    // ===== Custom Title Bar Handlers =====
    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // Double-click to maximize/restore
            this.WindowState = this.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }
        else
        {
            this.DragMove();
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
    {
        this.WindowState = WindowState.Minimized;
    }

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        this.WindowState = this.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        this.Close();
    }

    private void MainWindow_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // Эффект параллакса - фон движется чуть-чуть вслед за мышкой
        var pos = e.GetPosition(this);
        double centerX = this.ActualWidth / 2;
        double centerY = this.ActualHeight / 2;

        double offX = (pos.X - centerX) / 40;
        double offY = (pos.Y - centerY) / 40;

        BgTranslate.X = -offX;
        BgTranslate.Y = -offY;
    }

    private System.Timers.Timer? _nicknameTimer;
    private void TxtNickname_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_isSettingsLoading) return; // Игнорируем авто-смену при загрузке конфига
        
        _nicknameTimer?.Stop();
        _nicknameTimer = new System.Timers.Timer(800);
        _nicknameTimer.Elapsed += (s, ev) =>
        {
            _nicknameTimer.Stop();
            Dispatcher.Invoke(() => UpdateAvatarByName(TxtNickname.Text ?? "Player"));
        };
        _nicknameTimer.Start();
    }

    private void UpdateAvatarByName(string nickname)
    {
        if (string.IsNullOrEmpty(nickname)) nickname = "Player";
        if (!string.IsNullOrEmpty(_currentSkinPath) && System.IO.File.Exists(_currentSkinPath)) return;

        // Если активен Ely.by, сразу берем полный скин и вырезаем лицо
        // т.к. их старое API аватарок ( /avatars/nickname ) часто возвращает 404
        // F: URL берётся из того же списка зеркал, что и HandleSkinError —
        // индекс 0 всегда совпадает с основным источником.
        var mirrors = GetSkinMirrors(nickname);
        if (_currentAuthType == "ElyBy")
            TxtStatus.Text = Services.Localization.Format("Status_SkinLoadingEly", nickname);
        else
            TxtStatus.Text = Services.Localization.Format("Status_SkinLoadingImage", nickname);
        UpdateSkinByUrl(mirrors[0], nickname, 0);
    }

    /// <param name="mirrorIndex">Позиция url в цепочке зеркал (<see cref="GetSkinMirrors"/>):
    /// 0 — основной источник, дальше — запасные.</param>
    private async void UpdateSkinByUrl(string url, string nickname, int mirrorIndex = 0)
    {
        try
        {
            using var response = await Services.Http.GetAsync(url,
                userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
                timeout: TimeSpan.FromSeconds(5));
            if (!response.IsSuccessStatusCode)
            {
                HandleSkinError(mirrorIndex, nickname);
                return;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length < 300 && !url.Contains("mc-heads"))
            {
                HandleSkinError(mirrorIndex, nickname);
                return;
            }

            Dispatcher.Invoke(() => {
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                using (var ms = new System.IO.MemoryStream(bytes))
                {
                    bitmap.BeginInit();
                    bitmap.StreamSource = ms;
                    bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze();
                }

                ImageSource finalSource = bitmap;
                
                // Если это файл скина (размеры 64x64, 64x32 или кратные), вырезаем лицо
                if (bitmap.PixelWidth >= 64 && (bitmap.PixelWidth == bitmap.PixelHeight || bitmap.PixelWidth == bitmap.PixelHeight * 2))
                {
                    finalSource = GetFaceFromSkin(bitmap);
                }

                ImgSkinHead.Source = finalSource;
                BtnSkin.Tag = finalSource;
                TxtStatus.Text = Services.Localization.Get("Status_SkinLoaded");
            });
        }
        catch 
        {
            Dispatcher.Invoke(() => HandleSkinError(mirrorIndex, nickname));
        }
    }

    private ImageSource GetFaceFromSkin(System.Windows.Media.Imaging.BitmapSource skin)
    {
        try
        {
            // В Minecraft скинах лицо находится в области 8,8 размером 8x8 (относительно 64x64)
            int w = skin.PixelWidth;
            int scale = w / 64;
            int faceSize = 8 * scale;
            
            // Вырезаем основное лицо
            var face = new System.Windows.Media.Imaging.CroppedBitmap(skin, new Int32Rect(8 * scale, 8 * scale, faceSize, faceSize));
            
            // Пытаемся наложить второй слой (шлем/очки), если он есть
            // Он находится в 40,8
            try
            {
                var visual = new DrawingVisual();
                using (var context = visual.RenderOpen())
                {
                    context.DrawImage(face, new Rect(0, 0, faceSize, faceSize));
                    var hat = new System.Windows.Media.Imaging.CroppedBitmap(skin, new Int32Rect(40 * scale, 8 * scale, faceSize, faceSize));
                    context.DrawImage(hat, new Rect(0, 0, faceSize, faceSize));
                }
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(faceSize, faceSize, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(visual);
                return rtb;
            }
            catch { return face; }
        }
        catch { return skin; }
    }

    /// <summary>
    /// F: официальный порядок зеркал аватара. Раньше следующее зеркало выбиралось
    /// по подстрокам текущего URL («skin.ely.by», «nickname») — смена формата URL
    /// молча ломала цепочку, а ветка !Contains("nickname") была мертва: такой URL
    /// нигде не строится. Теперь порядок задан явно и проверяем.
    /// </summary>
    private string[] GetSkinMirrors(string nickname) => _currentAuthType == "ElyBy"
        ? new[]
        {
            $"https://skin.ely.by/avatars/face/nickname/{nickname}",
            $"https://mc-heads.net/avatar/{nickname}/100"
        }
        : new[]
        {
            $"https://mc-heads.net/avatar/{nickname}/100"
        };

    /// <summary>Берёт следующее зеркало после сбоя <paramref name="mirrorIndex"/>
    /// или дефолтный скин, когда цепочка исчерпана.</summary>
    private void HandleSkinError(int mirrorIndex, string nickname)
    {
        var mirrors = GetSkinMirrors(nickname);
        int next = mirrorIndex + 1;
        if (next < mirrors.Length)
            UpdateSkinByUrl(mirrors[next], nickname, next);
        else
            LoadDefaultSkin();
    }

    private void LoadDefaultSkin()
    {
        try
        {
            // Используем CRAVATAR для дефолта (Steve)
            string defaultUrl = "https://cravatar.eu/helm/Steve/100";
            var bitmap = new System.Windows.Media.Imaging.BitmapImage(new Uri(defaultUrl));
            ImgSkinHead.Source = bitmap;
            BtnSkin.Tag = bitmap;
        }
        catch { LogError("Необработанное исключение в блоке try"); }
    }

    private void EnsureStandardFolders()
    {
        string[] folders = { "mods", "resourcepacks", "shaderpacks", "screenshots", "saves" };
        foreach (var folder in folders)
        {
            var path = System.IO.Path.Combine(_path.BasePath, folder);
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        CountDisabledMods(); // Считаем отключенные моды при запуске
        if (_disabledModsCount > 0)
        {
            TxtStatus.Text = Services.Localization.Format("Status_DisabledMods", _disabledModsCount);
            // Можно добавить балун или меню для восстановления
        }
        SetupRamSlider();
        LoadSettings();
        LblVersion.Text = $"v{CurrentVersion}";

        // C8: первым делом — EULA: пока не принята, запуск игры заблокирован
        if (!_eulaAccepted)
        {
            EulaOverlay.Visibility = Visibility.Visible;
            BtnPlay.IsEnabled = false;
            TxtStatus.Text = Services.Localization.Get("Status_AcceptEula");
        }

        // A1/N3: проверяем восстановленные сессии в фоне — не блокируем загрузку версий
        _ = ValidateRestoredAuthAsync();
        
        // Запускаем загрузку модов в фоне, чтобы не заставлять пользователя ждать
        _ = FetchModListsAsync(); 
        
        await LoadVersions(); // Грузим версии (с фолбэками если списки еще не готовы)
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        SaveSettings(); // Сохраняем при закрытии
        DisposeTrayIcon(); // Иначе иконка в трее останется «висячей» после выхода
        base.OnClosing(e);
    }

    private bool SaveSettings()
    {
        try
        {
            var config = new LauncherConfig
            {
                Nickname = TxtNickname.Text,
                SelectedVersion = ComboVersions.SelectedItem?.ToString() ?? "",
                RAM = (int)SliderRAM.Value,
                LauncherBehavior = ComboLauncherBehavior.SelectedIndex,
                ShowSnapshots = CheckShowSnapshots.IsChecked ?? false,
                ShowModded = CheckShowModded.IsChecked ?? true,
                ShowOld = CheckShowOld.IsChecked ?? false,
                FastLaunch = CheckFastLaunch.IsChecked ?? true,
                SkinPath = _currentSkinPath,
                ConflictStats = _conflictStats,
                AuthType = _currentAuthType,
                // Секреты пишем ТОЛЬКО для актуального способа входа: раньше сюда
                // без разбора попадал токен текущей сессии (Microsoft-токен уезжал в ElyByToken).
                ElyByToken = _currentAuthType == "ElyBy" ? _session?.AccessToken : null,
                ElyByUsername = _currentAuthType == "ElyBy" ? _session?.Username : null,
                ElyByUuid = _currentAuthType == "ElyBy" ? _session?.UUID : null,
                ElyByClientToken = _currentAuthType == "ElyBy" ? _elyClientToken : null,
                // A1: сессия Microsoft наконец-то реально сохраняется (поле было объявлено,
                // но не заполнялось — после рестарта аккаунт «терялся»)
                MicrosoftSessionJson = _currentAuthType == "Microsoft" && _session != null
                    ? JsonConvert.SerializeObject(_session)
                    : null,
                EulaAccepted = _eulaAccepted,
                Language = Services.Localization.CurrentLanguage
            };

            // Абсолютный путь + DPAPI для токенов (см. Services/ConfigStore).
            // При ошибке пользователь видит её в статус-баре — раньше catch молча глотал всё.
            if (!Services.ConfigStore.Save(config, out string? error))
            {
                if (TxtStatus != null)
                    TxtStatus.Text = Services.Localization.Format("Status_SettingsNotSavedLog", error == null ? "" : ": " + error, Services.LauncherLog.LogFilePath);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogError("Ошибка сохранения настроек", ex);
            if (TxtStatus != null) TxtStatus.Text = Services.Localization.Get("Status_SettingsNotSaved");
            return false;
        }
    }

    /// <summary>
    /// Смена языка живьём: переключаем культуру (XAML-биндинги обновятся через "Item[]",
    /// code-behind берёт строки через Get/Format при следующем обращении) и сразу сохраняем.
    /// </summary>
    private void ComboLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSettingsLoading) return; // присвоение индекса при загрузке — не пользовательское действие
        if (ComboLanguage.SelectedItem is ComboBoxItem item && item.Tag is string iso2)
        {
            Services.Localization.SetLanguage(iso2);
            RefreshRuntimeLabels(); // подписи из code-behind биндинг не обновит
            SaveSettings();
        }
    }

    /// <summary>
    /// Перерисовка подписей, которые code-behind выставлял литералом (биндинга у них нет).
    /// Срабатывает при смене языка; состояния (запуск/проверка/вход) сохраняются.
    /// </summary>
    private void RefreshRuntimeLabels()
    {
        try
        {
            BtnPlay.Content = IsCancelLabel(BtnPlay.Content)
                ? Services.Localization.Get("Main_Cancel")
                : Services.Localization.Get("Main_Play");

            BtnVerifyFiles.Content = _verifyCts != null
                ? Services.Localization.Get("Main_CancelDots")
                : Services.Localization.Get("Main_VerifyFiles");

            // Пока не вошли — кнопка входа; после входа там ELY.BY/MICROSOFT (бренд, не переводим)
            if (_session == null && _currentAuthType == "Offline")
                BtnLogin.Content = Services.Localization.Get("Main_Login");
        }
        catch { /* окно могло ещё не построиться */ }
    }

    // Кнопка «СОХРАНИТЬ ВСЁ»: ранее была привязана к BtnSettings_Click и только
    // закрывала оверлей, ничего не сохраняя (настройки долетали лишь при закрытии окна).
    private void BtnSaveSettings_Click(object sender, RoutedEventArgs e)    {
        if (!SaveSettings()) return;

        SettingsOverlay.Visibility = Visibility.Collapsed;
        MainBar.Visibility = Visibility.Visible;
        BackgroundElements.Visibility = Visibility.Visible;
        TxtStatus.Text = Services.Localization.Get("Status_SettingsSaved");
    }

    private void LoadSettings()
    {
        _isSettingsLoading = true; // Блокируем таймер
        // Язык: ставим до чтения конфига (он уже применён в App.OnStartup);
        // присвоение под флагом не триггерит смену языка в SelectionChanged
        ComboLanguage.SelectedIndex = Services.Localization.CurrentLanguage == "ru" ? 0 : 1;
        try
        {
            var config = Services.ConfigStore.Load();
            if (config != null)
            {
                TxtNickname.Text = config.Nickname;
                SliderRAM.Value = config.RAM;
                ComboLauncherBehavior.SelectedIndex = config.LauncherBehavior;
                CheckShowSnapshots.IsChecked = config.ShowSnapshots;
                CheckShowModded.IsChecked = config.ShowModded;
                CheckShowOld.IsChecked = config.ShowOld;
                CheckFastLaunch.IsChecked = config.FastLaunch;
                _currentSkinPath = config.SkinPath;
                _conflictStats = config.ConflictStats ?? new Dictionary<string, int>();
                _currentAuthType = config.AuthType ?? "Offline";
                _eulaAccepted = config.EulaAccepted;

                if (_currentAuthType == "ElyBy" && !string.IsNullOrEmpty(config.ElyByToken))
                {
                    _session = new MSession(config.ElyByUsername, config.ElyByToken, config.ElyByUuid);
                    _elyClientToken = config.ElyByClientToken;
                    TxtNickname.Text = _session.Username;
                    BtnLogin.Content = "ELY.BY";
                    BtnLogin.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                    BtnLogin.Foreground = Brushes.White;
                    BtnLogin.FontWeight = FontWeights.Bold;
                }
                else if (_currentAuthType == "Microsoft")
                {
                    // A1: восстанавливаем сохранённую сессию Microsoft.
                    // Раньше читался только AuthType — кнопка красилась в «MICROSOFT»,
                    // а _session оставался null и игра тихо стартовала в офлайн-режиме.
                    _session = TryRestoreSession(config.MicrosoftSessionJson);
                    BtnLogin.Content = "MICROSOFT";
                    BtnLogin.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                    BtnLogin.Foreground = Brushes.White;
                    BtnLogin.FontWeight = FontWeights.Bold;
                }

                // После восстановления всего — один раз обновляем скин
                UpdateAvatarByName(TxtNickname.Text ?? "Player");

                if (!string.IsNullOrEmpty(config.SelectedVersion))
                {
                    foreach (var item in ComboVersions.Items)
                    {
                        if (item.ToString() == config.SelectedVersion)
                        {
                            ComboVersions.SelectedItem = item;
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception ex) { LogError("Ошибка чтения настроек", ex); }
        finally
        {
            _isSettingsLoading = false;
        }
    }

    private void SetupRamSlider()
    {
        var memStatus = new MEMORYSTATUSEX();
        if (GlobalMemoryStatusEx(memStatus))
        {
            // Получаем общий объем ОЗУ в МБ (из байтов)
            int totalRamMb = (int)(memStatus.ullTotalPhys / (1024 * 1024));

            // F: запас на ОС/браузер — 1 ГБ на машинах ≥ 8 ГБ, иначе 0.5 ГБ.
            // Раньше максимум был вся физическая память целиком: выбор «сколько можно»
            // уводил систему в своп.
            int reserveMb = totalRamMb >= 8192 ? 1024 : 512;
            int usableRamMb = Math.Max(totalRamMb - reserveMb, 512);

            // Округляем до ближайшего кратного 512 вниз для слайдера
            int maxSliderRam = (usableRamMb / 512) * 512;
            
            SliderRAM.Maximum = maxSliderRam;
            
            // Если текущее значение больше максимума (мало ли), сбрасываем на 2ГБ или максимум
            if (SliderRAM.Value > maxSliderRam)
                SliderRAM.Value = Math.Min(2048, maxSliderRam);
        }
    }

    private async Task LoadVersions()
    {
        // Страховка: _launcher создаётся в конструкторе — до этого вызывать загрузку нельзя
        // (в реальности срабатывает только при событии из XAML до конца конструктора).
        if (_launcher is null) return;
        TxtStatus.Text = Services.Localization.Get("Status_LoadingVersions");
        try
        {
            // Используем Task.Run для выполнения в фоновом потоке
            var allVersions = await Task.Run(async () => await _launcher.GetAllVersionsAsync());
            UpdateVersionList(allVersions);
            TxtStatus.Text = Services.Localization.Get("Main_StatusReady");
        }
        catch (Exception ex)
        {
            // Mojang заблокирован или нет интернета.
            LogError("Не удалось загрузить список версий", ex);
            TxtStatus.Text = Services.Localization.Format("Status_MojangOffline");
        }
    }

    private void UpdateVersionList(System.Collections.IEnumerable versions)
    {
        try 
        {
            var currentSelected = ComboVersions.SelectedItem?.ToString();
            ComboVersions.Items.Clear();
            
            bool showSnapshots = CheckShowSnapshots.IsChecked ?? false;
            bool showModded = CheckShowModded.IsChecked ?? true;
            bool showOld = CheckShowOld.IsChecked ?? false;
            
            // Собираем все версии в упорядоченный список
            var orderedItems = new List<string>();
            var alreadyModded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (object item in versions)
            {
                dynamic? v = item;
                if (item is System.Collections.DictionaryEntry entry) v = entry.Value;
                if (v == null) continue;

                    string? name = v.Name;
                    string type = v.Type.ToString();
                    if (string.IsNullOrEmpty(name)) continue;

                // Фильтрация по типу
                    if (type.Equals("snapshot", StringComparison.OrdinalIgnoreCase) && !showSnapshots) continue;
                    if ((type.Equals("oldalpha", StringComparison.OrdinalIgnoreCase) || 
                         type.Equals("oldbeta", StringComparison.OrdinalIgnoreCase)) && !showOld) continue;
                    
                    bool isModded = name.Contains("forge", StringComparison.OrdinalIgnoreCase) || 
                                   name.Contains("fabric", StringComparison.OrdinalIgnoreCase) || 
                                   name.Contains("quilt", StringComparison.OrdinalIgnoreCase) || 
                                   name.Contains("neoforge", StringComparison.OrdinalIgnoreCase) || 
                                   name.Contains("optifine", StringComparison.OrdinalIgnoreCase);

                    if (isModded && !showModded) continue;

                    // Добавляем префикс для красоты (C3: без эмодзи — текст единообразен)
                    string displayName = name;
                if (name.Contains("neoforge", StringComparison.OrdinalIgnoreCase))     displayName = "NeoForge " + name;
                else if (name.Contains("forge", StringComparison.OrdinalIgnoreCase))   displayName = "Forge " + name;
                    else if (name.Contains("fabric", StringComparison.OrdinalIgnoreCase)) displayName = "Fabric " + name;
                    else if (name.Contains("quilt", StringComparison.OrdinalIgnoreCase)) displayName = "Quilt " + name;
                    else if (name.Contains("optifine", StringComparison.OrdinalIgnoreCase)) displayName = "OptiFine " + name;

                if (isModded) alreadyModded.Add(name);

                orderedItems.Add(displayName);

                // Если это чистый Release — сразу вставляем Forge, NeoForge и Fabric под ним
                if (showModded && type.Equals("release", StringComparison.OrdinalIgnoreCase) && !isModded)
                {
                    string forgeName    = "Forge " + name;
                    string neoForgeName = "NeoForge " + name;
                    string fabricName   = "Fabric " + name;
                    string quiltName    = "Quilt " + name;
                    string optiFine     = "OptiFine " + name;

                    if (!alreadyModded.Contains("forge " + name))
                        orderedItems.Add(forgeName);

                    // NeoForge: только если реально существует
                    if (IsNeoForgeVersion(name) && !alreadyModded.Contains("neoforge " + name))
                        orderedItems.Add(neoForgeName);

                    if (IsFabricVersion(name) && !alreadyModded.Contains("fabric " + name))
                        orderedItems.Add(fabricName);

                    // Quilt: только если эта версия в официальном списке Quilt Meta
                    if (IsQuiltVersion(name) && !alreadyModded.Contains("quilt " + name))
                        orderedItems.Add(quiltName);

                    // OptiFine: только если реально существует
                    if (IsOptiFineVersion(name))
                        orderedItems.Add(optiFine);
                }
            }

            bool any = false;
            foreach (var displayName in orderedItems)
            {
                    if (!ComboVersions.Items.Contains(displayName))
                    {
                        ComboVersions.Items.Add(displayName);
                        any = true;
                    }
                }

            if (any)
            {
                // Пытаемся восстановить прошлый выбор (с эмодзи или без)
                if (!string.IsNullOrEmpty(currentSelected))
                {
                    foreach (var item in ComboVersions.Items)
                    {
                        if (item.ToString() == currentSelected)
                        {
                            ComboVersions.SelectedItem = item;
                            break;
                        }
                    }
                }
                
                if (ComboVersions.SelectedItem == null)
                    ComboVersions.SelectedIndex = 0;
                    
                TxtStatus.Text = Services.Localization.Get("Main_StatusReady");
            }
            else
            {
                TxtStatus.Text = Services.Localization.Get("Status_EmptyVersionList");
            }
        }
        catch (Exception ex)
        {
            TxtStatus.Text = Services.Localization.Format("Status_DisplayError", ex.Message);
        }
    }

    // Обработчик изменения значения слайдера RAM
    private void SliderRAM_ValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtRAM == null) return;
        
        int ramMB = (int)SliderRAM.Value;
        TxtRAM.Text = $"{ramMB} MB";
    }

    private void VersionFilter_Changed(object sender, RoutedEventArgs e)
    {
        // Ловушка WPF: у CheckShowModded в XAML IsChecked="True" — Checked поднимается прямо
        // в InitializeComponent, когда конструктор ещё не создал _launcher (NRE в LoadVersions).
        // До загрузки окна список всё равно грузит MainWindow_Loaded — этот вызов лишний.
        if (!IsLoaded) return;
        // Перезагружаем список версий, чтобы применить фильтры
        _ = LoadVersions();
    }

    private void BtnSelectSkin_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Skin files (*.png)|*.png",
            Title = Services.Localization.Get("Msg_SkinPickerTitle")
        };

        if (dialog.ShowDialog() == true)
        {
            _currentSkinPath = dialog.FileName;
            UpdateSkinPreview(_currentSkinPath);
            SaveSettings();
        }
    }

    private void BtnResetSkin_Click(object sender, RoutedEventArgs e)
    {
        _currentSkinPath = null;
        if (BtnResetSkin != null) BtnResetSkin.Visibility = Visibility.Collapsed;
        UpdateAvatarByName(TxtNickname.Text ?? "Player");
        SaveSettings();
    }

    private void UpdateSkinPreview(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
            {
                if (BtnResetSkin != null) BtnResetSkin.Visibility = Visibility.Collapsed;
                return;
            }

            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path);
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            ImgSkinHead.Source = bitmap;
            BtnSkin.Tag = bitmap;
            
            if (BtnResetSkin != null) BtnResetSkin.Visibility = Visibility.Visible;
        }
        catch { LogError("Необработанное исключение в блоке try"); }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            SettingsOverlay.Visibility = Visibility.Collapsed;
            MainBar.Visibility = Visibility.Visible;
            BackgroundElements.Visibility = Visibility.Visible;
        }
        else
        {
            SettingsOverlay.Visibility = Visibility.Visible;
            MainBar.Visibility = Visibility.Collapsed;
            BackgroundElements.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnAbout_Click(object sender, RoutedEventArgs e)
    {
        AboutOverlay.Visibility = Visibility.Visible;
    }

    private void BtnAbout_Close_Click(object sender, RoutedEventArgs e)
    {
        AboutOverlay.Visibility = Visibility.Collapsed;
    }

    private void TxtWallet_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is TextBlock tb && !string.IsNullOrEmpty(tb.Text))
        {
            System.Windows.Clipboard.SetText(tb.Text);
            string oldText = tb.Text;
            string oldFg = tb.Foreground.ToString();
            tb.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129)); // #10b981
            var tip = new System.Windows.Controls.ToolTip { Content = Services.Localization.Get("Msg_Copied"), PlacementTarget = tb };
            tip.IsOpen = true;
            tb.Text = Services.Localization.Get("Msg_CopiedMark");
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                Dispatcher.Invoke(() =>
                {
                    tb.Text = oldText;
                    tb.Foreground = new SolidColorBrush(Color.FromRgb(212, 212, 216)); // #d4d4d8
                    tip.IsOpen = false;
                });
            });
        }
    }

    private void BtnOptimize_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var memStatus = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(memStatus))
            {
                // Получаем общий объем ОЗУ в МБ
                long totalRamMb = (long)(memStatus.ullTotalPhys / (1024 * 1024));
                
                // Рассчитываем оптимальный RAM (50% от общего, но не менее 2ГБ и не более 8ГБ для начала)
                int optimizedRam = (int)(totalRamMb / 2);
                
                // Minecraft обычно хорошо работает с 2-4ГБ для ванилы и 4-8ГБ для модов
                if (optimizedRam < 2048) optimizedRam = 1024;
                if (optimizedRam > 8192) optimizedRam = 8192;
                
                // Округляем до ближайшего кратного 512
                optimizedRam = (optimizedRam / 512) * 512;

                // Применяем настройки
                SliderRAM.Value = optimizedRam;
                CheckFastLaunch.IsChecked = true;
                CheckShowModded.IsChecked = true;
                
                // Если ОЗУ много, можно включить и другие фишки
                if (totalRamMb > 8192)
                {
                    CheckShowSnapshots.IsChecked = false; // Обычно мешают
                }

                SaveSettings();
                MessageBox.Show(Services.Localization.Format("Msg_OptimizeDone", optimizedRam, totalRamMb),
                                Services.Localization.Get("Msg_OptimizeTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
                
                TxtStatus.Text = Services.Localization.Get("Status_Optimized");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(Services.Localization.Format("Msg_OptimizeError", ex.Message));
        }
    }

    // Метод удален по просьбе пользователя, диагностика теперь только автоматическая


    /// <summary>Флаг: за последний анализ лога авто-исправление что-то отключило.
    /// Нужен, чтобы не парсить локализованные тексты issues (Works only с language-independent данными).</summary>
    private bool _logAnalysisMadeFixes;

    private List<string> GetLogAnalysis()
    {
        List<string> issues = new List<string>();
        _logAnalysisMadeFixes = false;
        try
        {
            string logPath = System.IO.Path.Combine(_path.BasePath, "logs", "latest.log");
            if (!File.Exists(logPath)) return issues;

            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs))
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    // Конфликты (Mixin / Несовместимость)
                    var conflict = Services.LogAnalyzer.MatchConflict(line);
                    if (conflict != null)
                    {
                        string modA = conflict.Value.ModA;
                        string modB = conflict.Value.ModB;

                        string culprit = SelectWorseMod(modA, modB);
                        RecordConflict(culprit);
                        
                        string disabledFile = TryAutoFixConflict(culprit);
                        if (!string.IsNullOrEmpty(disabledFile))
                        {
                            // Без markdown (** и `): MessageBox показывает текст как есть
                            string msg = Services.Localization.Format("Issue_ModDisabled", culprit, disabledFile);
                            issues.Add(msg);
                            // Показываем сразу, чтобы игрок видел действие
                            Dispatcher.Invoke(() => MessageBox.Show(msg, Services.Localization.Get("Msg_AutoFixTitle"), MessageBoxButton.OK, MessageBoxImage.Information));
                            _logAnalysisMadeFixes = true;
                        }
                        else
                        {
                            issues.Add(Services.Localization.Format("Issue_ModConflict", modA, modB));
                        }
                        continue;
                    }

                    // Дубликаты
                    var duplicateId = Services.LogAnalyzer.MatchDuplicate(line);
                    if (duplicateId != null)
                    {
                        string disabledFile = TryAutoFixConflict(duplicateId);
                        string msg = Services.Localization.Format("Issue_DuplicateRemoved", duplicateId, disabledFile);
                        issues.Add(msg);
                        Dispatcher.Invoke(() => MessageBox.Show(msg, Services.Localization.Get("Msg_DuplicateTitle"), MessageBoxButton.OK, MessageBoxImage.Information));
                        _logAnalysisMadeFixes = true;
                        continue;
                    }

                    // Ошибки загрузки (continue — даже если ID не распознан, как и раньше)
                    var brokenModId = Services.LogAnalyzer.MatchBrokenMod(line);
                    if (brokenModId != null)
                    {
                        if (brokenModId.Length > 0)
                        {
                            string disabledFile = TryAutoFixConflict(brokenModId);
                            issues.Add(Services.Localization.Format("Issue_BrokenMod", brokenModId));
                        }
                        continue;
                    }

                    // Отсутствующие файлы/зависимости
                    if (Services.LogAnalyzer.RequiresFabricApi(line))
                    {
                        issues.Add(Services.Localization.Get("Issue_FabricApiMissing"));
                        continue;
                    }

                    foreach (var (depModId, depVer) in Services.LogAnalyzer.MatchMissingDependencies(line))
                    {
                        issues.Add(Services.Localization.Format("Issue_ModDependency", depModId, depVer));
                    }

                    // Память и Java
                    if (Services.LogAnalyzer.IsUnsupportedClassVersion(line))
                    {
                        issues.Add(Services.Localization.Get("Issue_JavaTooOld"));
                        continue;
                    }

                    if (Services.LogAnalyzer.IsOutOfMemory(line))
                    {
                        issues.Add(Services.Localization.Get("Issue_NoRam"));
                        continue;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogError("Ошибка при анализе лога", ex);
            return new List<string> { Services.Localization.Format("Issue_LogReadError", ex.Message) };
        }
        SaveSettings();
        return issues.Distinct().ToList();
    }

    private readonly HashSet<string> _immobileMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "fabric-api", "forge", "neoforge", "fabric-loader",
        "sodium", "lithium", "indium", "architectury",
        "cloth-config", "kotlin", "minecraft"
    };

    private string SelectWorseMod(string modA, string modB)
    {
        // Если один из модов — из списка недвижимых (ядро), никогда не переименовываем его
        if (_immobileMods.Contains(modA) && !_immobileMods.Contains(modB))
            return modB;
        if (_immobileMods.Contains(modB) && !_immobileMods.Contains(modA))
            return modA;

        _conflictStats.TryGetValue(modA, out int countA);
        _conflictStats.TryGetValue(modB, out int countB);

        // Отключаем того, у кого больше записей в логе конфликтов
        if (countA != countB) return countA > countB ? modA : modB;

        // F: при равных счётчиках раньше всегда брался modA — выбор зависел от порядка
        // слов в строке лога. Теперь детерминированно и симметрично: побеждает ID,
        // больший по ordinal (при перестановке аргументов ответ тот же).
        return string.CompareOrdinal(modA, modB) >= 0 ? modA : modB;
    }

    private void RecordConflict(string modId)
    {
        if (_conflictStats.ContainsKey(modId))
            _conflictStats[modId]++;
        else
            _conflictStats[modId] = 1;
    }

    private string TryAutoFixConflict(string modId)
    {
        // Не переименовываем ядра и важные моды
        foreach (var immobile in _immobileMods)
        {
            if (modId.Equals(immobile, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(Services.Localization.Format("Msg_CoreModProtected", modId),
                    Services.Localization.Get("Msg_CoreModTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return "";
            }
        }

        try
        {
            string modsPath = System.IO.Path.Combine(_path.BasePath, "mods");
            if (!Directory.Exists(modsPath)) return "";

            var files = Directory.GetFiles(modsPath, "*.jar");
            string? targetFile = FindModJarById(files, modId);

            if (targetFile != null)
            {
                string disabledPath = targetFile + ".disabled";
                if (System.IO.File.Exists(disabledPath)) System.IO.File.Delete(disabledPath);
                System.IO.File.Move(targetFile, disabledPath);
                return System.IO.Path.GetFileName(targetFile);
            }
        }
        catch { LogError("Необработанное исключение в блоке try"); }
        return "";
    }

    /// <summary>
    /// F: точное сопоставление ID мода с именем файла. Раньше было по подстроке
    /// («sodium» совпадал с «sodium-extra.jar») — можно было отключить не тот мод.
    /// Приоритет: 1) «id.jar»; 2) «id-&lt;версия&gt;.jar»/«id_&lt;версия&gt;.jar» — после
    /// разделителя цифра («sodium-0.5.3.jar», но НЕ «sodium-extra.jar»);
    /// 3) единственный файл с префиксом «id-»/«id_» («owo-lib-…» при id «owo»).
    /// Несколько кандидатов без явной версии — не трогаем: честнее сообщить
    /// пользователю, чем отключить случайный jar.
    /// </summary>
    private static string? FindModJarById(IEnumerable<string> files, string modId)
    {
        var stems = files.Select(f => (File: f, Stem: System.IO.Path.GetFileNameWithoutExtension(f))).ToList();

        // 1) Точное имя файла = ID мода
        var exact = stems.FirstOrDefault(s => s.Stem.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (exact.File != null) return exact.File;

        // 2) Префикс «id-»/«id_»: сначала версионные (цифра после разделителя),
        //    затем единственный кандидат без версии в имени
        var prefixed = stems.Where(s =>
            s.Stem.Length > modId.Length + 1 &&
            s.Stem.StartsWith(modId, StringComparison.OrdinalIgnoreCase) &&
            (s.Stem[modId.Length] == '-' || s.Stem[modId.Length] == '_')).ToList();

        var versioned = prefixed.Where(s => char.IsDigit(s.Stem[modId.Length + 1])).ToList();
        if (versioned.Count > 0) return versioned[0].File;

        if (prefixed.Count == 1) return prefixed[0].File;

        return null;
    }

    private void BtnGallery_Click(object sender, RoutedEventArgs e)
    {
        HomeView.Visibility = Visibility.Collapsed;
        GalleryView.Visibility = Visibility.Visible;
        LoadScreenshots();
    }

    private void BtnServer_Click(object sender, RoutedEventArgs e)
    {
        var serverWin = new ServerWindow(TxtNickname.Text);
        // C5: поверх окон — по желанию пользователя (галочка Overlay в ServerWindow),
        // по умолчанию окно ведёт себя как обычное
        serverWin.Show();
    }

    private void CloseSubViews_Click(object sender, RoutedEventArgs e)
    {
        GalleryView.Visibility = Visibility.Collapsed;
        HomeView.Visibility = Visibility.Visible;
    }

    private async void LoadScreenshots()
    {
        ScreenshotsPanel.Children.Clear();
        var screenshotsPath = System.IO.Path.Combine(_path.BasePath, "screenshots");
        if (!Directory.Exists(screenshotsPath)) return;

        var files = Directory.GetFiles(screenshotsPath, "*.png");

        // F: декодируем превью ОДНИМ фоновым заданием (диск + decode не грузят UI),
        // а элементы создаём на UI-потоке. Раньше было Task.Run(→ Dispatcher.Invoke)
        // на каждую картинку — бессмысленный round-trip плюс загрузка по одной.
        var previews = await Task.Run(() =>
        {
            var result = new List<(string File, System.Windows.Media.Imaging.BitmapImage Bitmap)>();
            foreach (var file in files)
            {
                try
                {
                    var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(file);
                    bitmap.DecodePixelWidth = 190; // Загружаем только нужный размер
                    bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze(); // immutable — можно передавать на UI-поток
                    result.Add((file, bitmap));
                }
                catch
                {
                    // Битый/недоступный PNG просто не попадёт в галерею — не роняем её
                    Services.LauncherLog.Error($"Не удалось загрузить превью скриншота: {file}", null);
                }
            }
            return result;
        });

        foreach (var (file, bitmap) in previews)
            CreateScreenshotPreview(file, bitmap);
    }

    /// <summary>Собирает плитку галереи. Вызывается на UI-потоке с уже декодированным bitmap.</summary>
    private void CreateScreenshotPreview(string file, System.Windows.Media.Imaging.BitmapImage bitmap)
    {
        var container = new System.Windows.Controls.Grid { Margin = new Thickness(5), Width = 190, Height = 130 };
            
        var btn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("SecondaryButtonStyle"),
            ToolTip = System.IO.Path.GetFileName(file)
        };

        var img = new System.Windows.Controls.Image
        {
            Source = bitmap,
            Stretch = System.Windows.Media.Stretch.UniformToFill
        };
        btn.Content = img;
        btn.Click += (s, e) => OpenScreenshotViewer(file);

        // Кнопка удаления поверх
        var delBtn = new System.Windows.Controls.Button
        {
            Content = "✕", // C3: глиф вместо эмодзи 🗑
            Width = 30, Height = 30,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(5),
            Background = new SolidColorBrush(Color.FromArgb(180, 239, 68, 68)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            ToolTip = Services.Localization.Get("Main_TooltipDelete")
        };
        delBtn.Click += (s, e) => 
        {
            e.Handled = true;
            DeleteScreenshot(file);
        };

        // Кнопка копирования поверх
        var copyBtn = new System.Windows.Controls.Button
        {
            Content = "⧉", // C3: глиф вместо эмодзи 📋
            Width = 30, Height = 30,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 40, 0), // Отступ справа 40px (слева от кнопки удаления)
            Background = new SolidColorBrush(Color.FromArgb(180, 16, 185, 129)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            ToolTip = Services.Localization.Get("Main_TooltipCopy")
        };
        copyBtn.Click += (s, e) => 
        {
            e.Handled = true;
            CopyScreenshotToClipboard(file);
        };

        container.Children.Add(btn);
        container.Children.Add(copyBtn);
        container.Children.Add(delBtn);
        ScreenshotsPanel.Children.Add(container);
    }

    private void OpenScreenshotViewer(string path)
    {
        _currentViewedScreenshot = path;
        TxtScreenshotName.Text = System.IO.Path.GetFileName(path);
        
        var bitmap = new System.Windows.Media.Imaging.BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(path);
        bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        
        ImgViewer.Source = bitmap;
        SliderZoom.Value = 1.0;
        ScreenshotViewerOverlay.Visibility = Visibility.Visible;
        UpdateViewerSize();
    }

    private void BtnCloseViewer_Click(object sender, RoutedEventArgs e)
    {
        ScreenshotViewerOverlay.Visibility = Visibility.Collapsed;
        ImgViewer.Source = null;
        _currentViewedScreenshot = null;
    }

    private void SliderZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateViewerSize();
    }

    private void ScreenShotViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateViewerSize();
    }

    private void UpdateViewerSize()
    {
        if (ImgViewer == null || ScreenShotViewer == null || SliderZoom == null) return;
        
        double zoom = SliderZoom.Value;
        // Базовый размер - это размер ScrollViewer минус отступы
        double baseW = ScreenShotViewer.ActualWidth - 100;
        double baseH = ScreenShotViewer.ActualHeight - 100;

        if (baseW > 0) ImgViewer.Width = baseW * zoom;
        if (baseH > 0) ImgViewer.Height = baseH * zoom;
    }

    private void BtnViewDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentViewedScreenshot))
        {
            DeleteScreenshot(_currentViewedScreenshot);
            BtnCloseViewer_Click(null!, null!);
        }
    }

    private void BtnViewCopy_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentViewedScreenshot))
        {
            try
            {
                // Загружаем изображение в буфер обмена
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(_currentViewedScreenshot);
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.EndInit();

                System.Windows.Clipboard.SetImage(bitmap);
                ShowFlashStatus(Services.Localization.Format("Status_ScreenshotCopiedToClipboard", System.IO.Path.GetFileName(_currentViewedScreenshot)));
            }
            catch (Exception ex)
            {
                MessageBox.Show(Services.Localization.Format("Msg_CopyError", ex.Message), Services.Localization.Get("Msg_ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void DeleteScreenshot(string path)
    {
        var result = MessageBox.Show(Services.Localization.Format("Msg_DeleteScreenshotConfirm", System.IO.Path.GetFileName(path)), 
                                     Services.Localization.Get("Msg_DeleteTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        
        if (result == MessageBoxResult.Yes)
        {
            try
            {
                // Очищаем источник если файл открыт в превью
                if (_currentViewedScreenshot == path) ImgViewer.Source = null;
                
                System.IO.File.Delete(path);
                LoadScreenshots(); // Обновляем галерею
            }
            catch (Exception ex)
            {
                MessageBox.Show(Services.Localization.Format("Msg_DeleteError", ex.Message));
            }
        }
    }

    private void CopyScreenshotToClipboard(string path)
    {
        try
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path);
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.EndInit();

            System.Windows.Clipboard.SetImage(bitmap);
            ShowFlashStatus(Services.Localization.Format("Status_ScreenshotCopied", System.IO.Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            MessageBox.Show(Services.Localization.Format("Msg_CopyError", ex.Message), Services.Localization.Get("Msg_ErrorTitle"));
        }
    }


    private void BtnLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_session != null || _currentAuthType != "Offline")
        {
            // Уже залогинен — показываем панель аккаунта
            TxtLoggedInName.Text = _session?.Username ?? TxtNickname.Text;
            TxtLoggedInType.Text = _currentAuthType switch
            {
                "Microsoft" => Services.Localization.Get("Account_Microsoft"),
                "ElyBy" => Services.Localization.Get("Account_Ely"),
                _ => Services.Localization.Get("Account_Offline")
            };
            AuthChoicePanel.Visibility = Visibility.Collapsed;
            AccountPanel.Visibility = Visibility.Visible;
        }
        else
        {
            // Не залогинен — показываем выбор способа входа
            AccountPanel.Visibility = Visibility.Collapsed;
            AuthChoicePanel.Visibility = Visibility.Visible;
        }
        AuthOverlay.Visibility = Visibility.Visible;
    }

    private void BtnSwitchAccount_Click(object sender, RoutedEventArgs e)
    {
        // Переключаем на панель выбора
        AccountPanel.Visibility = Visibility.Collapsed;
        AuthChoicePanel.Visibility = Visibility.Visible;
    }

    private void BtnLogout_Click(object sender, RoutedEventArgs e)
    {
        // A1: при выходе из Microsoft-аккаунта чистим сохранённый вход CmlLib
        // (ms_accounts.json) — иначе «тихое обновление» продолжит сидеть в аккаунте.
        if (_currentAuthType == "Microsoft")
        {
            try
            {
                _ = Task.Run(async () =>
                {
                    try { await CreateMicrosoftLoginHandler().Signout(); }
                    catch (Exception ex) { Services.LauncherLog.Error("AUTH: не удалось отозвать вход Microsoft (Signout)", ex); }
                });
            }
            catch (Exception ex) { Services.LauncherLog.Error("AUTH: не удалось создать обработчик для Signout", ex); }
        }

        _session = null;
        _elyClientToken = null;
        _currentAuthType = "Offline";
        BtnLogin.Content = Services.Localization.Get("Main_Login");
        BtnLogin.Background = Brushes.Transparent;
        BtnLogin.Foreground = new SolidColorBrush(Color.FromRgb(161, 161, 170)); // Сброс на серый цвет (#a1a1aa)
        TxtStatus.Text = Services.Localization.Get("Status_SignedOut");
        AuthOverlay.Visibility = Visibility.Collapsed;
        AccountPanel.Visibility = Visibility.Collapsed;
        AuthChoicePanel.Visibility = Visibility.Visible;
        SaveSettings();
        UpdateAvatarByName(TxtNickname.Text ?? "Player");
    }

    private void BtnLoginClose_Click(object sender, RoutedEventArgs e)
    {
        AuthOverlay.Visibility = Visibility.Collapsed;
        // Сбрасываем панели в исходное состояние
        AccountPanel.Visibility = Visibility.Collapsed;
        AuthChoicePanel.Visibility = Visibility.Visible;
    }

    private async void BtnMicrosoftAuth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            TxtStatus.Text = Services.Localization.Get("Status_MicrosoftAuth");
            var loginHandler = CreateMicrosoftLoginHandler();
            var session = await loginHandler.AuthenticateInteractively();
            
            _session = session;
            _session.UserType = "msa"; // Критически важно для 1.16.5+
            _currentAuthType = "Microsoft";
            TxtNickname.Text = session.Username;
            BtnLogin.Content = "MICROSOFT";
            BtnLogin.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129)); // #10b981
            BtnLogin.Foreground = Brushes.White;
            BtnLogin.FontWeight = FontWeights.Bold;
            
            AuthOverlay.Visibility = Visibility.Collapsed;
            UpdateAvatarByName(session.Username ?? "Player");
            TxtStatus.Text = Services.Localization.Format("Status_LoggedInAs", session.Username ?? "");
            SaveSettings(); // Сохраняем сессию Microsoft
        }
        catch (OperationCanceledException)
        {
            // Пользователь сам закрыл окно входа — это нормально
            TxtStatus.Text = Services.Localization.Get("Main_StatusReady");
            AuthOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
                                    ex.Message.Contains("отмен", StringComparison.OrdinalIgnoreCase))
        {
            TxtStatus.Text = Services.Localization.Get("Main_StatusReady");
            AuthOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            MessageBox.Show(Services.Localization.Format("Msg_MsLoginError", ex.Message));
            TxtStatus.Text = Services.Localization.Get("Status_MicrosoftAuthError");
        }
    }

    // ===== A1 + N3: восстановление и проверка сохранённых сессий =====

    /// <summary>
    /// Кэш аккаунтов Microsoft храним в АБСОЛЮТНОЙ папке данных лаунчера.
    /// BuildDefault() кладёт его в %APPDATA%\.minecraft\cml_accounts.json — чужую
    /// для нас папку, зависящую от дефолтного MinecraftPath.
    /// </summary>
    private static CmlLib.Core.Auth.Microsoft.JELoginHandler CreateMicrosoftLoginHandler()
    {
        string accountsFile = System.IO.Path.Combine(Services.ConfigStore.DataDirectory, "ms_accounts.json");
        try { Directory.CreateDirectory(Services.ConfigStore.DataDirectory); }
        catch (Exception ex) { Services.LauncherLog.Error("Не удалось создать папку данных лаунчера", ex); }

        var builder = new CmlLib.Core.Auth.Microsoft.JELoginHandlerBuilder()
            .WithAccountManager(accountsFile);

        // D8: если задан свой Azure App — используем его Client ID вместо публичного
        // из CmlLib. Scopes берём у дефолта, чтобы список прав не расходился.
        if (!string.IsNullOrWhiteSpace(MicrosoftClientId))
        {
            var def = CmlLib.Core.Auth.Microsoft.JELoginHandler.DefaultMicrosoftOAuthClientInfo;
            builder = builder.WithOAuthProvider(
                new XboxAuthNet.Game.OAuth.MicrosoftOAuthCodeFlowProvider(
                    new XboxAuthNet.Game.OAuth.MicrosoftOAuthClientInfo(MicrosoftClientId, def.Scopes)));
        }

        return builder.Build();
    }

    /// <summary>
    /// C3: совпадение «отображаемого» имени версии с префиксом вида «Forge 1.20.1».
    /// Поддерживает и старый формат с эмодзи-иконкой («🛠 Forge 1.20.1») — такие имена
    /// могли сохраниться в конфиге у пользователей. prefixLen — реальная длина префикса.
    /// </summary>
    private static bool StartsWithVersionPrefix(string versionText, string prefix, out int prefixLen)
    {
        // Вариант 1: новый формат без эмодзи — «Forge 1.20.1»
        if (versionText.StartsWith(prefix, StringComparison.Ordinal))
        {
            prefixLen = prefix.Length;
            return true;
        }

        // Вариант 2: старый формат — «эмодзи + пробел + Forge 1.20.1».
        // Пропускаем ведущие символы вне обычного текста (суррогатные пары эмодзи и спецсимволы).
        int i = 0;
        while (i < versionText.Length)
        {
            char c = versionText[i];
            if (char.IsHighSurrogate(c) && i + 1 < versionText.Length && char.IsLowSurrogate(versionText[i + 1]))
            {
                i += 2;
            }
            else if (c > 0x2E00 && c != ' ')
            {
                i += 1;
            }
            else
            {
                break; // дошли до обычного текста
            }

            // Эмодзи отделено пробелом — после него ожидаем сам префикс
            if (i < versionText.Length && versionText[i] == ' ')
            {
                i += 1;
                break;
            }
        }

        if (i > 0 && versionText[i..].StartsWith(prefix, StringComparison.Ordinal))
        {
            prefixLen = i + prefix.Length;
            return true;
        }

        prefixLen = 0;
        return false;
    }

    /// <summary>Разворачивает сессию из конфига. Битый/неполный JSON → null (честный повторный вход).</summary>
    private MSession? TryRestoreSession(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var restored = JsonConvert.DeserializeObject<MSession>(json);
            if (restored == null || !restored.CheckIsValid()) return null;
            restored.UserType = "msa";
            return restored;
        }
        catch (Exception ex)
        {
            LogError("Не удалось восстановить сессию аккаунта", ex);
            return null;
        }
    }

    /// <summary>
    /// Проверка восстановленных сессий при старте:
    ///  • Ely.by — POST /auth/validate (см. docs.ely.by): 200 = живой, 400/401 = мёртв;
    ///  • Microsoft — тихий refresh через кэш аккаунтов CmlLib, иначе срок действия JWT.
    /// Нет сети → сессию НЕ трогаем: без причины пользователя из аккаунта не выкидываем.
    /// </summary>
    private async Task ValidateRestoredAuthAsync()
    {
        try
        {
            if (_currentAuthType == "ElyBy")
            {
                string? token = _session?.AccessToken;
                if (string.IsNullOrEmpty(token)) { RequireRelogin("Ely.by"); return; }

                // A1/N3 (решение по блокировке с документацией Ely.by): валидируем ТОЛЬКО
                // при сохранённом clientToken. У легаси-пользователей его нет — без подтверждённой
                // семантики /auth/validate логаутить их «по умолчанию» нельзя.
                if (string.IsNullOrEmpty(_elyClientToken))
                {
                    TxtStatus.Text = Services.Localization.Get("Main_StatusReady");
                    Services.LauncherLog.Error("AUTH: Ely.by — clientToken не сохранён, пропуск валидации токена (легаси-сессия)");
                    return;
                }

                TxtStatus.Text = Services.Localization.Get("Status_CheckingElySession");
                bool? valid = await ValidateElyTokenAsync(token, _elyClientToken);
                if (valid == false) { RequireRelogin("Ely.by"); return; } // сервер сказал: мёртв

                TxtStatus.Text = Services.Localization.Get("Main_StatusReady"); // true или null (нет сети) — оставляем сессию
            }
            else if (_currentAuthType == "Microsoft")
            {
                if (_session == null || !_session.CheckIsValid()) { RequireRelogin("Microsoft"); return; }

                TxtStatus.Text = Services.Localization.Get("Status_CheckingMsSession");
                try
                {
                    var refreshed = await CreateMicrosoftLoginHandler().AuthenticateSilently(CancellationToken.None);
                    if (refreshed != null && refreshed.CheckIsValid())
                    {
                        _session = refreshed;
                        _session.UserType = "msa";
                        if (!string.IsNullOrEmpty(_session.Username)) TxtNickname.Text = _session.Username;
                        SaveSettings(); // запоминаем обновлённый токен
                        Services.LauncherLog.Error("AUTH: токен Microsoft обновлён тихо (без окна входа)");
                    }
                }
                catch (HttpRequestException) { /* нет сети — сессию не трогаем */ }
                catch (OperationCanceledException) { /* таймаут сети — сессию не трогаем */ }
                catch (Exception ex)
                {
                    // Тихий refresh не удался. Токен просрочен → честный повторный вход;
                    // не просрочен/не JWT → оставляем (нет причин выкидывать рабочую сессию)
                    if (IsJwtExpired(_session.AccessToken) == true)
                    {
                        LogError("Сессия Microsoft истекла", ex);
                        RequireRelogin("Microsoft");
                        return;
                    }
                    Services.LauncherLog.Error(
                        $"AUTH: тихое обновление токена Microsoft не удалось ({ex.GetType().Name}) — сессия оставлена", ex);
                }

                TxtStatus.Text = Services.Localization.Get("Main_StatusReady");
            }
        }
        catch (Exception ex)
        {
            LogError("Ошибка проверки сохранённой сессии", ex);
        }
    }

    /// <summary>
    /// Проверка токена Ely.by: POST https://authserver.ely.by/auth/validate.
    /// true — сервер подтвердил, false — токен мёртв (400/401), null — проверить не удалось (сеть).
    /// </summary>
    private static async Task<bool?> ValidateElyTokenAsync(string accessToken, string clientToken)
    {
        try
        {
            var content = new StringContent(JsonConvert.SerializeObject(new { accessToken, clientToken }),
                Encoding.UTF8, "application/json");
            using var response = await Services.Http.PostAsync(
                "https://authserver.ely.by/auth/validate", content,
                timeout: TimeSpan.FromSeconds(8));

            if (response.IsSuccessStatusCode) return true;
            int code = (int)response.StatusCode;
            return code == 400 || code == 401 ? false : null;
        }
        catch { return null; } // нет сети — судьбу сессии не решаем
    }

    /// <summary>true — JWT просрочен, false — ещё действует, null — не JWT или не разобрать.</summary>
    private static bool? IsJwtExpired(string? token)
    {
        try
        {
            if (string.IsNullOrEmpty(token)) return null;
            string[] parts = token.Split('.');
            if (parts.Length != 3) return null;

            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            var json = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            long? exp = json["exp"]?.ToObject<long?>();
            if (exp == null) return null;

            return DateTimeOffset.FromUnixTimeSeconds(exp.Value) <= DateTimeOffset.UtcNow;
        }
        catch { return null; }
    }

    /// <summary>Честный отказ: сбрасываем аккаунт в Offline, затираем токены, сообщаем статусом.</summary>
    private void RequireRelogin(string provider)
    {
        _session = null;
        _elyClientToken = null;
        _currentAuthType = "Offline";

        BtnLogin.Content = Services.Localization.Get("Main_Login");
        BtnLogin.Background = Brushes.Transparent;
        BtnLogin.Foreground = new SolidColorBrush(Color.FromRgb(161, 161, 170));
        BtnLogin.FontWeight = FontWeights.Normal;

        TxtStatus.Text = provider == "Microsoft"
            ? Services.Localization.Get("Status_SessionExpiredMs")
            : Services.Localization.Get("Status_SessionExpiredEly");

        Services.LauncherLog.Error($"AUTH: сессия {provider} недействительна — выполнен сброс в Offline");
        SaveSettings(); // обнуляет MicrosoftSessionJson / ElyByToken в конфиге
        UpdateAvatarByName(TxtNickname.Text ?? "Player");
    }

    private void BtnShowElyLogin_Click(object sender, RoutedEventArgs e)
    {
        var loginWin = new ElyLoginWindow();
        loginWin.Owner = this;
        if (loginWin.ShowDialog() == true)
        {
            _session = loginWin.Session;
            _elyClientToken = loginWin.ClientToken; // A1/N3: сохраняем для валидации при старте
            _currentAuthType = "ElyBy";
            
            // Если сервер вернул ник, обновляем его в поле ввода
            if (!string.IsNullOrEmpty(_session?.Username))
            {
                TxtNickname.Text = _session.Username;
            }
            BtnLogin.Content = "ELY.BY";
            BtnLogin.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129)); // #10b981
            BtnLogin.Foreground = Brushes.White;
            BtnLogin.FontWeight = FontWeights.Bold;
            
            AuthOverlay.Visibility = Visibility.Collapsed;
            UpdateAvatarByName(_session?.Username ?? "Player");
            TxtStatus.Text = Services.Localization.Format("Status_LoggedInEly", _session?.Username ?? "");
            SaveSettings(); // Сразу сохраняем
        }
    }

    private void BtnOfflineAuth_Click(object sender, RoutedEventArgs e)
    {
        _session = null;
        _elyClientToken = null;
        _currentAuthType = "Offline";
        BtnLogin.Content = Services.Localization.Get("Main_Login");
        BtnLogin.Background = Brushes.Transparent;
        TxtStatus.Text = Services.Localization.Get("Status_SwitchedOffline");
        AuthOverlay.Visibility = Visibility.Collapsed;
        UpdateAvatarByName(TxtNickname.Text ?? "Player");
    }

    private void BtnFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_path.BasePath))
        {
            Process.Start("explorer.exe", _path.BasePath);
        }
        else
        {
            Directory.CreateDirectory(_path.BasePath);
            Process.Start("explorer.exe", _path.BasePath);
        }
    }

    private void BtnFolderMenu_Click(object sender, RoutedEventArgs e)
    {
        // Открываем контекстное меню при клике на кнопку
        BtnFolderMenu.ContextMenu.PlacementTarget = BtnFolderMenu;
        BtnFolderMenu.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        BtnFolderMenu.ContextMenu.IsOpen = true;
    }

    private void RestoreDisabledMods_Click(object sender, RoutedEventArgs e)
    {
        string modsPath = System.IO.Path.Combine(_path.BasePath, "mods");
        if (!Directory.Exists(modsPath))
        {
            MessageBox.Show(Services.Localization.Get("Msg_ModFolderNotFound"), Services.Localization.Get("Msg_RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int restored = 0;
        foreach (var file in Directory.GetFiles(modsPath, "*.jar.disabled"))
        {
            string originalName = file.Replace(".disabled", "");
            if (!System.IO.File.Exists(originalName))
            {
                try
                {
                    System.IO.File.Move(file, originalName);
                    restored++;
                }
                catch { LogError("Необработанное исключение в блоке try"); }
            }
        }

        if (restored > 0)
        {
            TxtStatus.Text = Services.Localization.Format("Status_RestoredMods", restored);
            CountDisabledMods(); // Пересчитываем
            // Показываем индикатор, если моды остались
            if (_disabledModsCount > 0)
                TxtStatus.Text = Services.Localization.Format("Status_DisabledMods", _disabledModsCount);
        }
        else
        {
            MessageBox.Show(Services.Localization.Get("Msg_NoDisabledMods"), Services.Localization.Get("Msg_RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OpenScreenshotsFolder_Click(object sender, RoutedEventArgs e)
    {
        var screenshotsPath = System.IO.Path.Combine(_path.BasePath, "screenshots");
        EnsureAndOpenFolder(screenshotsPath, Services.Localization.Get("Main_MenuScreenshots"));
    }

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
    {
        var modsPath = System.IO.Path.Combine(_path.BasePath, "mods");
        EnsureAndOpenFolder(modsPath, Services.Localization.Get("Main_MenuMods"));
    }

    private void OpenShadersFolder_Click(object sender, RoutedEventArgs e)
    {
        var shadersPath = System.IO.Path.Combine(_path.BasePath, "shaderpacks");
        EnsureAndOpenFolder(shadersPath, Services.Localization.Get("Main_MenuShaders"));
    }


    private void EnsureAndOpenFolder(string path, string folderName)
    {
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
            ShowFlashStatus(Services.Localization.Format("Msg_FolderCreated", folderName));
        }
        else
        {
            ShowFlashStatus(Services.Localization.Format("Msg_FolderOpened", folderName));
        }
        Process.Start("explorer.exe", path);
    }

    private async void BtnPlay_Click(object sender, RoutedEventArgs e)
    {
        // C8: EULA не принята — запуск заблокирован (страховка: кнопка и так выключена)
        if (!_eulaAccepted)
        {
            EulaOverlay.Visibility = Visibility.Visible;
            TxtStatus.Text = Services.Localization.Get("Status_AcceptEula");
            return;
        }

        // Если уже идет запуск - кнопка работает как "ОТМЕНА"
        if (IsCancelLabel(BtnPlay.Content))
        {
            _launchCts?.Cancel();
            TxtStatus.Text = Services.Localization.Get("Status_LaunchCancelRequested");
            BtnPlay.IsEnabled = false; // Временно выключаем, пока идет процесс отмены
            return;
        }

        // C9: файлы сейчас перепроверяются — параллельный запуск не даём
        if (_verifyCts != null)
        {
            TxtStatus.Text = Services.Localization.Get("Status_CheckRunning");
            return;
        }

        // Обнуляем попытки при новом нажатии
        _restartCount = 0;
        
        var nick = TxtNickname.Text;
        var versionText = ComboVersions.SelectedItem?.ToString();

        if (string.IsNullOrWhiteSpace(nick))
        {
            MessageBox.Show(Services.Localization.Get("Msg_EnterNickname"));
            return;
        }

        if (string.IsNullOrWhiteSpace(versionText))
        {
            MessageBox.Show(Services.Localization.Get("Msg_SelectVersion"));
            return;
        }

        // Меняем текст на ОТМЕНА
        BtnPlay.Content = Services.Localization.Get("Main_Cancel");
        SaveSettings();

        _launchCts = new CancellationTokenSource();

        try
        {
            string realVersionName = versionText;
            // C3: префиксы без эмодзи; старый формат с эмодзи (сохранённый SelectedVersion) тоже распознаём
            int forgePrefixLen = 0, neoPrefixLen = 0, fabricPrefixLen = 0, quiltPrefixLen = 0;
            bool isForge    = StartsWithVersionPrefix(versionText, "Forge ", out forgePrefixLen);
            bool isNeoForge = !isForge && StartsWithVersionPrefix(versionText, "NeoForge ", out neoPrefixLen);
            bool isFabric   = !isForge && !isNeoForge && StartsWithVersionPrefix(versionText, "Fabric ", out fabricPrefixLen);
            bool isQuilt    = !isForge && !isNeoForge && !isFabric && StartsWithVersionPrefix(versionText, "Quilt ", out quiltPrefixLen);
            bool isOptiFine = StartsWithVersionPrefix(versionText, "OptiFine ", out _);
            int prefixLen = isNeoForge ? neoPrefixLen : isFabric ? fabricPrefixLen : isQuilt ? quiltPrefixLen : forgePrefixLen;

            if (isForge || isFabric || isNeoForge || isQuilt)
            {
                string mcVersion = versionText.Substring(prefixLen).Trim();                
                var localVersions = await _launcher.GetAllVersionsAsync();
                bool exists = false;
                string modTag = isForge ? "forge" : (isNeoForge ? "neoforge" : (isQuilt ? "quilt" : "fabric"));
                foreach (var v in localVersions)
                {
                    if (v.Name.Contains(mcVersion, StringComparison.OrdinalIgnoreCase) && 
                        v.Name.Contains(modTag, StringComparison.OrdinalIgnoreCase))
                    {
                        realVersionName = v.Name;
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    if (isForge)
                    {
                        await InstallForge(mcVersion, _launchCts.Token);
                    }
                    else if (isNeoForge)
                    {
                        await InstallNeoForge(mcVersion, _launchCts.Token);
                    }
                    else if (isQuilt)
                    {
                        await InstallQuilt(mcVersion, _launchCts.Token);
                    }
                    else
                    {
                        await InstallFabric(mcVersion, _launchCts.Token);
                    }
                    
                    await LoadVersions();
                    var updatedVersions = await _launcher.GetAllVersionsAsync();
                    foreach (var v in updatedVersions)
                    {
                        if (v.Name.Contains(mcVersion, StringComparison.OrdinalIgnoreCase) && 
                            v.Name.Contains(modTag, StringComparison.OrdinalIgnoreCase))
                        {
                            realVersionName = v.Name;
                            break;
                        }
                    }
                }
            }
            else if (isOptiFine)
            {
                // "OptiFine 1.20.4" -> "1.20.4" (старый формат с эмодзи распознаётся тем же helper'ом)
                StartsWithVersionPrefix(versionText, "OptiFine ", out int optiPrefixLen);
                string mcVersion = versionText.Substring(optiPrefixLen).Trim();
                realVersionName = await EnsureOptiFine(mcVersion, _launchCts.Token);
                if (string.IsNullOrEmpty(realVersionName))
                {
            MessageBox.Show(Services.Localization.Format("Msg_OptiFineInstallFailed"),
                        "OptiFine", MessageBoxButton.OK, MessageBoxImage.Warning);
                    ResetPlayButton();
                    return;
                }
            }

            await LaunchGame(nick, realVersionName, _launchCts.Token);
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = Services.Localization.Get("Status_LaunchCancelled");
        }
        catch (Exception ex)
        {
            MessageBox.Show(Services.Localization.Format("Msg_Error", ex.Message));
            TxtStatus.Text = Services.Localization.Get("Status_Error");
        }
        finally
        {
            ResetPlayButton();
        }
    }

    private void ResetPlayButton()
    {
        BtnPlay.Content = Services.Localization.Get("Main_Play");
        // C8: после отказа от EULA кнопка не должна снова стать активной
        BtnPlay.IsEnabled = _eulaAccepted;
        _launchCts?.Dispose();
        _launchCts = null;
    }

    /// <summary>
    /// Подпись кнопки = «ОТМЕНА»? Сравниваем и с текущим языком, и с литералами обоих языков:
    /// после переключения языка во время запуска текст кнопки не перерисовывается.
    /// </summary>
    private static bool IsCancelLabel(object? content)
    {
        var s = content?.ToString();
        if (string.IsNullOrEmpty(s)) return false;
        return s == Services.Localization.Get("Main_Cancel") || s == "ОТМЕНА" || s == "CANCEL";
    }

    /// <summary>
    /// B-блок (FastLaunch): можно ли пропустить проверку целостности при запуске.
    /// Пропускаем только когда (1) пользователь включил «Быстрый запуск» в настройках
    /// и (2) профиль версии уже на диске — без него запускать просто нечего.
    /// </summary>
    private bool ShouldSkipIntegrityCheck(string versionName)
    {
        bool fast = true;
        Dispatcher.Invoke(() => fast = CheckFastLaunch.IsChecked ?? true);
        if (!fast) return false; // выключен — проверяем всегда

        string jsonPath = System.IO.Path.Combine(
            _path.BasePath, "versions", versionName, $"{versionName}.json");
        return System.IO.File.Exists(jsonPath);
    }

    // ===== C8: экран EULA Mojang при первом запуске =====

    /// <summary>Принятие EULA: запоминаем в конфиге, снимаем блокировку запуска.</summary>
    private void BtnEulaAccept_Click(object sender, RoutedEventArgs e)
    {
        _eulaAccepted = true;
        EulaOverlay.Visibility = Visibility.Collapsed;
        BtnPlay.IsEnabled = true;
        TxtStatus.Text = Services.Localization.Get("Status_EulaAccepted");

        if (!SaveSettings())
            TxtStatus.Text = Services.Localization.Format("Status_EulaNotSaved", Services.LauncherLog.LogFilePath);
    }

    /// <summary>Отказ: без принятия EULA играть нельзя — честно закрываем приложение.</summary>
    private void BtnEulaDecline_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            Services.Localization.Get("Msg_EulaDeclineConfirm"),
            Services.Localization.Get("Msg_EulaDeclineTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
        {
            SaveSettings(); // сохраняем всё, что успели настроить
            Application.Current.Shutdown();
        }
    }

    // ===== C9: проверка целостности файлов версии =====

    /// <summary>Отмена идущей проверки (null = проверка не идёт).</summary>
    private CancellationTokenSource? _verifyCts;

    /// <summary>
    /// Перепроверяет все файлы выбранной версии через CmlLib InstallAsync:
    /// недостающие/битые скачиваются заново, в статусе — прогресс и итоговый отчёт.
    /// Повторный клик во время проверки работает как «ОТМЕНА» (N4-дух).
    /// </summary>
    private async void BtnVerifyFiles_Click(object sender, RoutedEventArgs e)
    {
        // Повторный клик = отмена
        if (_verifyCts != null)
        {
            _verifyCts.Cancel();
            TxtStatus.Text = Services.Localization.Get("Status_CheckCancelling");
            return;
        }

        if (IsCancelLabel(BtnPlay.Content))
        {
            TxtStatus.Text = Services.Localization.Get("Status_LaunchRunning");
            return;
        }

        if (!_eulaAccepted)
        {
            EulaOverlay.Visibility = Visibility.Visible;
            TxtStatus.Text = Services.Localization.Get("Status_AcceptEula");
            return;
        }

        string? versionText = ComboVersions.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(versionText))
        {
            MessageBox.Show(Services.Localization.Get("Msg_SelectVersion"));
            return;
        }

        if (StartsWithVersionPrefix(versionText, "OptiFine ", out _))
        {
            // Пункт OptiFine — это не имя установленной версии: её ставят при запуске
            MessageBox.Show(Services.Localization.Get("Msg_OptiFineNotInstallable"),
                Services.Localization.Get("Msg_VerifyTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _verifyCts = new CancellationTokenSource();
        var ct = _verifyCts.Token;
        BtnVerifyFiles.Content = Services.Localization.Get("Main_CancelDots");
        long downloaded = 0;
        int total = 0;

        try
        {
            TxtStatus.Text = Services.Localization.Format("Status_CheckFilesVersion", versionText);

            var fileProgress = new Progress<InstallerProgressChangedEventArgs>(p =>
            {
                total = p.TotalTasks;
                // Имя файла длинное — в статус-бар не влезает, показываем счётчик
                TxtStatus.Text = Services.Localization.Format("Status_CheckFilesProgress", versionText, p.ProgressedTasks, p.TotalTasks);
            });
            var byteProgress = new Progress<ByteProgress>(p => downloaded = p.ProgressedBytes);

            await _launcher.InstallAsync(versionText, fileProgress, byteProgress, ct);

            TxtStatus.Text = downloaded > 0
                ? Services.Localization.Format("Status_CheckFilesDoneDownloaded", total, downloaded / (1024 * 1024))
                : Services.Localization.Format("Status_CheckFilesDoneClean", total);
        }
        catch (OperationCanceledException)
        {
            TxtStatus.Text = Services.Localization.Get("Status_CheckCancelled");
        }
        catch (Exception ex)
        {
            LogError("Ошибка проверки файлов", ex);
            MessageBox.Show(
                Services.Localization.Format("Msg_CheckFailed", ex.Message, Services.LauncherLog.LogFilePath),
                Services.Localization.Get("Msg_VerifyTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtStatus.Text = Services.Localization.Get("Status_CheckError");
        }
        finally
        {
            _verifyCts?.Dispose();
            _verifyCts = null;
            BtnVerifyFiles.Content = Services.Localization.Get("Main_VerifyFiles");
        }
    }

    private async Task InstallFabric(string mcVersion, CancellationToken ct = default)
    {
        try 
        {
            TxtStatus.Text = Services.Localization.Format("Status_FabricInstalling", mcVersion);
            
            // 1. Получаем список загрузчиков для этой версии игры
            string loadersUrl = $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}";
            string response = await Services.Http.GetStringAsync(loadersUrl, ct: ct);
            var loaders = JsonConvert.DeserializeObject<dynamic[]>(response);
            
            if (loaders == null || loaders.Length == 0)
                throw new Exception(Services.Localization.Get("Exc_FabricNotFound"));
                
            string loaderVersion = loaders[0].loader.version;
            
            // 2. Получаем полный профиль версии
            string profileUrl = $"https://meta.fabricmc.net/v2/versions/loader/{mcVersion}/{loaderVersion}/profile/json";
            string profileJson = await Services.Http.GetStringAsync(profileUrl, ct: ct);
            
            // 3. Сохраняем в папку versions
            string fabricVersionName = $"fabric-loader-{loaderVersion}-{mcVersion}";
            string versionPath = System.IO.Path.Combine(_path.BasePath, "versions", fabricVersionName);
            Directory.CreateDirectory(versionPath);
            
            string jsonFileName = System.IO.Path.Combine(versionPath, $"{fabricVersionName}.json");
            await File.WriteAllTextAsync(jsonFileName, profileJson, ct);
            
            TxtStatus.Text = Services.Localization.Format("Status_FabricInstalled", mcVersion);
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА» — не превращаем в «Ошибка»
        catch (Exception ex)
        {
            throw new Exception(Services.Localization.Format("Exc_FabricInstall", ex.Message));
        }
    }

    /// <summary>
    /// Установка Quilt Loader: официальный Quilt Meta (meta.quiltmc.org/v3),
    /// структура API зеркальна Fabric. Профиль кладётся в versions/{id}/{id}.json.
    /// </summary>
    private async Task InstallQuilt(string mcVersion, CancellationToken ct = default)
    {
        try
        {
            TxtStatus.Text = Services.Localization.Format("Status_QuiltInstalling", mcVersion);

            // 1. Список загрузчиков Quilt для этой версии игры
            string loadersUrl = $"https://meta.quiltmc.org/v3/versions/loader/{mcVersion}";
            string response = await Services.Http.GetStringAsync(loadersUrl, userAgent: "KVANTLauncher/1.1", ct: ct);
            var loaders = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JArray>(response);
            if (loaders == null || loaders.Count == 0)
                throw new Exception(Services.Localization.Format("Exc_QuiltUnsupported", mcVersion));

            string loaderVersion = loaders[0]["loader"]?["version"]?.ToString()
                ?? throw new Exception(Services.Localization.Get("Exc_QuiltMetaNoLoader"));

            // 2. Готовый профиль версии (id, библиотеки, аргументы)
            string profileUrl =
                $"https://meta.quiltmc.org/v3/versions/loader/{mcVersion}/{loaderVersion}/profile/json";
            string profileJson = await Services.Http.GetStringAsync(profileUrl, userAgent: "KVANTLauncher/1.1", ct: ct);

            // 3. Имя версии берём ИЗ профиля (id) — так гарантированно совпадает с тем,
            //    что запишет CmlLib; без id собираем сами в формате Quilt.
            string quiltName;
            try
            {
                var profile = Newtonsoft.Json.Linq.JObject.Parse(profileJson);
                quiltName = profile["id"]?.ToString() ?? "";
            }
            catch { quiltName = ""; }
            if (string.IsNullOrWhiteSpace(quiltName))
                quiltName = $"quilt-loader-{loaderVersion}-{mcVersion}";

            string versionPath = System.IO.Path.Combine(_path.BasePath, "versions", quiltName);
            Directory.CreateDirectory(versionPath);
            string jsonFileName = System.IO.Path.Combine(versionPath, $"{quiltName}.json");
            await File.WriteAllTextAsync(jsonFileName, profileJson, ct);

            TxtStatus.Text = Services.Localization.Format("Status_QuiltInstalled", mcVersion);
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА» — не превращаем в «Ошибка»
        catch (Exception ex)
        {
            throw new Exception(Services.Localization.Format("Exc_QuiltInstall", ex.Message));
        }
    }

    private async Task InstallNeoForge(string mcVersion, CancellationToken ct = default)
    {
        TxtStatus.Text = Services.Localization.Format("Status_NeoforgeSearching", mcVersion);
        try
        {
            bool is1201 = mcVersion == "1.20.1";
            string artifact = is1201 ? "forge" : "neoforge";
            string group    = is1201 ? "net/neoforged/forge" : "net/neoforged/neoforge";
            string apiUrl   = $"https://maven.neoforged.net/api/maven/versions/releases/{group.Replace('/', '.')}";

            // 1. Получаем список релизных версий
            string json = await Services.Http.GetStringAsync(
                $"https://maven.neoforged.net/api/maven/versions/releases/{group}",
                userAgent: "Mozilla/5.0", timeout: TimeSpan.FromMinutes(5), ct: ct);
            var data = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(json);
            var allVers = data?["versions"]?.ToObject<List<string>>() ?? new List<string>();

            // NeoForge версии для 1.20.2+ имеют вид "20.2.xxx", для 1.20.1 — "1.20.1-47.x.x"
            string prefix = is1201 ? $"{mcVersion}-" : mcVersion.Substring(2) + ".";
            string? loaderVer = allVers
                .Where(v => v.StartsWith(prefix))
                .Where(v => !v.Contains("beta") && !v.Contains("alpha"))
                .OrderByDescending(v => v)
                .FirstOrDefault();

            if (string.IsNullOrEmpty(loaderVer))
                throw new Exception(Services.Localization.Format("Exc_NeoforgeNotReleased", mcVersion));

            // 2. Скачиваем installer.jar
            string installerUrl = $"https://maven.neoforged.net/releases/{group}/{loaderVer}/{artifact}-{loaderVer}-installer.jar";
            TxtStatus.Text = Services.Localization.Format("Status_NeoforgeInstallerDownloading", loaderVer);
            byte[] installerBytes = await Services.Http.GetByteArrayAsync(installerUrl,
                userAgent: "Mozilla/5.0", timeout: TimeSpan.FromMinutes(5), ct: ct);

            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KVANT_NEOFORGE");
            Directory.CreateDirectory(tempDir);
            string installerPath = System.IO.Path.Combine(tempDir, $"neoforge-{loaderVer}-installer.jar");
            await File.WriteAllBytesAsync(installerPath, installerBytes, ct);

            // 2.1. Проверка SHA-256 по официальному чексумму maven.neoforged.net
            //     (сегодня maven не публикует чексуммы — до их появления файл принимается
            //      с предупреждением и записью вычисленного хеша в лог, см. trusted_assets.json)
            bool verified = await Services.DownloadVerifier.VerifyRemoteChecksumAsync(
                "neoforge-installer", installerUrl, installerPath, Services.Http.Client);
            if (!verified)
            {
                throw new Exception(Services.Localization.Get("Exc_NeoforgeSha"));
            }

            // 3. Запускаем: java -jar installer.jar --installClient <mcDir>
            // Используем ту же Java, что и для игры
            string javaExe = GetInstallerJavaPath();
            TxtStatus.Text = Services.Localization.Format("Status_NeoforgeInstalling", loaderVer);

            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName  = javaExe,
                    Arguments = $"-jar \"{installerPath}\" --installClient \"{_path.BasePath}\"",
                    WorkingDirectory      = tempDir,
                    UseShellExecute       = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    CreateNoWindow        = true
                }
            };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) Dispatcher.Invoke(() => TxtStatus.Text = e.Data.Length > 80 ? e.Data[..80] : e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await WaitForInstallerAsync(proc, ct);

            if (proc.ExitCode != 0)
                throw new Exception(Services.Localization.Format("Exc_NeoforgeExitCode", proc.ExitCode));

            TxtStatus.Text = Services.Localization.Format("Status_NeoforgeInstalled", loaderVer);
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА» — не превращаем в «Ошибка»
        catch (Exception ex)
        {
            throw new Exception(Services.Localization.Format("Exc_NeoforgeInstall", ex.Message));
        }
    }

    /// <summary>
    /// Ожидание внешнего установщика с учётом «ОТМЕНЫ»: при отмене процесс убиваем,
    /// иначе он продолжил бы ставить игру уже после отказа пользователя.
    /// </summary>
    private static async Task WaitForInstallerAsync(Process proc, CancellationToken ct)
    {
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception ex) { Services.LauncherLog.Error("Не удалось остановить установщик после отмены", ex); }
            throw;
        }
    }

    // Возвращает реальное имя установленной версии OptiFine, или пустую строку если не удалось
    private async Task<string> EnsureOptiFine(string mcVersion, CancellationToken ct = default)
    {
        TxtStatus.Text = Services.Localization.Format("Status_OptiFineSearching", mcVersion);
        try
        {
            // Сначала проверяем — может OptiFine уже установлен?
            var localVersions = await _launcher.GetAllVersionsAsync();
            foreach (var v in localVersions)
            {
                if (v.Name.Contains("OptiFine", StringComparison.OrdinalIgnoreCase) &&
                    v.Name.Contains(mcVersion, StringComparison.OrdinalIgnoreCase))
                    return v.Name;
            }

            // Общий клиент: UA/таймаут задаём на каждый запрос
            const string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
            var slowTimeout = TimeSpan.FromMinutes(5);

            // Перебираем суффиксы от новых к старым
            var suffixes = new[] { "J2","J1","J","I9","I8","I7","I6","I5","I4","I3","I2","I1","I","H9","H8","H7","H6","H5" };
            string? downloadUrl = null;
            string? jarName = null;

            // Зеркало 1: Официальный adloadx
            foreach (var s in suffixes)
            {
                ct.ThrowIfCancellationRequested(); // N4: «ОТМЕНА» прерывает перебор зеркал
                string name = $"OptiFine_{mcVersion}_HD_U_{s}.jar";
                string url  = $"https://optifine.net/adloadx?f={name}";
                try
                {
                    var r = await Services.Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ua, slowTimeout, ct);
                    if (r.IsSuccessStatusCode && r.Content.Headers.ContentLength > 100_000)
                    { downloadUrl = url; jarName = name; r.Dispose(); break; }
                    r.Dispose();
                }
                catch { LogError("Необработанное исключение в блоке try"); }
            }

            // Зеркало 2: bmclapi (популярное китайское зеркало, работает глобально)
            if (downloadUrl == null)
            {
                foreach (var s in suffixes)
                {
                    ct.ThrowIfCancellationRequested(); // N4: «ОТМЕНА» прерывает перебор зеркал
                    string name = $"OptiFine_{mcVersion}_HD_U_{s}.jar";
                    string url  = $"https://bmclapi2.bangbang93.com/optifine/{mcVersion}/HD_U/{s}";
                    try
                    {
                        var r = await Services.Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ua, slowTimeout, ct);
                        if (r.IsSuccessStatusCode)
                        { downloadUrl = url; jarName = name; r.Dispose(); break; }
                        r.Dispose();
                    }
                    catch { LogError("Необработанное исключение в блоке try"); }
                }
            }

            if (downloadUrl == null || jarName == null)
                throw new Exception(Services.Localization.Format("Exc_OptiFineNotFound", mcVersion));

            TxtStatus.Text = Services.Localization.Format("Status_DownloadingFile", jarName);
            byte[] bytes = await Services.Http.GetByteArrayAsync(downloadUrl, ua, slowTimeout, ct);
            if (bytes.Length < 100_000)
                throw new Exception(Services.Localization.Get("Exc_OptiFineEmpty"));

            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KVANT_OPTIFINE");
            Directory.CreateDirectory(tempDir);
            string jarPath = System.IO.Path.Combine(tempDir, jarName);
            await File.WriteAllBytesAsync(jarPath, bytes, ct);

            // Запускаем: java -jar OptiFine.jar <mcDir> — это официальный headless-режим
            string javaExe = GetInstallerJavaPath();
            TxtStatus.Text = Services.Localization.Get("Status_OptiFineInstalling");
            var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName   = javaExe,
                    Arguments  = $"-jar \"{jarPath}\" \"{_path.BasePath}\"",
                    WorkingDirectory       = tempDir,
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    CreateNoWindow         = true
                }
            };
            proc.Start();
            string outTxt = await proc.StandardOutput.ReadToEndAsync();
            string errTxt = await proc.StandardError.ReadToEndAsync();
            await WaitForInstallerAsync(proc, ct);

            // Проверяем появление версии
            await LoadVersions();
            var updated = await _launcher.GetAllVersionsAsync();
            foreach (var v in updated)
            {
                if (v.Name.Contains("OptiFine", StringComparison.OrdinalIgnoreCase) &&
                    v.Name.Contains(mcVersion, StringComparison.OrdinalIgnoreCase))
                {
                    TxtStatus.Text = Services.Localization.Format("Status_OptiFineInstalled", v.Name);
                    return v.Name;
                }
            }

            // Если тихий режим не сработал — открываем GUI-установщик
            Dispatcher.Invoke(() =>
            {
                var res = MessageBox.Show(
                    Services.Localization.Get("Msg_OptiFineSilentFailed"),
                    "OptiFine", MessageBoxButton.OK, MessageBoxImage.Information);
                Process.Start(new ProcessStartInfo { FileName = javaExe, Arguments = $"-jar \"{jarPath}\"", UseShellExecute = false });
            });
            return "";
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА» — не превращаем в пустой результат
        catch (Exception ex)
        {
            TxtStatus.Text = Services.Localization.Format("Status_OptiFineError", ex.Message);
            return "";
        }
    }

    private string _javaRuntimeDir => System.IO.Path.Combine(_path.BasePath, "java-runtime");

    /// <summary>Возвращает путь к java.exe для запуска инсталляторов (использует Java из CmlLib или системную)</summary>
    private string GetInstallerJavaPath()
    {
        // Пробуем найти ту же Java, что CmlLib использовал последний раз
        if (!string.IsNullOrEmpty(_cachedJavaPath) && File.Exists(_cachedJavaPath))
            return _cachedJavaPath;

        // Ищем java.exe в стандартных местах
        var candidates = new[]
        {
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Java"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Eclipse Adoptium"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft"),
            System.IO.Path.Combine(_path.BasePath, "..", "runtime"),  // CmlLib скачивает Java сюда
            _javaRuntimeDir, // Наша скачанная Java
        };
        foreach (var dir in candidates)
        {
            if (!Directory.Exists(dir)) continue;
            var found = Directory.GetFiles(dir, "java.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (found != null) return found;
        }
        return "java"; // Фоллбэк: системный PATH
    }

    /// <summary>Определяет, какая версия Java нужна для Minecraft</summary>
    /// <summary>Скачивает Java с Adoptium если нужной версии нет</summary>
    private async Task<string> EnsureJavaAvailable(int requiredVersion, CancellationToken ct = default)
    {
        // Сначала проверяем системную Java
        string existingJava = FindJavaWithVersion(requiredVersion);
        if (!string.IsNullOrEmpty(existingJava))
            return existingJava;

        // Java не найдена — скачиваем
        TxtStatus.Text = Services.Localization.Format("Status_JavaDownloading", requiredVersion);

        try
        {
            string zipPath = System.IO.Path.Combine(_path.BasePath, $"java-{requiredVersion}.zip");
            string extractDir = System.IO.Path.Combine(_javaRuntimeDir, $"java-{requiredVersion}");

            if (!Directory.Exists(extractDir))
            {
                Directory.CreateDirectory(_javaRuntimeDir);

                // Один общий клиент: таймаут 10 мин — на каждый запрос
                var longTimeout = TimeSpan.FromMinutes(10);

                // 1. Берём ссылку и ОФИЦИАЛЬНЫЙ SHA-256 из API Adoptium (доверенный источник)
                string metaUrl = $"https://api.adoptium.net/v3/assets/latest/{requiredVersion}/hotspot" +
                                 "?architecture=x64&image_type=jdk&os=windows&vendor=eclipse";
                string metaJson = await Services.Http.GetStringAsync(metaUrl, timeout: longTimeout, ct: ct);
                var meta = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JArray>(metaJson);
                var pkg = meta?.FirstOrDefault()?["binary"]?["package"];
                string? downloadUrl = pkg?["link"]?.ToString();
                string? expectedSha256 = pkg?["checksum"]?.ToString();

                if (string.IsNullOrEmpty(downloadUrl) || string.IsNullOrEmpty(expectedSha256))
                    throw new Exception(Services.Localization.Get("Exc_AdoptiumApi"));

                // 2. Скачиваем сам пакет по официальной ссылке
                using (var response = await Services.Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, timeout: longTimeout, ct: ct))
                {
                    response.EnsureSuccessStatusCode();

                    long? totalBytes = response.Content.Headers.ContentLength;
                    using (var stream = await response.Content.ReadAsStreamAsync(ct))
                    using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
                    {
                        byte[] buffer = new byte[8192];
                        long downloaded = 0;
                        int bytesRead;

                        while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                        {
                            await fileStream.WriteAsync(buffer, 0, bytesRead, ct);
                            downloaded += bytesRead;

                            if (totalBytes > 0)
                            {
                                int progress = (int)(downloaded * 100 / totalBytes.Value);
                                TxtStatus.Text = Services.Localization.Format("Status_JavaDownloadingProgress", requiredVersion, progress);
                            }
                        }
                    }

                    // 3. Сверяем SHA-256 с официальным чексуммом Adoptium (несовпадение = отказ, файл удаляется)
                    if (!Services.DownloadVerifier.VerifyAgainstExpected(
                            "adoptium-jdk", expectedSha256, zipPath,
                            pkg?["size"]?.ToObject<long>() ?? 0))
                    {
                        TxtStatus.Text = Services.Localization.Get("Status_JavaShaFail");
                        return FallbackSystemJava();
                    }
                }

                // Распаковываем
                ct.ThrowIfCancellationRequested();
                TxtStatus.Text = Services.Localization.Format("Status_JavaExtracting", requiredVersion);
                System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, extractDir);

                // Удаляем архив
                try { File.Delete(zipPath); } catch { LogError("Необработанное исключение в блоке try"); }
            }

            // Находим java.exe в распакованной папке
            string javaExe = Directory.GetFiles(extractDir, "java.exe", SearchOption.AllDirectories).FirstOrDefault() ?? "";
            if (!string.IsNullOrEmpty(javaExe))
            {
                TxtStatus.Text = Services.Localization.Format("Status_JavaInstalled", requiredVersion);
                return javaExe;
            }
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА» — не превращаем в «Ошибка»
        catch (Exception ex)
        {
            TxtStatus.Text = Services.Localization.Format("Status_JavaDownloadError", ex.Message);
        }

        return FallbackSystemJava();
    }

    /// <summary>
    /// F: честный фоллбэк <see cref="EnsureJavaAvailable"/>. Раньше здесь безусловно
    /// возвращался "java", а GetJavaVersion при ошибке врал 8 — игрок получал варнинг
    /// «у вас Java 8» вместо реальной причины. Теперь: java из PATH отдаётся только если
    /// она реально запускается (несовпадение версии потом честно покажет проверка
    /// в LaunchGame), иначе "" — LaunchGame сообщит конкретную ошибку.
    /// </summary>
    private string FallbackSystemJava()
        => GetJavaVersion("java") > 0 ? "java" : "";

    /// <summary>Ищет Java нужной версии в стандартных папках</summary>
    private string FindJavaWithVersion(int requiredVersion)
    {
        var candidates = new[]
        {
            _javaRuntimeDir,
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Java"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Eclipse Adoptium"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft"),
            System.IO.Path.Combine(_path.BasePath, "..", "runtime"),
        };

        foreach (var dir in candidates)
        {
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                var javaFiles = Directory.GetFiles(dir, "java.exe", SearchOption.AllDirectories);
                foreach (var java in javaFiles)
                {
                    int ver = GetJavaVersion(java);
                    if (ver >= requiredVersion)
                        return java;
                }
            }
        }
        return "";
    }

    private async Task InstallForge(string mcVersion, CancellationToken ct = default)
    {
        TxtStatus.Text = Services.Localization.Format("Status_ForgeInstalling", mcVersion);
        try
        {
            // CmlLib автоматически скачивает и запускает официальный Forge-установщик.
            // ВАЖНО: у ForgeInstaller.Install нет CancellationToken (проверено по API пакета),
            // поэтому отмена возможна только до и после этого вызова.
            ct.ThrowIfCancellationRequested();
            var forgeInstaller = new ForgeInstaller(_launcher);
            var versionName = await forgeInstaller.Install(mcVersion);
            ct.ThrowIfCancellationRequested();
            TxtStatus.Text = Services.Localization.Format("Status_ForgeInstalled", versionName);
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА» — не превращаем в «Ошибка»
        catch (Exception ex)
        {
            throw new Exception(Services.Localization.Format("Exc_ForgeInstall", ex.Message));
        }
    }



    /// <summary>Путь к файлу лога текущего запуска игры (см. CreateGameLog).</summary>
    private string? _gameLogPath;

    /// <summary>
    /// Создаёт файл лога игры: %LOCALAPPDATA%\KVANTLauncher\logs\game_&lt;версия&gt;_&lt;дата&gt;.log.
    /// Раньше stdout/stderr игры держались только в StringBuilder в памяти — после вылета
    /// можно было увидеть лишь хвост на 500 символов, а постmortem-диагностика была невозможна.
    /// </summary>
    private string CreateGameLog(string versionName)
    {
        string dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KVANTLauncher", "logs");
        Directory.CreateDirectory(dir);

        CleanupOldGameLogs(dir);

        char[] invalid = System.IO.Path.GetInvalidFileNameChars();
        string safe = new string(versionName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());

        _gameLogPath = System.IO.Path.Combine(dir, $"game_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        return _gameLogPath;
    }

    /// <summary>История логов не должна расти бесконечно: оставляем 30 свежих файлов.</summary>
    private static void CleanupOldGameLogs(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("game_*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(30);
            foreach (var f in files) f.Delete();
        }
        catch { /* чистка истории — не критично */ }
    }

    /// <summary>
    /// Дописывает строку консоли в буфер анализа с ограничением размера:
    /// раньше StringBuilder рос неограниченно (весь stdout долгой сессии в памяти).
    /// Полный текст всегда остаётся в лог-файле.
    /// </summary>
    private static void AppendGameOutput(StringBuilder buffer, string line)
    {
        const int MaxChars = 256 * 1024;
        lock (buffer)
        {
            buffer.AppendLine(line);
            if (buffer.Length > MaxChars)
                buffer.Remove(0, buffer.Length - MaxChars / 2);
        }
    }

    /// <summary>Открывает файл ассоциированной программой (лог .log — обычно Блокнот).</summary>
    private static void OpenFileInExplorer(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Services.LauncherLog.Error($"Не удалось открыть файл \"{path}\"", ex); }
    }

    /// <summary>
    /// Диалог вылета игры: без markdown-звёздочек (MessageBox показывает их буквально)
    /// и с кнопкой «Открыть лог», которая запускает полный лог запуска.
    /// </summary>
    private void ShowCrashDialog(string title, string message, string? logPath)
    {
        var win = new Window
        {
            Title = title,
            Width = 660,
            Height = 460,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.FromRgb(24, 24, 27)),
            ResizeMode = ResizeMode.NoResize
        };

        var root = new DockPanel { Margin = new Thickness(16) };

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        DockPanel.SetDock(buttons, Dock.Bottom);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Content = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.White,
            FontSize = 13
        };

        root.Children.Add(buttons);
        root.Children.Add(scroll);

        bool hasLog = !string.IsNullOrEmpty(logPath) && File.Exists(logPath);

        var btnCopy = new System.Windows.Controls.Button { Content = Services.Localization.Get("Btn_Copy"), Width = 130, Height = 32, Margin = new Thickness(0, 0, 8, 0) };
        btnCopy.Click += (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(message); } catch { /* буфер может быть занят */ }
            btnCopy.Content = "✓";
            _ = Task.Run(async () => { await Task.Delay(1200); Dispatcher.Invoke(() => btnCopy.Content = Services.Localization.Get("Btn_Copy")); });
        };
        buttons.Children.Add(btnCopy);

        if (hasLog)
        {
            var btnLog = new System.Windows.Controls.Button
            {
                Content = Services.Localization.Get("Btn_OpenLog"),
                Width = 130,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0)
            };
            string path = logPath!;
            btnLog.Click += (_, _) => OpenFileInExplorer(path);
            buttons.Children.Add(btnLog);
        }

        var btnClose = new System.Windows.Controls.Button { Content = Services.Localization.Get("Btn_Close"), Width = 110, Height = 32 };
        btnClose.Click += (_, _) => win.Close();
        buttons.Children.Add(btnClose);

        win.Content = root;
        win.ShowDialog();
    }

    private async Task LaunchGame(string nickname, string versionName, CancellationToken cancellationToken = default)
    {
        // A1: не даём «тихо» запустить офлайн-сессию под видом лицензионной.
        // Раньше при _session == null здесь без спроса создавалась offline-сессия.
        if (_currentAuthType == "Microsoft" && _session == null)
        {
            MessageBox.Show(
                Services.Localization.Get("Msg_MsNotAuthorized"),
                Services.Localization.Get("Msg_LoginRequiredTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtStatus.Text = Services.Localization.Get("Status_ReloginMicrosoft");
            return;
        }

        var session = _session ?? MSession.CreateOfflineSession(nickname);
        int selectedRAM = (int)SliderRAM.Value;
        
        // Инжектор скинов для не-Microsoft аккаунтов: ровно ОДИН вызов — ниже, перед
        // проверкой наличия jar (здесь раньше был второй вызов — лишний сетевой запрос).
        if (_currentAuthType != "Microsoft")
            TxtStatus.Text = Services.Localization.Get("Status_SkinSystemCheck");

        // ПЫТАЕМСЯ ПОЛУЧИТЬ РЕАЛЬНЫЙ UUID ОТ ELY.BY (Для скинов в мультиплеере)
        if (_currentAuthType == "Offline" || _currentAuthType == "ElyBy")
        {
            TxtStatus.Text = Services.Localization.Get("Status_ProfileSync");
            string realUuid = await GetElyByUuid(nickname, cancellationToken);
            if (!string.IsNullOrEmpty(realUuid) && realUuid.Length >= 32)
            {
                // Minecraft ожидает UUID с дефисами. Если их нет - добавим.
                if (!realUuid.Contains("-")) {
                    realUuid = $"{realUuid.Substring(0,8)}-{realUuid.Substring(8,4)}-{realUuid.Substring(12,4)}-{realUuid.Substring(16,4)}-{realUuid.Substring(20)}";
                }
                session = new MSession(nickname, session.AccessToken ?? "offline", realUuid);
            }
        }

        // Тип сессии: для 1.16.5+ нужен "msa", иначе игра ругается на чат/скины.
        // Раньше это делалось через Reflection с молчаливым catch — свойства MSession
        // обычные (set), поэтому присваиваем напрямую, а ошибки — в лог.
        try
        {
            session.UserType = "msa";
            // Ставим XUID только если его нет, чтобы не перетереть реальный (если есть)
            if (string.IsNullOrEmpty(session.Xuid)) session.Xuid = "1234567890";
        }
        catch (Exception ex) { LogError("Не удалось выставить UserType/Xuid сессии", ex); }

        // Убеждаемся, что инжектор для скинов загружен (если не Microsoft) — единственный вызов
        if (_currentAuthType != "Microsoft")
        {
            await EnsureAuthlibInjector(cancellationToken);
        
            string injectorPath = System.IO.Path.Combine(_path.BasePath, "authlib-injector.jar");
            if (!System.IO.File.Exists(injectorPath))
            {
                 MessageBox.Show(Services.Localization.Get("Msg_SkinSystemCritical"), Services.Localization.Get("Msg_KvantErrorTitle"));
                 BtnPlay.IsEnabled = true;
                 return;
            }
        }

        var launchOption = new MLaunchOption
        {
            MaximumRamMb = selectedRAM,
            Session = session
        };

        // Находим путь к Java, который будет использовать CmlLib
        var mcVersion = await _launcher.GetVersionAsync(versionName);

        // Определяем какая Java нужна и скачиваем если нужно
        int requiredJava = Services.JavaRequirements.GetRequiredJavaVersion(versionName);
        string javaPath = await EnsureJavaAvailable(requiredJava, cancellationToken);

        // F: пустой путь = ни установленной нужной Java, ни скачать не удалось.
        // Раньше подставлялся "java" и игрок видел варнинг «у вас Java 8» — теперь
        // честная ошибка с причиной.
        if (string.IsNullOrEmpty(javaPath))
        {
            TxtStatus.Text = Services.Localization.Format("Status_JavaNotFound", requiredJava);
            MessageBox.Show(
                Services.Localization.Format("Msg_JavaNotFound", requiredJava),
                Services.Localization.Get("Msg_JavaNotFoundTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        launchOption.JavaPath = javaPath;

        // ПРОВЕРКА JAVA
        int javaVer = GetJavaVersion(javaPath);

        if (javaVer == 0)
        {
            // Путь есть, но java по нему не запускается — честно сообщаем, без «Java 0»
            var res = MessageBox.Show(
                Services.Localization.Format("Msg_JavaPathInvalid", javaPath, versionName, requiredJava),
                Services.Localization.Get("Msg_JavaPathInvalidTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (res == MessageBoxResult.No) return;
        }
        else if (javaVer < requiredJava)
        {
            var res = MessageBox.Show(
                Services.Localization.Format("Msg_JavaVersionMismatch", versionName, requiredJava, javaVer),
                Services.Localization.Get("Msg_JavaVersionMismatchTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            
            if (res == MessageBoxResult.No) return;
        }

        // Устанавливаем JVM аргументы с учетом найденной версии Java
        launchOption.ExtraJvmArguments = GetJvmArguments(selectedRAM, javaVer);

        // Лог игры: пишем в файл на все попытки запуска (см. CreateGameLog)
        string gameLogPath = CreateGameLog(versionName);
        using var gameLogWriter = new StreamWriter(gameLogPath, append: false, Encoding.UTF8) { AutoFlush = true };

        // F: очистка кэша скинов — один раз на запуск, а не на каждую попытку в цикле ниже
        ClearMinecraftCache();

        while (_restartCount < 5)
        {
            TxtStatus.Text = Services.Localization.Get("Status_PreparingFiles");
            // B-блок (FastLaunch): чекбокс «пропускать проверку целостности» реально работает.
            // Пропускаем ТОЛЬКО когда профиль версии уже на диске: без него запускать нечего.
            if (!ShouldSkipIntegrityCheck(versionName))
                await _launcher.InstallAsync(versionName, cancellationToken: cancellationToken);
            else
                TxtStatus.Text = Services.Localization.Get("Status_FastLaunchSkipped");

            // УЛЬТИМАТИВНЫЙ ФИКС СКИНОВ: Устанавливаем и настраиваем CustomSkinLoader для модов
            await EnsureCustomSkinLoader(versionName, cancellationToken);

            // B-блок: возврат PatchVersionJsonForthlib (раньше вызов был удалён, потому что
            // он конфликтовал с authlib-injector: агент сам перенаправляет запросы, а JSON
            // подменял их ещё и жёстко — двойной редирект ломал скины).
            // Теперь метод вызывается ТОЛЬКО когда агент не ставится: без него в version.json
            // остаются mojang-URL и Ely.by не аутентифицируется вовсе — тут он и нужен.
            bool agentWillRun = (_currentAuthType == "ElyBy" || _currentAuthType == "Offline")
                                && System.IO.File.Exists(System.IO.Path.Combine(_path.BasePath, "authlib-injector.jar"));
            if (!agentWillRun)
                PatchVersionJsonForthlib(versionName);
            
            TxtStatus.Text = Services.Localization.Get("Status_LaunchingMinecraft");
            var process = await _launcher.CreateProcessAsync(versionName, launchOption);
            
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.CreateNoWindow = true;

            // stdout/stderr идут и в память (для watchdog/анализа), и в лог-файл
            StringBuilder gameOutput = new StringBuilder();
            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                AppendGameOutput(gameOutput, e.Data);
                try { gameLogWriter.WriteLine(e.Data); } catch { /* файл мог быть закрыт */ }
            };
            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                AppendGameOutput(gameOutput, e.Data);
                try { gameLogWriter.WriteLine(e.Data); } catch { /* файл мог быть закрыт */ }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            TxtStatus.Text = Services.Localization.Get("Status_GameRunning");
            bool killedByWatchdog = false;

            // WATCHDOG: Мгновенно убиваем процесс при обнаружении критической ошибки Fabric
            _ = Task.Run(async () =>
            {
                while (!process.HasExited)
                {
                    string output;
                    lock (gameOutput) output = gameOutput.ToString();
                    if (output.Contains("Incompatible mods found!") || 
                        output.Contains("requires version") && output.Contains("which is missing!"))
                    {
                        killedByWatchdog = true;
                        // Даем логам время "дотечь", чтобы мы могли их прочитать
                        await Task.Delay(1500); 
                        if (!process.HasExited)
{
    try { process.Kill(); }
    catch (Exception ex) { LogError("Не удалось убить процесс игры", ex); }
}
                        break;
                    }
                    await Task.Delay(500);
                }
            });

            await process.WaitForExitAsync();

            // Если вышли без ошибок — цикл окончен
            if (process.ExitCode == 0 && !killedByWatchdog) 
            {
                TxtStatus.Text = Services.Localization.Get("Status_GameClosed");
                break;
            }

            // АНАЛИЗ И ИСПРАВЛЕНИЕ
            var issues = GetLogAnalysis();
            string fullOutput;
            lock (gameOutput) fullOutput = gameOutput.ToString();
            
            var consoleDepMatch = System.Text.RegularExpressions.Regex.Matches(fullOutput, @"requires (?:version )?([^ ]+) or later of ([^, ]+)|requires ([^ ]+) \(([^)]+)\), which is missing!", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            foreach (System.Text.RegularExpressions.Match m in consoleDepMatch)
            {
                string ver = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value;
                string mId = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                issues.Add(Services.Localization.Format("Issue_ModDependency", mId, ver));
            }

            if (issues.Count > 0)
            {
                _restartCount++;
                string summary = string.Join("\n", issues.Distinct());
                TxtStatus.Text = Services.Localization.Format("Status_AutofixAttempt", _restartCount);

                // Флаг «что-то отключили» — из анализа, без поиска по локализованным строкам
                bool hasFixes = _logAnalysisMadeFixes;

                if (hasFixes)
                {
                    // Если мы что-то отключили, пробуем перезапустить
                    await Task.Delay(2000); 
                    continue; 
                }
                else
                {
                    // Если только нехватка модов — показываем список и останавливаем цикл
                    MessageBox.Show(Services.Localization.Format("Msg_ManualInstallRequired", summary), Services.Localization.Get("Msg_ModInstallTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
                    break;
                }
            }
            else
            {
                // Если ошибок не найдено, выводим сырой лог ошибки из консоли
                string lastLines = fullOutput.Length > 500 ? "..." + fullOutput.Substring(fullOutput.Length - 500) : fullOutput;
                TxtStatus.Text = Services.Localization.Format("Status_GameExitCode", process.ExitCode, gameLogPath);
                ShowCrashDialog(Services.Localization.Get("Msg_CrashExitCodeTitle"),
                    Services.Localization.Format("Msg_CrashExitCode", process.ExitCode, lastLines),
                    gameLogPath);
                break;
            }
        }

        if (_restartCount >= 5)
        {
            var finalIssues = GetLogAnalysis();
            string report = finalIssues.Count > 0 ? string.Join("\n", finalIssues) : Services.Localization.Get("Msg_UnknownError");
            ShowCrashDialog(Services.Localization.Get("Msg_AttemptsExhaustedTitle"),
                Services.Localization.Format("Msg_AttemptsExhausted", report),
                gameLogPath);
            _restartCount = 0;
        }

        int behavior = 0;
        Dispatcher.Invoke(() => behavior = ComboLauncherBehavior.SelectedIndex);
        if (behavior == 0)
        {
            Application.Current.Shutdown();
        }
        else if (behavior == 1)
        {
            // B-блок: пункт «Свернуть в трей» раньше не делал ничего (MinimizeToTray
            // был мёртвым кодом) — теперь лаунчер честно сворачивается и ждёт в трее.
            Dispatcher.Invoke(MinimizeToTray);
        }
        // behavior == 2 — «Ничего не делать»: окно остаётся на месте
    }

    /// <summary>
    /// Сворачивает лаунчер в трей: иконка с контекстным меню (Открыть / Выход).
    /// Повторное сворачивание не плодит дубли иконок.
    /// </summary>
    private void MinimizeToTray()
    {
        if (_trayIcon != null)
        {
            // Уже в трее — просто показываем уведомление (окно могли скрыть иначе)
            _trayIcon.Visible = true;
            this.Hide();
            return;
        }

        _trayIcon = new NotifyIcon
        {
            Visible = true,
            Text = Services.Localization.Get("Tray_Minimized")
        };

        // Тщательно загружаем иконку
        try
        {
            // 1. Пытаемся из ресурсов
            var iconUri = new Uri("pack://application:,,,/logo_green.png");
            var info = System.Windows.Application.GetResourceStream(iconUri);
            if (info != null)
            {
                using (var stream = info.Stream)
                using (var bitmap = new System.Drawing.Bitmap(stream))
                {
                    _trayIcon.Icon = IconFromBitmap(bitmap);
                }
            }
            // 2. Пытаемся из файла на диске (строго по пути установки)
            else 
            {
                string iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logo_green.png");
                // Также пробуем .ico если он есть
                string icoPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logo.ico");

                if (System.IO.File.Exists(icoPath))
                {
                    _trayIcon.Icon = new System.Drawing.Icon(icoPath);
                }
                else if (System.IO.File.Exists(iconPath))
                {
                    using (var bitmap = new System.Drawing.Bitmap(iconPath))
                    {
                        _trayIcon.Icon = IconFromBitmap(bitmap);
                    }
                }
                else
                {
                    _trayIcon.Icon = System.Drawing.SystemIcons.Application;
                }
            }
        }
        catch
        {
            _trayIcon.Icon = System.Drawing.SystemIcons.Application;
        }

        _trayIcon.DoubleClick += (s, e) => RestoreFromTray();

        // Контекстное меню: иначе из трея невозможно и выйти, и вернуться
        var menu = new ContextMenuStrip();
        menu.Items.Add(Services.Localization.Get("Tray_Open"), null, (s, e) => RestoreFromTray());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Services.Localization.Get("Tray_Exit"), null, (s, e) => ExitFromTray());
        _trayIcon.ContextMenuStrip = menu;

        // Скрываем окно
        this.Hide();
    }

    /// <summary>
    /// Иконка из битмапа без утечки HICON: FromHandle владеет handle'ом битмапа,
    /// поэтому делаем копию (Clone) и освобождаем оригинал через DestroyIcon.
    /// </summary>
    private static System.Drawing.Icon IconFromBitmap(System.Drawing.Bitmap bitmap)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            hIcon = bitmap.GetHicon();
            using var tmp = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)tmp.Clone();
        }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private void RestoreFromTray()
    {
        // Показываем окно обратно
        this.Show();
        this.WindowState = WindowState.Normal;
        this.Activate();

        DisposeTrayIcon();
    }

    /// <summary>Выход из трея: снимаем иконку и полностью закрываем приложение.</summary>
    private void ExitFromTray()
    {
        DisposeTrayIcon();
        SaveSettings();
        Application.Current.Shutdown();
    }

    /// <summary>Убирает иконку из трея (восстановление окна, закрытие приложения).</summary>
    private void DisposeTrayIcon()
    {
        if (_trayIcon == null) return;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayIcon = null;
    }

    /// <summary>
    /// Разбор версии вида «v1.2.0 Alpha», «1.2.0-alpha», «1.2», «1.2.0.3».
    /// Нечисловая часть считается пре-релизным тегом (пусто = стабильный релиз).
    /// </summary>
    private async Task CheckForUpdates()
    {
        try
        {
            // Запрашиваем JSON с вашего хостинга (например, GitHub)
            var response = await Services.Http.GetStringAsync(UpdateInfoUrl);
            var updateInfo = JsonConvert.DeserializeObject<UpdateData>(response);

            // Сравнение версий по semver с нормализацией формата:
            // раньше было строковое неравенство ("1.2.0 Alpha" != "1.2.0-alpha" != "1.2.0"),
            // любое расхождение формата давало ложное «доступно обновление» (и цикл, если
            // манифест не обновился). Обновление предлагаем только при РЕАЛЬНО новой версии.
            if (updateInfo != null && Services.SemVer.IsNewer(updateInfo.Version, CurrentVersion))
            {
                // Обновление выполняется только по HTTPS — иначе отказ
                if (string.IsNullOrEmpty(updateInfo.DownloadUrl) ||
                    !updateInfo.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    Services.DownloadVerifier.Log(
                        $"UPDATE: отказ — DownloadUrl не HTTPS: \"{updateInfo.DownloadUrl}\"");
                    return;
                }

                var result = MessageBox.Show(
                    Services.Localization.Format("Msg_UpdateAvailable", updateInfo.Version, updateInfo.Changelog),
                    Services.Localization.Get("Msg_UpdateTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (result == MessageBoxResult.Yes)
                {
                    // Скачиваем обновление во временную папку
                    string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KVANT_Update");
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, true);
                    Directory.CreateDirectory(tempDir);

                    TxtStatus.Text = Services.Localization.Get("Status_DownloadingUpdate");
                    using (var downloadResponse = await Services.Http.GetAsync(
                        updateInfo.DownloadUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead,
                        timeout: TimeSpan.FromMinutes(30)))
                    {
                        downloadResponse.EnsureSuccessStatusCode();

                        long? totalBytes = downloadResponse.Content.Headers.ContentLength;
                        using (var stream = await downloadResponse.Content.ReadAsStreamAsync())
                        using (var fileStream = new FileStream(System.IO.Path.Combine(tempDir, "KVANTLauncher_Setup.exe"), FileMode.Create, FileAccess.Write))
                        {
                            byte[] buffer = new byte[8192];
                            long downloaded = 0;
                            int bytesRead;
                            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                            {
                                await fileStream.WriteAsync(buffer, 0, bytesRead);
                                downloaded += bytesRead;
                                if (totalBytes > 0)
                                {
                                    int progress = (int)(downloaded * 100 / totalBytes.Value);
                                    TxtStatus.Text = Services.Localization.Format("Status_UpdateProgress", progress);
                                }
                            }
                        }
                    }

                    // Проверка SHA-256 установщика ДО запуска: мы скачали файл и собираемся
                    // его выполнить, поэтому доверять ему нельзя без контрольной суммы
                    string setupPath = System.IO.Path.Combine(tempDir, "KVANTLauncher_Setup.exe");
                    bool approved;
                    if (!string.IsNullOrWhiteSpace(updateInfo.Sha256))
                    {
                        approved = Services.DownloadVerifier.VerifyAgainstExpected(
                            "self-update", updateInfo.Sha256.Trim(), setupPath);
                        if (!approved)
                        {
                            TxtStatus.Text = Services.Localization.Get("Status_UpdateShaMismatch");
                            MessageBox.Show(
                                Services.Localization.Get("Msg_UpdateShaFailed"),
                                Services.Localization.Get("Msg_UpdateCheckTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                            return;
                        }
                    }
                    else
                    {
                        // Нет хеша в манифесте — сами не решаем, спрашиваем пользователя
                        Services.DownloadVerifier.Log(
                            $"UPDATE: в update_info.json нет SHA-256 для {updateInfo.Version} — требуется явное подтверждение");
                        approved = MessageBox.Show(
                            Services.Localization.Get("Msg_UpdateNoSha"),
                            Services.Localization.Get("Msg_UpdateCheckTitle"),
                            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
                        if (!approved) return;
                    }

                    // Запускаем установку: /SILENT — без мусорного диалога Inno поверх,
                    // /CLOSEAPPLICATIONS — установщик сам закроет блокирующие файлы
                    var installer = Process.Start(new ProcessStartInfo
                    {
                        FileName = setupPath,
                        Arguments = "/SILENT /CLOSEAPPLICATIONS /SP-",
                        UseShellExecute = true
                    });

                    if (installer == null)
                    {
                        TxtStatus.Text = Services.Localization.Get("Status_UpdateInstallerFailed");
                        return;
                    }

                    Services.DownloadVerifier.Log($"UPDATE: установщик запущен ({setupPath}), лаунчер закрывается");
                    // Закрываем текущий лаунчер, чтобы установщик заменил файлы
                    Application.Current.Shutdown();
                }
            }
        }
        catch (Exception ex)
        {
            LogError("Ошибка проверки обновлений", ex);
            TxtStatus.Text = Services.Localization.Get("Status_UpdateCheckError");
        }
    }
    private bool IsFabricVersion(string version)
    {
        // Честная проверка через список доступных версий
        return _availableFabricVersions.Contains(version);
    }

    // NeoForge: официально поддерживает 1.20.2+, а для 1.20.1 — форк под именем «forge»
    private bool IsNeoForgeVersion(string version)
    {
        // Честная проверка: есть ли эта версия в списке доступных на Maven
        return _availableNeoForgeVersions.Contains(version);
    }

    // Quilt: официальный список поддерживаемых версий игры — Quilt Meta
    private bool IsQuiltVersion(string version)
    {
        return _availableQuiltVersions.Contains(version);
    }

    // OptiFine: поддерживает 1.8 - 1.21
    private bool IsOptiFineVersion(string version)
    {
        // Честная проверка: есть ли эта версия на BMCLAPI
        return _availableOptiFineVersions.Contains(version);
    }

    private async Task FetchModListsAsync()
    {
        TxtStatus.Text = Services.Localization.Get("Status_ModApiConnecting");
        try
        {
            // Общий клиент: KVANTLauncher/1.1, таймаут 15 с на каждый запрос модов
            const string ua = "KVANTLauncher/1.1";
            var apiTimeout = TimeSpan.FromSeconds(15);

            // 1. OptiFine (BMCLAPI)
            try
            {
                var optiResp = await Services.Http.GetStringAsync("https://bmclapi2.bangbang93.com/optifine/metadata", ua, apiTimeout);
                var optiArray = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JArray>(optiResp);
                if (optiArray != null)
                {
                    foreach (var item in optiArray)
                    {
                        string? mcVer = item["mcversion"]?.ToString();
                        if (!string.IsNullOrEmpty(mcVer)) _availableOptiFineVersions.Add(mcVer);
                    }
                }
            }
            catch { LogError("Необработанное исключение в блоке try"); }

            // 2. NeoForge (Maven)
            try
            {
                _availableNeoForgeVersions.Add("1.20.1"); // Стабильный форк
                string neoApi = "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge";
                var neoResp = await Services.Http.GetStringAsync(neoApi, ua, apiTimeout);
                var neoData = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(neoResp);
                var versions = neoData?["versions"]?.ToObject<List<string>>();
                if (versions != null)
                {
                    foreach (var v in versions)
                    {
                        var parts = v.Split('.');
                        if (parts.Length >= 2)
                        {
                            string mcVer = $"1.{parts[0]}.{parts[1]}";
                            if (parts[1] == "0") mcVer = $"1.{parts[0]}";
                            _availableNeoForgeVersions.Add(mcVer);
                        }
                    }
                }
            }
            catch { LogError("Необработанное исключение в блоке try"); }

            // 3. Fabric (Meta Meta API)
            try
            {
                var fabricResp = await Services.Http.GetStringAsync("https://meta.fabricmc.net/v2/versions/game", ua, apiTimeout);
                var fabricArray = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JArray>(fabricResp);
                if (fabricArray != null)
                {
                    foreach (var item in fabricArray)
                    {
                        if (item["stable"]?.ToObject<bool>() == true)
                        {
                            string? mcVer = item["version"]?.ToString();
                            if (!string.IsNullOrEmpty(mcVer)) _availableFabricVersions.Add(mcVer);
                        }
                    }
                }
            }
            catch { LogError("Необработанное исключение в блоке try"); }

            // 4. Quilt (Quilt Meta API, зеркало BMCLAPI — как фоллбэк при недоступности)
            foreach (var quiltUrl in new[]
                     {
                         "https://meta.quiltmc.org/v3/versions/game",
                         "https://bmclapi2.bangbang93.com/quilt-meta/v3/versions/game"
                     })
            {
                if (_availableQuiltVersions.Count > 0) break; // основной источник уже ответил
                try
                {
                    var quiltResp = await Services.Http.GetStringAsync(quiltUrl, ua, apiTimeout);
                    var quiltArray = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JArray>(quiltResp);
                    if (quiltArray != null)
                    {
                        foreach (var item in quiltArray)
                        {
                            if (item["stable"]?.ToObject<bool>() == true)
                            {
                                string? mcVer = item["version"]?.ToString();
                                if (!string.IsNullOrEmpty(mcVer)) _availableQuiltVersions.Add(mcVer);
                            }
                        }
                    }
                }
                catch { LogError($"Quilt Meta недоступен ({quiltUrl}) — пробуем следующий источник"); }
            }

            // ФОЛБЭКИ: Если интернета нет или API лежат, добавляем популярные версии
            if (_availableOptiFineVersions.Count == 0)
            {
                string[] common = { "1.7.10", "1.8.8", "1.8.9", "1.12.2", "1.14.4", "1.15.2", "1.16.5", "1.17.1", "1.18.2", "1.19.2", "1.19.4", "1.20.1", "1.20.4", "1.21" };
                foreach (var v in common) _availableOptiFineVersions.Add(v);
            }
            if (_availableFabricVersions.Count == 0)
            {
                string[] common = { "1.14.4", "1.15.2", "1.16.5", "1.17.1", "1.18.2", "1.19.2", "1.20.1", "1.20.4", "1.21" };
                foreach (var v in common) _availableFabricVersions.Add(v);
            }
            if (_availableQuiltVersions.Count == 0)
            {
                // Quilt стабильно поддерживает 1.16.5+ (официально — с 1.14, но пойманы стабильные)
                string[] common = { "1.16.5", "1.17.1", "1.18.2", "1.19.2", "1.20.1", "1.20.4", "1.21" };
                foreach (var v in common) _availableQuiltVersions.Add(v);
            }
            if (_availableNeoForgeVersions.Count <= 1)
            {
                string[] common = { "1.20.1", "1.20.2", "1.20.4", "1.21" };
                foreach (var v in common) _availableNeoForgeVersions.Add(v);
            }

            // Обновляем список версий, если они уже были загружены
            var allVers = await _launcher.GetAllVersionsAsync();
            Dispatcher.Invoke(() => UpdateVersionList(allVers));
        }
        catch { LogError("Необработанное исключение в блоке try"); }
    }

    /// <summary>
    /// F: очистка кэша скинов перед запуском (чтобы не висели старые скины).
    /// Вызывается ОДИН раз на запуск, до цикла рестартов.
    /// Раньше здесь также удалялись webcache и launcher_accounts.json — файлы
    /// официального лаунчера, которые KVANT не создаёт: их удаление каждый запуск
    /// было лишней работой и рисковало кэшем лицензионного входа.
    /// </summary>
    private void ClearMinecraftCache()
    {
        try
        {
            string p = System.IO.Path.Combine(_path.BasePath, "assets", "skins");
            if (System.IO.File.Exists(p)) System.IO.File.Delete(p);
            else if (Directory.Exists(p)) Directory.Delete(p, true);
        }
        catch { LogError("Необработанное исключение в блоке try"); }
    }

    private void PatchVersionJsonForthlib(string versionName)
    {
        try
        {
            string jsonPath = System.IO.Path.Combine(_path.BasePath, "versions", versionName, $"{versionName}.json");
            if (!System.IO.File.Exists(jsonPath)) return;

            string content = System.IO.File.ReadAllText(jsonPath);
            
            string elyApi = "https://authserver.ely.by";
            // Список хостов (и http, и https для верности)
            string[] mojangHosts = { 
                "https://authserver.mojang.com", "http://authserver.mojang.com",
                "https://sessionserver.mojang.com", "http://sessionserver.mojang.com",
                "https://api.mojang.com", "http://api.mojang.com",
                "https://api.minecraftservices.com", "http://api.minecraftservices.com"
            };

            bool changed = false;
            if (_currentAuthType == "ElyBy")
            {
                foreach (var host in mojangHosts)
                {
                    if (content.Contains(host))
                    {
                        content = content.Replace(host, elyApi);
                        changed = true;
                    }
                }
            }
            else
            {
                if (content.Contains(elyApi))
                {
                    content = content.Replace(elyApi, "https://authserver.mojang.com");
                    changed = true;
                }
            }
            
            if (changed) System.IO.File.WriteAllText(jsonPath, content);
        }
        catch { LogError("Необработанное исключение в блоке try"); }
    }

    private IEnumerable<MArgument> GetJvmArguments(int ram, int jv = -1)
    {
        var extraArgs = new List<string>();

        if (_currentAuthType == "ElyBy" || _currentAuthType == "Offline")
        {
            string originalPath = System.IO.Path.Combine(_path.BasePath, "authlib-injector.jar");
            if (System.IO.File.Exists(originalPath))
            {
                string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KVANT_LAUNCHER");
                if (!Directory.Exists(tempDir)) Directory.CreateDirectory(tempDir);
                string tempJarPath = System.IO.Path.Combine(tempDir, "authlib-injector.jar");
                
                try { System.IO.File.Copy(originalPath, tempJarPath, true); } catch { tempJarPath = originalPath; }

                string elyUrl = "https://ely.by";
                // 1. УЛЬТИМАТИВНАЯ ТОЧКА ВХОДА (Обязательно в кавычках для путей с пробелами)
                extraArgs.Add($"-javaagent:\"{tempJarPath}\"={elyUrl}");
                
                // 2. Редиректы для инжектора
                extraArgs.Add($"-Dauthlibinjector.mojang.url={elyUrl}");
                extraArgs.Add($"-Dauthlibinjector.yggdrasil.url={elyUrl}");
                extraArgs.Add("-Dauthlibinjector.side=client");
                
                // 3. ФИКСЫ СОВМЕСТИМОСТИ (Без api.env=custom, это ломает инжектор)
                extraArgs.Add("-Dminecraft.user.checkChatSignature=false");
                extraArgs.Add("-Dminecraft.user.checkChatSecurity=false");
                extraArgs.Add("-Djava.net.preferIPv4Stack=true");

                // 5. Фикс для Java 16+ (1.16+)
                // Добавляем --add-opens только если Java 9 или новее, 
                // иначе Java 8 (Minecraft 1.16.5) вылетит с ошибкой "Unrecognized option"
                string selectedVersion = "";
                Dispatcher.Invoke(() => { selectedVersion = ComboVersions.SelectedItem?.ToString() ?? ""; });
                
                if (jv == -1) jv = GetJavaVersion();
                if (jv >= 9 && (selectedVersion.Contains("1.16") || selectedVersion.Contains("1.17") || 
                                selectedVersion.Contains("1.18") || selectedVersion.Contains("1.19") || 
                                selectedVersion.Contains("1.20") || selectedVersion.Contains("1.21")))
                {
                    extraArgs.Add("--add-opens"); extraArgs.Add("java.base/java.lang=ALL-UNNAMED");
                    extraArgs.Add("--add-opens"); extraArgs.Add("java.base/java.net=ALL-UNNAMED");
                    extraArgs.Add("--add-opens"); extraArgs.Add("java.base/java.io=ALL-UNNAMED");
                    extraArgs.Add("--add-opens"); extraArgs.Add("java.base/java.util=ALL-UNNAMED");
                }
            }
        }

        var args = new List<string>
        {
            "-XX:+UseG1GC",
            "-XX:+ParallelRefProcEnabled",
            "-XX:MaxGCPauseMillis=200",
            "-XX:+UnlockExperimentalVMOptions"
        };
        
        args.InsertRange(0, extraArgs);

        return args.Select(x => new MArgument(x));
    }

    private async Task EnsureCustomSkinLoader(string versionName, CancellationToken ct = default)
    {
        if (_currentAuthType == "Microsoft") return; // Лицензионщикам не портим игру

        bool isModded = versionName.ToLower().Contains("forge") || 
                        versionName.ToLower().Contains("fabric") || 
                        versionName.ToLower().Contains("quilt");
        
        if (!isModded) return;

        try 
        {
            string minecraftPath = _path.BasePath;
            string modsDir = System.IO.Path.Combine(minecraftPath, "mods");
            if (!Directory.Exists(modsDir)) Directory.CreateDirectory(modsDir);

            // 1. СОЗДАЕМ КОНФИГ ДЛЯ CSL (Чтобы он знал про Ely.by)
            string cslConfigDir = System.IO.Path.Combine(minecraftPath, "CustomSkinLoader");
            if (!Directory.Exists(cslConfigDir)) Directory.CreateDirectory(cslConfigDir);
            
            string extraListPath = System.IO.Path.Combine(cslConfigDir, "ExtraList.json");
            // N5: пользовательский ExtraList.json НЕ затираем. Наш шаблон (Ely.by первым)
            // пишем только когда файла ещё нет — или он битый (CSL всё равно не сможет
            // его прочитать, а свои источники скинов пользователь настраивает сам).
            bool needSeedConfig = true;
            if (File.Exists(extraListPath))
            {
                try
                {
                    var existing = Newtonsoft.Json.Linq.JObject.Parse(
                        await File.ReadAllTextAsync(extraListPath, ct));
                    needSeedConfig = existing["list"] == null; // рабочий конфиг — не трогаем
                }
                catch { needSeedConfig = true; } // битый JSON — восстанавливаем
            }

            if (needSeedConfig)
            {
                string configJson = @"{
  ""version"": 1,
  ""list"": [
    {
      ""name"": ""Ely.by"",
      ""type"": ""CustomSkinAPI"",
      ""root"": ""https://ely.by/api/users/skin/""
    }
  ]
}";
                await File.WriteAllTextAsync(extraListPath, configJson, ct);
            }

            // 2. ПРОВЕРЯЕМ НАЛИЧИЕ МОДА
            string ownModPath = System.IO.Path.Combine(modsDir, "CustomSkinLoader-KVANT-FIX.jar");
            if (File.Exists(ownModPath))
            {
                // Наш файл — сверяем с доверенным хешем (несовпадение = удаление и перекачка)
                if (Services.DownloadVerifier.VerifyExisting("customskinloader", ownModPath))
                    return;
            }
            else if (Directory.GetFiles(modsDir, "*CustomSkinLoader*.jar").Length > 0)
            {
                return; // Пользователь сам поставил другой CSL — не вмешиваемся
            }

            TxtStatus.Text = Services.Localization.Get("Status_CslInstalling");

            // Доверенный источник берём из trusted_assets.json (Modrinth, Universal-сборка)
            var asset = Services.DownloadVerifier.GetAsset("customskinloader");
            if (asset == null || asset.Sources.Count == 0)
            {
                Services.DownloadVerifier.Log("SECURITY: отказ — нет доверенных источников customskinloader");
                return;
            }

            const string cslUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

            string destPath = System.IO.Path.Combine(modsDir, "CustomSkinLoader-KVANT-FIX.jar");
            bool installed = false;

            foreach (var source in asset.Sources)
            {
                ct.ThrowIfCancellationRequested(); // N4: «ОТМЕНА» прерывает перебор источников
                try
                {
                    byte[] bytes = await Services.Http.GetByteArrayAsync(source.Url, cslUa, ct: ct);
                    string tmp = destPath + ".download";
                    await File.WriteAllBytesAsync(tmp, bytes, ct);

                    if (Services.DownloadVerifier.VerifyPinned("customskinloader", source.Url, tmp))
                    {
                        if (File.Exists(destPath)) File.Delete(destPath);
                        File.Move(tmp, destPath);
                        installed = true;
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; } // «ОТМЕНА» не должна превращаться в молчаливый провал
                catch (Exception ex)
                {
                    Services.DownloadVerifier.Log($"customskinloader: ошибка загрузки {source.Url} — {ex.Message}");
                }
            }

            if (!installed)
                Services.DownloadVerifier.Log("SECURITY: customskinloader не установлен — источник не прошёл проверку SHA-256");
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Ошибка установки мода не должна вешать кнопку "Играть" */ }
    }

    private async Task<string> GetElyByUuid(string nickname, CancellationToken ct = default)
    {
        try
        {
            // API Ely.by для получения UUID по нику (таймаут 3 с — как раньше)
            using var resp = await Services.Http.GetAsync(
                $"https://ely.by/api/users/by/username/{nickname}",
                timeout: TimeSpan.FromSeconds(3), ct: ct);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                var data = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(json);
                string? uuid = data?["uuid"]?.ToString();
                if (!string.IsNullOrEmpty(uuid))
                {
                    return uuid;
                }
            }
        }
        catch (OperationCanceledException) { throw; } // «ОТМЕНА»
        catch { LogError("Необработанное исключение в блоке try"); }
        return "";
    }

    private int _cachedJavaVer = -1;
    private string _cachedJavaPath = "";
    /// <summary>
    /// F: версия Java по пути (по умолчанию — "java" из PATH). При ошибке запуска
    /// возвращает 0 («неизвестно/не запускается»), а не враной 8: иначе лаунчер
    /// врал игроку «у вас Java 8» и FindJavaWithVersion брал битый java.exe.
    /// Результат (включая ошибку) кэшируется вместе с путём — без этого каждый вызов
    /// порождал новый процесс.
    /// </summary>
    private int GetJavaVersion(string javaPath = "java")
    {
        if (_cachedJavaVer != -1 && _cachedJavaPath == javaPath) return _cachedJavaVer;

        try
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = javaPath,
                    Arguments = "-version",
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            string output = process.StandardError.ReadToEnd();
            process.WaitForExit();

            _cachedJavaPath = javaPath;

            // Примеры вывода:
            // "java version "1.8.0_391"" -> Java 8
            // "openjdk version "17.0.1" 2021-10-19" -> Java 17
            
            if (output.Contains("version \"1.8")) return _cachedJavaVer = 8;
            
            var match = System.Text.RegularExpressions.Regex.Match(output, @"version ""(\d+)\.");
            if (match.Success) return _cachedJavaVer = int.Parse(match.Groups[1].Value);

            // Вывод есть, но версия не распознана — не выдумываем 8
            return _cachedJavaVer = 0;
        }
        catch
        {
            // java.exe не запускается/не найден: кэшируем и путь тоже (иначе каждый
            // вызов порождал новый процесс) и возвращаем 0, а не 8
            _cachedJavaPath = javaPath;
            return _cachedJavaVer = 0;
        }
    }

    private async Task EnsureAuthlibInjector(CancellationToken ct = default)
    {
        string path = System.IO.Path.Combine(_path.BasePath, "authlib-injector.jar");

        // Если файл уже есть — всё равно сверяем с доверенным хешем (иначе проверка смысла не имеет)
        if (File.Exists(path) && Services.DownloadVerifier.VerifyExisting("authlib-injector", path))
            return;

        try
        {
            string dir = System.IO.Path.GetDirectoryName(path) ?? "";
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            const string authlibUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

            // Источники берём из trusted_assets.json — каждый проверяется по SHA-256
            var asset = Services.DownloadVerifier.GetAsset("authlib-injector");
            if (asset == null || asset.Sources.Count == 0)
            {
                Services.DownloadVerifier.Log("SECURITY: отказ — нет доверенных источников authlib-injector, загрузка отменена");
                return;
            }

            foreach (var source in asset.Sources)
            {
                ct.ThrowIfCancellationRequested(); // N4: «ОТМЕНА» прерывает перебор источников
                try
                {
                    TxtStatus.Text = Services.Localization.Get("Status_SkinSystemLoading");
                    using var response = await Services.Http.GetAsync(source.Url, userAgent: authlibUa, ct: ct);
                    if (!response.IsSuccessStatusCode) continue;

                    byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length < 100000) continue;

                    // Скачиваем во временный файл и проверяем SHA-256 до установки
                    string tmp = path + ".download";
                    await File.WriteAllBytesAsync(tmp, bytes, ct);
                    if (Services.DownloadVerifier.VerifyPinned("authlib-injector", source.Url, tmp))
                    {
                        if (File.Exists(path)) File.Delete(path);
                        File.Move(tmp, path);
                        return;
                    }
                    // VerifyPinned уже залогировал отказ и удалил файл — пробуем следующий источник
                }
                catch (OperationCanceledException) { throw; } // «ОТМЕНА» не должна превращаться в «источник не прошёл»
                catch (Exception ex)
                {
                    Services.DownloadVerifier.Log($"authlib-injector: ошибка загрузки {source.Url} — {ex.Message}");
                    continue;
                }
            }

            Services.DownloadVerifier.Log("SECURITY: ни один источник authlib-injector не прошёл проверку SHA-256");
            System.Windows.MessageBox.Show(
                Services.Localization.Get("Msg_AuthlibShaFailed"),
                Services.Localization.Get("Msg_SecurityTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(Services.Localization.Format("Msg_AuthlibLoadError", ex.Message));
        }
    }
}

public class UpdateData
{
    public string Version { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Changelog { get; set; } = "";
    /// <summary>SHA-256 установщика (lowercase hex). Пусто = обновление только с подтверждением пользователя.</summary>
    public string Sha256 { get; set; } = "";
}

public class LauncherConfig
{
    public string Nickname { get; set; } = "Player";
    public string SelectedVersion { get; set; } = "";
    public int RAM { get; set; } = 2048;
    public int LauncherBehavior { get; set; } = 0;
    public bool ShowSnapshots { get; set; } = false;
    public bool ShowModded { get; set; } = true;
    public bool ShowOld { get; set; } = false;
    public bool FastLaunch { get; set; } = true;
    public string? SkinPath { get; set; }
    public Dictionary<string, int> ConflictStats { get; set; } = new Dictionary<string, int>();
    public string AuthType { get; set; } = "Offline"; // Offline, Microsoft, ElyBy
    public string? MicrosoftSessionJson { get; set; } // Сохраненная сессия Microsoft
    public string? ElyByToken { get; set; }
    public string? ElyByUsername { get; set; }
    public string? ElyByUuid { get; set; }
    /// <summary>
    /// clientToken сессии Ely.by. Нужен для /auth/validate: валидируем токен при старте
    /// ТОЛЬКО когда он сохранён — у легаси-пользователей его нет, и без понимания
    /// семантики эндпоинта (см. блокировку в плане) логаутить их нельзя.
    /// </summary>
    public string? ElyByClientToken { get; set; }
    /// <summary>C8: пользователь принял лицензионное соглашение Minecraft (EULA).</summary>
    public bool EulaAccepted { get; set; } = false;
    /// <summary>L7: язык интерфейса ("en"/"ru"). Пусто = en (нейтральный .resx).</summary>
    public string Language { get; set; } = "";
}
