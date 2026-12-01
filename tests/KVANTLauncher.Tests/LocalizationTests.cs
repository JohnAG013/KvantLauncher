using System.Globalization;
using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>
/// L7: строки интерфейса живут в Resources/Strings.resx (нейтральный = en)
/// и Resources/Strings.ru.resx (satellite). Здесь ловим типичные поломки:
/// потерянный ключ, рассинхрон плейсхолдеров, нерабочее переключение языка.
/// </summary>
public class LocalizationTests
{
    private static readonly string[] PilotKeys =
    {
        "ElyLogin_Title", "ElyLogin_Authorization", "ElyLogin_Subtitle",
        "ElyLogin_EmailLabel", "ElyLogin_PasswordLabel", "ElyLogin_LoginButton",
        "ElyLogin_CancelButton", "ElyLogin_Loading", "ElyLogin_FillAllFields",
        "ElyLogin_BadResponse", "ElyLogin_WrongPassword",
        "ElyLogin_UnexpectedContent", "ElyLogin_ErrorPrefix", "ElyLogin_NetworkError",
    };

    [Fact]
    public void AllPilotKeys_Exist_InBothLanguages()
    {
        var en = CultureInfo.GetCultureInfo("en");
        var ru = CultureInfo.GetCultureInfo("ru");

        foreach (var key in PilotKeys)
        {
            // Get() при отсутствии ключа возвращает сам ключ — ровно это и ловим
            Assert.NotEqual(key, WithCulture(en, () => Localization.Get(key)));
            Assert.NotEqual(key, WithCulture(ru, () => Localization.Get(key)));
        }
    }

    [Fact]
    public void SetLanguage_Ru_ThenEn_RestoresStrings()
    {
        string? original = CultureInfo.CurrentUICulture.Name;
        try
        {
            Localization.SetLanguage("ru");
            Assert.Equal("Вход Ely.by", Localization.Get("ElyLogin_Title"));

            Localization.SetLanguage("en");
            Assert.Equal("Ely.by Sign In", Localization.Get("ElyLogin_Title"));
        }
        finally
        {
            Localization.SetLanguage(original);
        }
    }

    [Fact]
    public void SetLanguage_UnknownCode_FallsBackToEn()
    {
        string? original = CultureInfo.CurrentUICulture.Name;
        try
        {
            Localization.SetLanguage("xx-not-a-culture");
            Assert.Equal("Ely.by Sign In", Localization.Get("ElyLogin_Title"));
        }
        finally
        {
            Localization.SetLanguage(original);
        }
    }

    [Fact]
    public void Format_UsesCulture_And_Placeholders()
    {
        string? original = CultureInfo.CurrentUICulture.Name;
        try
        {
            Localization.SetLanguage("ru");
            string text = Localization.Format("ElyLogin_UnexpectedContent", 503);
            Assert.Contains("503", text);
            Assert.DoesNotContain("{0}", text);

            Localization.SetLanguage("en");
            text = Localization.Format("ElyLogin_ErrorPrefix", "boom");
            Assert.Equal("Error: boom", text);
        }
        finally
        {
            Localization.SetLanguage(original);
        }
    }

    [Fact]
    public void MissingKey_ReturnsKeyItself()
    {
        string? original = CultureInfo.CurrentUICulture.Name;
        try
        {
            Localization.SetLanguage("en");
            Assert.Equal("No_Such_Key_At_All", Localization.Get("No_Such_Key_At_All"));
        }
        finally
        {
            Localization.SetLanguage(original);
        }
    }

    private static string WithCulture(CultureInfo culture, Func<string> action)
    {
        string? original = CultureInfo.CurrentUICulture.Name;
        try
        {
            Localization.SetLanguage(culture.TwoLetterISOLanguageName);
            return action();
        }
        finally
        {
            Localization.SetLanguage(original);
        }
    }
}
