using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>D3: распознавание проблем в логе игры (latest.log).</summary>
public class LogAnalyzerTests
{
    [Fact]
    public void MatchConflict_Mixin_Conflicts()
    {
        var c = LogAnalyzer.MatchConflict(
            "[main/WARN]: mixin sodium.mixins.json from mod sodium conflicts with mod indium");
        Assert.NotNull(c);
        Assert.Equal("sodium", c.Value.ModA);
        Assert.Equal("indium", c.Value.ModB);
    }

    [Fact]
    public void MatchConflict_Mod_Incompatible()
    {
        var c = LogAnalyzer.MatchConflict(
            "Mod 'create' 1.0 is incompatible with mod 'create-stuff-additions'!");
        Assert.NotNull(c);
        Assert.Equal("create", c.Value.ModA);
        Assert.Equal("create-stuff-additions", c.Value.ModB);
    }

    [Fact]
    public void MatchConflict_Obychnaya_Stroka_Null()
    {
        Assert.Null(LogAnalyzer.MatchConflict("[main/INFO]: Loading Minecraft 1.20.1"));
    }

    [Fact]
    public void MatchDuplicate_Dostal_Id()
    {
        Assert.Equal("create", LogAnalyzer.MatchDuplicate("Duplicate mod ID found: 'create'"));
        Assert.Null(LogAnalyzer.MatchDuplicate("никакого дубликата"));
    }

    [Fact]
    public void MatchBrokenMod_Id_Raspoznan()
    {
        // Регрессия к багу оригинала: «mod instance» из guard-фразы больше
        // не перехватывает ID — ModID: имеет приоритет.
        Assert.Equal("optifine",
            LogAnalyzer.MatchBrokenMod("Failed to create mod instance ModID: optifine"));
        Assert.Equal("create",
            LogAnalyzer.MatchBrokenMod("Error during mod identification ModID: create"));
    }

    [Fact]
    public void MatchBrokenMod_Case_Proshel_No_Id__Stroka_Vse_Ravno_Vzita()
    {
        // ID не распознан (слова guard-фразы — не ID) — возвращаем "" (не null):
        // координатор обязан пропустить строку, как это делал оригинальный continue.
        string? r = LogAnalyzer.MatchBrokenMod("Failed to create mod instance");
        Assert.NotNull(r);
        Assert.Equal("", r);

        Assert.Equal("", LogAnalyzer.MatchBrokenMod("Error during mod identification"));
    }

    [Fact]
    public void MatchBrokenMod_Bez_Guard_Slova_Null()
    {
        Assert.Null(LogAnalyzer.MatchBrokenMod("Mod 'x' loaded"));
        Assert.Null(LogAnalyzer.MatchBrokenMod("просто строка"));
    }

    [Fact]
    public void RequiresFabricApi_Zavisimost_Iz_Fabric()
    {
        Assert.True(LogAnalyzer.RequiresFabricApi(
            "mod 'rei' requires version 7.0.0 or later of fabric, which is missing!"));
        Assert.False(LogAnalyzer.RequiresFabricApi("requires version 1.0 of forge,"));
    }

    [Fact]
    public void MatchMissingDependencies_Dva_Patterna()
    {
        var deps1 = LogAnalyzer.MatchMissingDependencies(
            "Mod 'rei' requires version 7.0.0 or later of fabric-api");
        Assert.Single(deps1);
        Assert.Equal("fabric-api", deps1[0].ModId);
        Assert.Equal("7.0.0", deps1[0].Version);

        var deps2 = LogAnalyzer.MatchMissingDependencies(
            "mod 'rei' requires cloth-config (11.1.0), which is missing!");
        Assert.Single(deps2);
        Assert.Equal("cloth-config", deps2[0].ModId);
        Assert.Equal("11.1.0", deps2[0].Version);

        Assert.Empty(LogAnalyzer.MatchMissingDependencies("обычная строка лога"));
    }

    [Fact]
    public void Java_I_Pamyat()
    {
        Assert.True(LogAnalyzer.IsUnsupportedClassVersion(
            "java.lang.UnsupportedClassVersionError: com/example/Main class file version 61.0"));
        Assert.True(LogAnalyzer.IsOutOfMemory("java.lang.OutOfMemoryError: Java heap space"));
        Assert.False(LogAnalyzer.IsOutOfMemory("просто INFO"));
        Assert.False(LogAnalyzer.IsUnsupportedClassVersion("просто INFO"));
    }
}
