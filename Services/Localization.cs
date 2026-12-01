using System;
using System.ComponentModel;
using System.Globalization;
using System.Resources;

namespace KVANTLauncher.Services;

/// <summary>
/// L7 (локализация ru/en): единая точка доступа к строкам интерфейса.
///
/// Как устроено:
/// - нейтральный .resx (Resources/Strings.resx) = English; русский — satellite
///   (Resources/Strings.ru.resx). Без настройки язык = en, как в нейтральном файле.
/// - для XAML: индексатор + INotifyPropertyChanged — биндинг
///   {Binding [Ключ], Source={x:Static loc:Localization.Instance}} обновляется живьём
///   при смене языка (поднимаем "Item[]").
/// - для code-behind: статические Get/Format (MessageBox, TxtStatus и т.п.).
///
/// Смена языка: <see cref="SetLanguage"/> — меняет культуру UI-потока и потоков,
/// создаваемых после (DefaultThreadCurrentUICulture), и рассылает обновление биндингам.
/// </summary>
public sealed class Localization : INotifyPropertyChanged
{
    public static Localization Instance { get; } = new();

    private static readonly ResourceManager ResourceManager =
        new("KVANTLauncher.Resources.Strings", typeof(Localization).Assembly);

    private Localization() { }

    /// <summary>Строка для биндинга в XAML: {Binding [Ключ], Source=…}.</summary>
    public string this[string key] => Get(key);

    /// <summary>
    /// Строка по ключу. Нет ключа/ошибка чтения — возвращаем сам ключ (видно в UI,
    /// но приложение не падает) и пишем в лог.
    /// </summary>
    public static string Get(string key)
    {
        try
        {
            string? value = ResourceManager.GetString(key, CultureInfo.CurrentUICulture);
            if (value != null) return value;

            LauncherLog.Warn($"LOC: нет ключа \"{key}\" (культура {CultureInfo.CurrentUICulture.Name})");
            return key;
        }
        catch (Exception ex)
        {
            LauncherLog.Error($"LOC: не удалось прочитать ключ \"{key}\"", ex);
            return key;
        }
    }

    /// <summary>Форматированная строка: Format("Key", arg0, arg1) — {0}, {1} в .resx.</summary>
    public static string Format(string key, params object[] args)
        => string.Format(CultureInfo.CurrentUICulture, Get(key), args);

    /// <summary>Код текущего языка ("en"/"ru") — для сохранения в конфиг.</summary>
    public static string CurrentLanguage => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

    /// <summary>
    /// Переключает язык БЕЗ перезапуска: культура меняется на текущих потоках,
    /// биндинги XAML обновляются через событие "Item[]".
    /// Невалидный код — тихо откатываемся на en.
    /// </summary>
    public static void SetLanguage(string? iso2)
    {
        CultureInfo culture;
        try
        {
            culture = new CultureInfo(string.IsNullOrWhiteSpace(iso2) ? "en" : iso2);
        }
        catch (CultureNotFoundException)
        {
            culture = new CultureInfo("en");
        }

        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.CurrentCulture = culture;

        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs("Item[]"));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
