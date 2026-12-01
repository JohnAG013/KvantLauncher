using KVANTLauncher.Services;
using Xunit;

namespace KVANTLauncher.Tests;

/// <summary>
/// D10.2: сборка списка версий вынесена из UpdateVersionList в VersionListBuilder.
/// Ловим регрессии фильтров, префиксов, подстановки моджарнов под релизы и дедупликации.
/// </summary>
public class VersionListBuilderTests
{
    private static VersionListFilters Filters(bool snapshots = false, bool modded = true, bool old = false)
        => new(snapshots, modded, old);

    private static ModdedAvailability Avail(
        string[]? fabric = null,
        string[]? neoforge = null,
        string[]? quilt = null,
        string[]? optifine = null)
        => new(
            new HashSet<string>(fabric ?? Array.Empty<string>()),
            new HashSet<string>(neoforge ?? Array.Empty<string>()),
            new HashSet<string>(quilt ?? Array.Empty<string>()),
            new HashSet<string>(optifine ?? Array.Empty<string>()));

    private static List<string> Build(
        VersionEntry[] versions,
        VersionListFilters? filters = null,
        ModdedAvailability? available = null)
        => VersionListBuilder.Build(versions, filters ?? Filters(), available ?? ModdedAvailability.Empty);

    [Fact]
    public void Snapshots_HiddenByDefault_ShownWhenEnabled()
    {
        var versions = new[]
        {
            new VersionEntry("1.20.1", "release"),
            new VersionEntry("24w01a", "snapshot"),
        };

        Assert.Equal(new[] { "1.20.1", "Forge 1.20.1" }, Build(versions));
        Assert.Contains("24w01a", Build(versions, Filters(snapshots: true)));
    }

    [Fact]
    public void OldAlphaOldBeta_HiddenByDefault_ShownWhenEnabled()
    {
        var versions = new[]
        {
            new VersionEntry("1.7.10", "oldalpha"),
            new VersionEntry("b1.7.3", "oldbeta"),
        };

        Assert.Empty(Build(versions));

        var shown = Build(versions, Filters(old: true));
        Assert.Equal(new[] { "1.7.10", "b1.7.3" }, shown);
    }

    [Fact]
    public void ModdedVersions_HiddenWhenModdedDisabled_NoInsertsUnderRelease()
    {
        var versions = new[]
        {
            new VersionEntry("fabric-1.20.1", "release"), // моджарн в имени
            new VersionEntry("1.20.1", "release"),        // чистый релиз
        };

        // Галочки «моджарны» нет: и моджарн-версия, и подстановки под релизом скрыты
        Assert.Equal(new[] { "1.20.1" }, Build(versions, Filters(modded: false)));

        // Галочка есть: моджарн-версия показана (с префиксом), подстановки идут после релиза
        var shown = Build(versions, available: Avail(fabric: new[] { "1.20.1" }));
        Assert.Equal(
            new[] { "Fabric fabric-1.20.1", "1.20.1", "Forge 1.20.1", "Fabric 1.20.1" },
            shown);
    }

    [Fact]
    public void NeoforgeName_PrefixCheckedBeforeForge()
    {
        // «neoforge» содержит «forge» — проверка должна идти раньше, иначе префикс будет неверным
        var result = Build(new[] { new VersionEntry("neoforge-1.20.2", "release") });

        Assert.Equal("NeoForge neoforge-1.20.2", result[0]);
    }

    [Fact]
    public void CleanRelease_GetsOnlyAvailableModdedInserts_InOriginalOrder()
    {
        var versions = new[] { new VersionEntry("1.20.1", "release") };
        var available = Avail(
            fabric: new[] { "1.20.1" },
            neoforge: new[] { "1.20.1" },
            quilt: null,             // в Quilt Meta нет — не вставляем
            optifine: new[] { "1.20.1" });

        // Порядок как в оригинале: Forge, NeoForge, Fabric, Quilt, OptiFine
        Assert.Equal(
            new[] { "1.20.1", "Forge 1.20.1", "NeoForge 1.20.1", "Fabric 1.20.1", "OptiFine 1.20.1" },
            Build(versions, available: available));
    }

    [Fact]
    public void ForgeInserted_EvenWithoutAvailabilityLists()
    {
        // В оригинале Forge не проверяется по Maven — вставляется всегда
        var result = Build(new[] { new VersionEntry("1.20.1", "release") });

        Assert.Equal(new[] { "1.20.1", "Forge 1.20.1" }, result);
    }

    [Fact]
    public void Snapshot_NeverGetsModdedInserts_EvenWhenShown()
    {
        var result = Build(
            new[] { new VersionEntry("24w01a", "snapshot") },
            Filters(snapshots: true));

        Assert.Equal(new[] { "24w01a" }, result);
    }

    [Fact]
    public void Duplicates_DeduplicatedPreservingOrder()
    {
        var versions = new[]
        {
            new VersionEntry("1.20.1", "release"),
            new VersionEntry("1.20.1", "release"),
        };

        Assert.Equal(new[] { "1.20.1", "Forge 1.20.1" }, Build(versions));
    }

    [Fact]
    public void EmptyOrNullName_Skipped()
    {
        var result = Build(new[]
        {
            new VersionEntry("", "release"),
            new VersionEntry("1.19.4", "release"),
        });

        Assert.Equal(new[] { "1.19.4", "Forge 1.19.4" }, result);
    }

    [Fact]
    public void ModdedRelease_DoesNotGetInsertsUnderItself()
    {
        // Релиз с моджарн-маркером в имени: под ним ничего не вставляется
        var result = Build(
            new[] { new VersionEntry("forge-1.20.1", "release") },
            available: Avail(fabric: new[] { "forge-1.20.1" }));

        Assert.Equal(new[] { "Forge forge-1.20.1" }, result);
    }
}
