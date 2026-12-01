using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>D3: разбор и сравнение версий (в т.ч. логика обновлений лаунчера).</summary>
public class SemVerTests
{
    [Theory]
    [InlineData("1.2.0 Alpha", 1, 2, 0, 0, "alpha")]
    [InlineData("v1.2.0-alpha", 1, 2, 0, 0, "alpha")]
    [InlineData("1.2.0", 1, 2, 0, 0, "")]
    [InlineData("1.2", 1, 2, 0, 0, "")]
    [InlineData("1.2.0.3", 1, 2, 0, 3, "")]
    [InlineData("v2.0.0-rc.1", 2, 0, 0, 0, "rc.1")]
    [InlineData("  1.10.5  ", 1, 10, 5, 0, "")]
    [InlineData("", 0, 0, 0, 0, "")]
    [InlineData("not-a-version", 0, 0, 0, 0, "not-a-version")]
    public void Parse_Razbiraet_Formati(string input, int major, int minor, int patch, int rev, string tag)
    {
        var v = SemVer.Parse(input);
        Assert.Equal(major, v.Major);
        Assert.Equal(minor, v.Minor);
        Assert.Equal(patch, v.Patch);
        Assert.Equal(rev, v.Rev);
        Assert.Equal(tag, v.Tag);
    }

    [Fact]
    public void Parse_Null_Kak_Pustaya_Strokea()
    {
        var v = SemVer.Parse(null);
        Assert.Equal((0, 0, 0, 0, ""), (v.Major, v.Minor, v.Patch, v.Rev, v.Tag));
    }

    [Theory]
    // Равные версии (в любых форматах записи) — обновления нет
    [InlineData("1.2.0 Alpha", "1.2.0 Alpha", false)]
    [InlineData("1.2.0-alpha", "1.2.0 Alpha", false)]
    [InlineData("1.2.0", "1.2.0", false)]
    // Числа: больше — новее
    [InlineData("1.3.0", "1.2.0 Alpha", true)]
    [InlineData("1.2.1", "1.2.0", true)]
    [InlineData("2.0.0", "1.9.9", true)]
    [InlineData("1.2.0", "1.2.1", false)]
    [InlineData("1.10.0", "1.9.9", true)]
    // Стабильный релиз новее пре-релиза с теми же числами
    [InlineData("1.2.0", "1.2.0 Alpha", true)]
    [InlineData("1.2.0 Alpha", "1.2.0", false)]
    // Пре-релизы по порядку тега (ordinal)
    [InlineData("1.2.0-beta", "1.2.0-alpha", true)]
    [InlineData("1.2.0-alpha", "1.2.0-beta", false)]
    // Обновление НЕ предлагается на старую версию (раньше давало цикл)
    [InlineData("1.1.0", "1.2.0 Alpha", false)]
    public void IsNewer_Sravnenie_Versiy(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, SemVer.IsNewer(candidate, current));
    }

    [Fact]
    public void IsNewer_Realnaya_Situaciya_IZhivogo_Koda()
    {
        // Кейс из CheckForUpdates: CurrentVersion = "1.2.0 Alpha"
        Assert.True(SemVer.IsNewer("1.2.1 Alpha", "1.2.0 Alpha"));
        Assert.False(SemVer.IsNewer("1.2.0 Alpha", "1.2.0 Alpha"));
        Assert.True(SemVer.IsNewer("1.2.0", "1.2.0 Alpha"));
    }
}
