using System.Text.RegularExpressions;

namespace KVANTLauncher.Services;

/// <summary>
/// Распознавание проблем в строках лога игры (latest.log).
/// Вынесено из MainWindow (D3): чистые функции без записи файлов, MessageBox и
/// диспетчера — их покрывают тесты. Побочные эффекты (автофикс модов) остаются
/// в координаторе GetLogAnalysis.
/// </summary>
public static class LogAnalyzer
{
    /// <summary>Конфликт двух модов: кто с кем несовместим.</summary>
    public readonly record struct Conflict(string ModA, string ModB);

    private static readonly Regex ConflictRegex = new(
        @"mixin .* from mod ([^ ]+) conflicts with mod ([^ ]+)|Mod '([^']+)' .* is incompatible with mod '([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DuplicateRegex = new(
        @"Duplicate mod ID found: '([^']+)'",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrokenModIdExplicitRegex = new(
        @"ModID:\s*([^ ,;]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BrokenModLooseRegex = new(
        @"mod ([^ ]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Слова самой guard-фразы — модами не считаются (D3: тесты поймали баг
    /// оригинала: «mod instance» из «Failed to create mod instance» брался за ID мода).</summary>
    private static readonly string[] BrokenModGuardWords = { "instance", "identification" };

    private static readonly Regex DependencyRegex = new(
        @"requires (?:version )?([^ ]+) or later of ([^, ]+)|requires ([^ ]+) \(([^)]+)\), which is missing!",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Конфликт модов (Mixin или «is incompatible»), либо null.</summary>
    public static Conflict? MatchConflict(string line)
    {
        var m = ConflictRegex.Match(line);
        if (!m.Success) return null;

        string modA = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Value;
        string modB = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Value;
        return new Conflict(modA.Trim('\'', '\"'), modB.Trim('\'', '\"'));
    }

    /// <summary>ID дубликата мода, либо null.</summary>
    public static string? MatchDuplicate(string line)
    {
        var m = DuplicateRegex.Match(line);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// ID мода, упавшего при создании инстанса/идентификации.
    /// null — строка вообще не про этот случай; "" — случай прошёл, но ID не
    /// распознан (координатор всё равно пропускает строку, как и раньше).
    /// Сначала ищем явный ModID: (Forge), затем «mod X», пропуская слова самой
    /// guard-фразы — иначе за ID берётся «instance» и автофикс ничего не чинит.
    /// </summary>
    public static string? MatchBrokenMod(string line)
    {
        if (!line.Contains("Failed to create mod instance") &&
            !line.Contains("Error during mod identification"))
            return null;

        var explicitId = BrokenModIdExplicitRegex.Match(line);
        if (explicitId.Success) return explicitId.Groups[1].Value;

        foreach (Match m in BrokenModLooseRegex.Matches(line))
        {
            string id = m.Groups[1].Value;
            if (Array.IndexOf(BrokenModGuardWords, id.ToLowerInvariant()) < 0)
                return id;
        }
        return "";
    }

    /// <summary>true, если моду не хватает Fabric API.</summary>
    public static bool RequiresFabricApi(string line)
        => line.Contains("requires version") && line.Contains("of fabric,");

    /// <summary>Незакрытые зависимости вида «requires X or later of Y».</summary>
    public static List<(string ModId, string Version)> MatchMissingDependencies(string line)
    {
        var result = new List<(string, string)>();
        foreach (Match m in DependencyRegex.Matches(line))
        {
            string ver = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value;
            string modId = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            result.Add((modId, ver));
        }
        return result;
    }

    /// <summary>true, если запуск на слишком старой Java (UnsupportedClassVersionError).</summary>
    public static bool IsUnsupportedClassVersion(string line)
        => line.Contains("java.lang.UnsupportedClassVersionError");

    /// <summary>true, если игра упала от нехватки памяти.</summary>
    public static bool IsOutOfMemory(string line)
        => line.Contains("java.lang.OutOfMemoryError");
}
