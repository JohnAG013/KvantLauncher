using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace KVANTLauncher;

/// <summary>
/// Глобальный перехват необработанных ошибок.
/// Раньше был только AppDomain.UnhandledException с MessageBox и БЕЗ записи в лог —
/// UI-ошибки и ошибки фоновых задач падали молча. Теперь всё пишется в
/// %LOCALAPPDATA%\KVANTLauncher\logs\launcher_errors.log.
/// </summary>
public partial class App : System.Windows.Application
{
    private int _errorCount;
    private DateTime _errorWindowStart = DateTime.MinValue;

    // --- Single instance (N1): двойной клик по ярлыку не должен плодить экземпляры ---
    private const string InstanceMutexName = "KVANT_Launcher_SingleInstance";
    private const string ActivateSignalName = "KVANT_Launcher_Activate";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, InstanceMutexName, out bool firstInstance);
        if (!firstInstance)
        {
            // Второй экземпляр: будим первый (он поднимет окно) и выходим.
            // Иначе — гонка за launcher_config.json, два окна, два вызова самообновления.
            try { EventWaitHandle.OpenExisting(ActivateSignalName).Set(); }
            catch { /* первого экземпляра уже нет — просто выходим */ }
            Shutdown();
            return;
        }

        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSignalName);
        _ = Task.Run(() =>
        {
            while (true)
            {
                try { _activateSignal.WaitOne(); }
                catch { break; }
                try
                {
                    Dispatcher.Invoke(() =>
                    {
                        foreach (Window w in Windows)
                        {
                            if (!w.IsVisible) continue;
                            w.WindowState = WindowState.Normal;
                            w.Activate();
                            w.Topmost = true;   // без этого Windows может не отдать фокус
                            w.Topmost = false;
                        }
                    });
                }
                catch { /* окно могло закрыться в этот момент */ }
            }
        });

        // L7: язык интерфейса — ДО создания окон (MainWindow через StartupUri грузится
        // в base.OnStartup). Настройка применяется без перезапуска из UI (SetLanguage).
        try { Services.Localization.SetLanguage(Services.ConfigStore.Load()?.Language); }
        catch { Services.Localization.SetLanguage(""); /* фоллбэк на en в SetLanguage */ }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _instanceMutex?.ReleaseMutex(); } catch { /* не владели мьютексом */ }
        _instanceMutex?.Dispose();
        _activateSignal?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Report(Services.Localization.Get("App_ErrorUi"), e.Exception);
        e.Handled = true; // не даём приложению умереть молча
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Report(Services.Localization.Get("App_ErrorCritical"),
               e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? Services.Localization.Get("App_ErrorUnknown")));
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Report(Services.Localization.Get("App_ErrorBackground"), e.Exception);
        e.SetObserved();
    }

    private void Report(string title, Exception ex)
    {
        Services.LauncherLog.Error(title, ex);

        // Защита от шторма диалогов: больше 3 ошибок за минуту — молча пишем в лог
        DateTime now = DateTime.Now;
        if (now - _errorWindowStart > TimeSpan.FromSeconds(60)) _errorCount = 0;
        _errorWindowStart = now;
        if (++_errorCount > 3) return;

        try
        {
            System.Windows.MessageBox.Show(
                Services.Localization.Format("App_ErrorReport", title, ex.Message, Services.LauncherLog.LogFilePath),
                Services.Localization.Get("App_ErrorTitle"),
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }
        catch { /* даже MessageBox не должен ронять приложение */ }
    }
}
