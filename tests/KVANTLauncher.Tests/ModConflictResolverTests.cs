using System.IO;
using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>
/// D10.3: конфликты модов вынесены из MainWindow в ModConflictResolver.
/// Ловим регрессии: защита ядер, детерминированный tie-break, точное попадание
/// по ID (не по подстроке) и корректное отключение jar.
/// </summary>
public class ModConflictResolverTests
{
    private static readonly IReadOnlyDictionary<string, int> EmptyStats =
        new Dictionary<string, int>();

    // ===== SelectWorseMod =====

    [Fact]
    public void SelectWorseMod_ImmobileCore_NeverChosen()
    {
        // «sodium» — ядро: при конфликте с ним всегда отключается второй мод
        Assert.Equal("mod-b", ModConflictResolver.SelectWorseMod("sodium", "mod-b", EmptyStats));
        Assert.Equal("mod-a", ModConflictResolver.SelectWorseMod("mod-a", "fabric-api", EmptyStats));
    }

    [Fact]
    public void SelectWorseMod_HigherConflictCountWins_RegardlessOfOrder()
    {
        var stats = new Dictionary<string, int> { ["mod-a"] = 5, ["mod-b"] = 2 };

        Assert.Equal("mod-a", ModConflictResolver.SelectWorseMod("mod-a", "mod-b", stats));
        Assert.Equal("mod-a", ModConflictResolver.SelectWorseMod("mod-b", "mod-a", stats));
    }

    [Fact]
    public void SelectWorseMod_EqualCounts_TieBreakByOrdinal_Symmetric()
    {
        // F: раньше при равных счётчиках брался modA — результат зависел от порядка
        // слов в строке лога. Теперь симметрично: победитель один при любой перестановке.
        var stats = new Dictionary<string, int>();

        Assert.Equal("b", ModConflictResolver.SelectWorseMod("a", "b", stats));
        Assert.Equal("b", ModConflictResolver.SelectWorseMod("b", "a", stats));

        var equal = new Dictionary<string, int> { ["mod-a"] = 3, ["mod-b"] = 3 };
        Assert.Equal(
            ModConflictResolver.SelectWorseMod("mod-a", "mod-b", equal),
            ModConflictResolver.SelectWorseMod("mod-b", "mod-a", equal));
    }

    [Fact]
    public void SelectWorseMod_BothImmobile_FallsThroughToCounts()
    {
        // Оба ядра — недвижимых не щадим в этом правиле: работает статистика
        var stats = new Dictionary<string, int> { ["sodium"] = 1, ["lithium"] = 4 };
        Assert.Equal("lithium", ModConflictResolver.SelectWorseMod("sodium", "lithium", stats));
    }

    // ===== RecordConflict / IsImmovable =====

    [Fact]
    public void RecordConflict_CreatesAndIncrements()
    {
        var stats = new Dictionary<string, int>();

        ModConflictResolver.RecordConflict(stats, "mod-a");
        ModConflictResolver.RecordConflict(stats, "mod-a");
        ModConflictResolver.RecordConflict(stats, "mod-b");

        Assert.Equal(2, stats["mod-a"]);
        Assert.Equal(1, stats["mod-b"]);
    }

    [Fact]
    public void IsImmovable_CaseInsensitive()
    {
        Assert.True(ModConflictResolver.IsImmovable("SODIUM"));
        Assert.True(ModConflictResolver.IsImmovable("Fabric-API"));
        Assert.False(ModConflictResolver.IsImmovable("sodium-extra"));
    }

    // ===== FindModJarById =====

    [Fact]
    public void FindModJarById_ExactMatch_Wins()
    {
        var files = new[] { "mods/sodium-extra.jar", "mods/sodium.jar" };

        Assert.Equal("mods/sodium.jar", ModConflictResolver.FindModJarById(files, "sodium"));
    }

    [Fact]
    public void FindModJarById_VersionedPrefixed_NotConfusedWithSimilarName()
    {
        // «sodium-extra» не должен совпасть с id «sodium» — после дефиса буква, не цифра
        var files = new[] { "mods/sodium-extra.jar", "mods/sodium-0.5.3.jar" };

        Assert.Equal("mods/sodium-0.5.3.jar", ModConflictResolver.FindModJarById(files, "sodium"));
    }

    [Fact]
    public void FindModJarById_SinglePrefixedCandidate_WithoutVersion()
    {
        // «owo-lib-1.10.jar» при id «owo»: единственный префикс-кандидат
        var files = new[] { "mods/owo-lib-1.10.jar" };

        Assert.Equal("mods/owo-lib-1.10.jar", ModConflictResolver.FindModJarById(files, "owo"));
    }

    [Fact]
    public void FindModJarById_AmbiguousWithoutVersion_ReturnsNull()
    {
        // Два кандидата без версии — не гадаем, какой отключать
        var files = new[] { "mods/owo-lib.jar", "mods/owo-fabric.jar" };

        Assert.Null(ModConflictResolver.FindModJarById(files, "owo"));
    }

    [Fact]
    public void FindModJarById_NoMatch_ReturnsNull()
    {
        var files = new[] { "mods/other.jar" };

        Assert.Null(ModConflictResolver.FindModJarById(files, "sodium"));
    }

    // ===== TryDisableModJar (файловая система) =====

    [Fact]
    public void TryDisableModJar_RenamesJarToDisabled()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kvant-test-" + Guid.NewGuid()));
        try
        {
            string jar = Path.Combine(dir.FullName, "sodium-0.5.3.jar");
            File.WriteAllText(jar, "x");

            string? result = ModConflictResolver.TryDisableModJar(dir.FullName, "sodium");

            Assert.Equal("sodium-0.5.3.jar", result);
            Assert.False(File.Exists(jar));
            Assert.True(File.Exists(jar + ".disabled"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void TryDisableModJar_OverwritesExistingDisabledFile()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kvant-test-" + Guid.NewGuid()));
        try
        {
            string jar = Path.Combine(dir.FullName, "sodium.jar");
            File.WriteAllText(jar, "new");
            File.WriteAllText(jar + ".disabled", "old");

            string? result = ModConflictResolver.TryDisableModJar(dir.FullName, "sodium");

            Assert.Equal("sodium.jar", result);
            Assert.Equal("new", File.ReadAllText(jar + ".disabled"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void TryDisableModJar_MissingDirectory_ReturnsNull()
    {
        string missing = Path.Combine(Path.GetTempPath(), "kvant-missing-" + Guid.NewGuid());

        Assert.Null(ModConflictResolver.TryDisableModJar(missing, "sodium"));
    }

    [Fact]
    public void TryDisableModJar_NoMatch_LeavesFilesUntouched()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "kvant-test-" + Guid.NewGuid()));
        try
        {
            string jar = Path.Combine(dir.FullName, "other.jar");
            File.WriteAllText(jar, "x");

            Assert.Null(ModConflictResolver.TryDisableModJar(dir.FullName, "sodium"));
            Assert.True(File.Exists(jar)); // не тот файл не тронут
        }
        finally { dir.Delete(recursive: true); }
    }
}
