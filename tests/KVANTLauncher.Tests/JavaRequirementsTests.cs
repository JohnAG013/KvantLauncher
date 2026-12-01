using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>D3: минимальная версия Java под версию Minecraft.</summary>
public class JavaRequirementsTests
{
    [Theory]
    [InlineData("", 8)]
    [InlineData("1.8.9", 8)]
    [InlineData("1.12.2", 8)]
    [InlineData("1.16.5", 8)]
    [InlineData("1.17.1", 16)]
    [InlineData("1.18.2", 17)]
    [InlineData("1.19.4", 17)]
    [InlineData("1.20.1", 17)]
    [InlineData("1.20.4", 17)]
    [InlineData("1.20.5", 21)]
    [InlineData("1.20.6", 21)]
    [InlineData("1.21", 21)]
    [InlineData("1.21.3", 21)]
    public void GetRequiredJavaVersion_Po_Versii_Minecraft(string mcVersion, int expected)
    {
        Assert.Equal(expected, JavaRequirements.GetRequiredJavaVersion(mcVersion));
    }

    [Fact]
    public void GetRequiredJavaVersion_Pustaya_Stroka_Java8()
    {
        Assert.Equal(8, JavaRequirements.GetRequiredJavaVersion(""));
    }
}
