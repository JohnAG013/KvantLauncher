namespace KVANTLauncher.Services;

/// <summary>
/// Минимальная версия Java для версии Minecraft.
/// Вынесена из MainWindow (D3): чистая функция — её покрывают тесты.
/// </summary>
public static class JavaRequirements
{
    /// <summary>
    /// Java, которую требует Minecraft: 1.20.5+ → 21, 1.18–1.20.4 → 17,
    /// 1.17 → 16, всё старее → 8.
    /// </summary>
    public static int GetRequiredJavaVersion(string mcVersion)
    {
        if (string.IsNullOrEmpty(mcVersion)) return 8;

        // Minecraft 1.17+ требует Java 16+
        // Minecraft 1.18+ требует Java 17+
        // Minecraft 1.20.5+ требует Java 21+
        if (mcVersion.Contains("1.20.5") || mcVersion.Contains("1.20.6") || mcVersion.Contains("1.21") || mcVersion.Contains("1.22"))
            return 21;
        if (mcVersion.Contains("1.18") || mcVersion.Contains("1.19") || mcVersion.Contains("1.20"))
            return 17;
        if (mcVersion.Contains("1.17"))
            return 16;

        return 8; // Все версии до 1.17 работают на Java 8
    }
}
