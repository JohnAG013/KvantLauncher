using System.Text.RegularExpressions;

namespace KVANTLauncher.Services;

/// <summary>
/// Разбор и сравнение версий вида «v1.2.0 Alpha», «1.2.0-alpha», «1.2», «1.2.0.3».
/// Вынесено из MainWindow (D3): чистая логика без UI — её покрывают тесты.
/// </summary>
public static class SemVer
{
    public readonly record struct Parsed(int Major, int Minor, int Patch, int Rev, string Tag);

    private static readonly Regex VersionRegex = new(
        @"^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Парсит строку версии. Нераспознанная строка даёт (0,0,0,0, исходная).</summary>
    public static Parsed Parse(string? version)
    {
        string v = (version ?? "").Trim();
        var m = VersionRegex.Match(v);
        if (!m.Success) return new Parsed(0, 0, 0, 0, v.ToLowerInvariant());

        int major = int.Parse(m.Groups[1].Value);
        int minor = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
        int patch = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        int rev = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0;
        string tag = m.Groups[5].Value.Trim().TrimStart('-', '.', ' ', '_').ToLowerInvariant();
        return new Parsed(major, minor, patch, rev, tag);
    }

    /// <summary>true, если candidate новее current. Стабильный релиз новее любого Alpha/Beta/RC.</summary>
    public static bool IsNewer(string? candidate, string? current)
    {
        var c = Parse(candidate);
        var n = Parse(current);

        if (c.Major != n.Major) return c.Major > n.Major;
        if (c.Minor != n.Minor) return c.Minor > n.Minor;
        if (c.Patch != n.Patch) return c.Patch > n.Patch;
        if (c.Rev != n.Rev) return c.Rev > n.Rev;

        // Числа совпали: стабильная версия (пустой тег) новее пре-релиза
        if (c.Tag.Length == 0 && n.Tag.Length > 0) return true;
        if (n.Tag.Length == 0 && c.Tag.Length > 0) return false;

        return string.CompareOrdinal(c.Tag, n.Tag) > 0;
    }
}
