using CmlLib.Core.Auth;
using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>
/// D10.4: SettingsService собирает конфиг из снимка UI. Главное правило —
/// секреты попадают в конфиг ТОЛЬКО для активного способа входа (баг A1:
/// Microsoft-токен уезжал в ElyByToken, и после рестарта аккаунт «терялся»).
/// </summary>
public class SettingsServiceTests
{
    private static SettingsSnapshot Snapshot(string authType, bool withSession = true)
    {
        var s = new SettingsSnapshot
        {
            Nickname = "Steve",
            SelectedVersion = "1.20.1",
            Ram = 4096,
            LauncherBehavior = 2,
            ShowSnapshots = true,
            ShowModded = false,
            ShowOld = true,
            FastLaunch = false,
            SkinPath = @"C:\skins\steve.png",
            ConflictStats = new Dictionary<string, int> { ["mod-a"] = 3 },
            AuthType = authType,
            ElyClientToken = "client-token-1",
            EulaAccepted = true,
            Language = "ru"
        };
        if (withSession)
            s.Session = new MSession("Steve", "secret-token", "uuid-123");
        return s;
    }

    [Fact]
    public void BuildConfig_Offline_WritesNoSecrets_EvenWithSession()
    {
        var config = SettingsService.BuildConfig(Snapshot("Offline"));

        Assert.Null(config.ElyByToken);
        Assert.Null(config.ElyByUsername);
        Assert.Null(config.ElyByUuid);
        Assert.Null(config.ElyByClientToken);
        Assert.Null(config.MicrosoftSessionJson);
    }

    [Fact]
    public void BuildConfig_ElyBy_WritesOnlyElySecrets()
    {
        var config = SettingsService.BuildConfig(Snapshot("ElyBy"));

        Assert.Equal("secret-token", config.ElyByToken);
        Assert.Equal("Steve", config.ElyByUsername);
        Assert.Equal("uuid-123", config.ElyByUuid);
        Assert.Equal("client-token-1", config.ElyByClientToken);
        Assert.Null(config.MicrosoftSessionJson);
    }

    [Fact]
    public void BuildConfig_Microsoft_WritesOnlyMicrosoftSession()
    {
        var config = SettingsService.BuildConfig(Snapshot("Microsoft"));

        Assert.NotNull(config.MicrosoftSessionJson);
        Assert.Contains("secret-token", config.MicrosoftSessionJson); // токен реально внутри JSON
        Assert.Null(config.ElyByToken);
        Assert.Null(config.ElyByUsername);
        Assert.Null(config.ElyByUuid);
        Assert.Null(config.ElyByClientToken);
    }

    [Fact]
    public void BuildConfig_MicrosoftWithoutSession_NoJson()
    {
        var config = SettingsService.BuildConfig(Snapshot("Microsoft", withSession: false));

        Assert.Null(config.MicrosoftSessionJson);
    }

    [Fact]
    public void BuildConfig_ElyByClientToken_SurvivesWithoutSession()
    {
        // Как и раньше: clientToken пишется по AuthType, даже если сессии ещё нет
        var config = SettingsService.BuildConfig(
            Snapshot("ElyBy", withSession: false));

        Assert.Equal("client-token-1", config.ElyByClientToken);
        Assert.Null(config.ElyByToken);
    }

    [Fact]
    public void BuildConfig_MapsAllPlainFields()
    {
        var config = SettingsService.BuildConfig(Snapshot("Offline"));

        Assert.Equal("Steve", config.Nickname);
        Assert.Equal("1.20.1", config.SelectedVersion);
        Assert.Equal(4096, config.RAM);
        Assert.Equal(2, config.LauncherBehavior);
        Assert.True(config.ShowSnapshots);
        Assert.False(config.ShowModded);
        Assert.True(config.ShowOld);
        Assert.False(config.FastLaunch);
        Assert.Equal(@"C:\skins\steve.png", config.SkinPath);
        Assert.Equal(3, config.ConflictStats["mod-a"]);
        Assert.Equal("Offline", config.AuthType);
        Assert.True(config.EulaAccepted);
        Assert.Equal("ru", config.Language);
    }
}
