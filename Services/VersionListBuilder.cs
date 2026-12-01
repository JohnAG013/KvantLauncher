using System;
using System.Collections.Generic;

namespace KVANTLauncher.Services;

/// <summary>Одна версия для списка: имя (например "1.20.1" или "fabric-1.20.1") и тип (release/snapshot/oldalpha/oldbeta).</summary>
public sealed record VersionEntry(string Name, string Type);

/// <summary>Фильтры списка версий — галочки в настройках лаунчера.</summary>
public sealed record VersionListFilters(bool ShowSnapshots, bool ShowModded, bool ShowOld);

/// <summary>
/// Какие моджарны реально доступны для версии игры: Fabric/NeoForge — Maven,
/// Quilt — Quilt Meta, OptiFine — BMCLAPI (списки собирает FetchModListsAsync).
/// </summary>
public sealed record ModdedAvailability(
    IReadOnlySet<string> Fabric,
    IReadOnlySet<string> NeoForge,
    IReadOnlySet<string> Quilt,
    IReadOnlySet<string> OptiFine)
{
    public static ModdedAvailability Empty { get; } = new(
        new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>());
}

/// <summary>
/// Чистая логика сборки списка версий (бывшая UpdateVersionList из MainWindow):
/// фильтрация по типу, префиксы Forge/Fabric/…, подстановка моджарнов под чистые
/// релизы и дедупликация. Без UI и без CmlLib — отсюда её можно тестировать.
/// </summary>
public static class VersionListBuilder
{
    /// <summary>Моджарн-маркеры в имени версии (neoforge покрывается маркером forge — содержит его).</summary>
    public static bool IsModdedName(string name) =>
        name.Contains("forge", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("fabric", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("quilt", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("optifine", StringComparison.OrdinalIgnoreCase);

    /// <summary>Отображаемое имя: префикс по типу моджарна (C3: без эмодзи — текст единообразен).</summary>
    public static string ToDisplayName(string name)
    {
        if (name.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) return "NeoForge " + name;
        if (name.Contains("forge", StringComparison.OrdinalIgnoreCase)) return "Forge " + name;
        if (name.Contains("fabric", StringComparison.OrdinalIgnoreCase)) return "Fabric " + name;
        if (name.Contains("quilt", StringComparison.OrdinalIgnoreCase)) return "Quilt " + name;
        if (name.Contains("optifine", StringComparison.OrdinalIgnoreCase)) return "OptiFine " + name;
        return name;
    }

    /// <summary>Собирает упорядоченный список отображаемых имён версий для комбобокса.</summary>
    public static List<string> Build(
        IEnumerable<VersionEntry> versions,
        VersionListFilters filters,
        ModdedAvailability available)
    {
        var orderedItems = new List<string>();
        // Как в оригинале: регистронезависимо, чтобы «Forge 1.20.1» и «forge 1.20.1» не дублировались
        var alreadyModded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var v in versions)
        {
            string name = v.Name;
            string type = v.Type;
            if (string.IsNullOrEmpty(name)) continue;

            // Фильтрация по типу
            if (type.Equals("snapshot", StringComparison.OrdinalIgnoreCase) && !filters.ShowSnapshots) continue;
            if ((type.Equals("oldalpha", StringComparison.OrdinalIgnoreCase) ||
                 type.Equals("oldbeta", StringComparison.OrdinalIgnoreCase)) && !filters.ShowOld) continue;

            bool isModded = IsModdedName(name);
            if (isModded && !filters.ShowModded) continue;

            string displayName = ToDisplayName(name);
            if (isModded) alreadyModded.Add(name);
            orderedItems.Add(displayName);

            // Чистый Release — сразу вставляем моджарны под ним
            if (filters.ShowModded && type.Equals("release", StringComparison.OrdinalIgnoreCase) && !isModded)
            {
                // Forge — без проверки доступности (как и раньше), остальные — только если реально существуют
                if (!alreadyModded.Contains("forge " + name))
                    orderedItems.Add("Forge " + name);

                if (available.NeoForge.Contains(name) && !alreadyModded.Contains("neoforge " + name))
                    orderedItems.Add("NeoForge " + name);

                if (available.Fabric.Contains(name) && !alreadyModded.Contains("fabric " + name))
                    orderedItems.Add("Fabric " + name);

                if (available.Quilt.Contains(name) && !alreadyModded.Contains("quilt " + name))
                    orderedItems.Add("Quilt " + name);

                if (available.OptiFine.Contains(name))
                    orderedItems.Add("OptiFine " + name);
            }
        }

        // Дедупликация при добавлении в комбобокс (как Items.Contains) — порядок сохраняем
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(orderedItems.Count);
        foreach (var s in orderedItems)
            if (seen.Add(s))
                result.Add(s);

        return result;
    }
}
