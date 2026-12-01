using CmlLib.Core.Auth;
using Newtonsoft.Json;

namespace KVANTLauncher.Services;

/// <summary>
/// Снимок настроек, собираемый из UI: плоские данные без ссылок на контролы.
/// Превращается в <see cref="LauncherConfig"/> и уходит в <see cref="ConfigStore"/>.
/// </summary>
public sealed class SettingsSnapshot
{
    public string Nickname { get; set; } = "Player";
    public string SelectedVersion { get; set; } = "";
    public int Ram { get; set; }
    public int LauncherBehavior { get; set; }
    public bool ShowSnapshots { get; set; }
    public bool ShowModded { get; set; } = true;
    public bool ShowOld { get; set; }
    public bool FastLaunch { get; set; } = true;
    public string? SkinPath { get; set; }
    public Dictionary<string, int> ConflictStats { get; set; } = new();
    /// <summary>Offline / Microsoft / ElyBy.</summary>
    public string AuthType { get; set; } = "Offline";
    /// <summary>Текущая сессия (для Ely.by/Microsoft) — из неё берутся секреты при сохранении.</summary>
    public MSession? Session { get; set; }
    public string? ElyClientToken { get; set; }
    public bool EulaAccepted { get; set; }
    /// <summary>"en"/"ru" — см. Localization.CurrentLanguage.</summary>
    public string Language { get; set; } = "";
}

/// <summary>
/// D10.4: маппинг UI↔конфиг поверх <see cref="ConfigStore"/>. Главное правило здесь —
/// секреты пишутся ТОЛЬКО для активного способа входа: раньше без разбора в конфиг
/// уезжал токен текущей сессии (Microsoft-токен прятался в ElyByToken — баг A1).
/// Загрузка (конфиг → контролы) остаётся в LoadSettings: там только присваивания в UI,
/// а восстановление сессий уходит в AuthService (D10.6).
/// </summary>
public static class SettingsService
{
    /// <summary>Собирает конфиг из снимка: все поля — 1 в 1, секреты — по правилу выше.</summary>
    public static LauncherConfig BuildConfig(SettingsSnapshot s) => new()
    {
        Nickname = s.Nickname,
        SelectedVersion = s.SelectedVersion,
        RAM = s.Ram,
        LauncherBehavior = s.LauncherBehavior,
        ShowSnapshots = s.ShowSnapshots,
        ShowModded = s.ShowModded,
        ShowOld = s.ShowOld,
        FastLaunch = s.FastLaunch,
        SkinPath = s.SkinPath,
        ConflictStats = s.ConflictStats,
        AuthType = s.AuthType,
        ElyByToken = s.AuthType == "ElyBy" ? s.Session?.AccessToken : null,
        ElyByUsername = s.AuthType == "ElyBy" ? s.Session?.Username : null,
        ElyByUuid = s.AuthType == "ElyBy" ? s.Session?.UUID : null,
        ElyByClientToken = s.AuthType == "ElyBy" ? s.ElyClientToken : null,
        MicrosoftSessionJson = s.AuthType == "Microsoft" && s.Session != null
            ? JsonConvert.SerializeObject(s.Session)
            : null,
        EulaAccepted = s.EulaAccepted,
        Language = s.Language
    };

    /// <summary>
    /// Сохраняет снимок: абсолютный путь + DPAPI для токенов (см. ConfigStore).
    /// false = ошибка, её текст — в error (его показывает вызывающий код).
    /// </summary>
    public static bool Save(SettingsSnapshot s, out string? error)
        => ConfigStore.Save(BuildConfig(s), out error);
}
