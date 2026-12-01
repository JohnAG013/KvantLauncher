using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace KVANTLauncher.Services;

/// <summary>
/// Логика разбора конфликтов модов (D10.3; бывшие SelectWorseMod/RecordConflict/
/// FindModJarById/TryAutoFixConflict из MainWindow): кто виноват в конфликте,
/// как найти jar по ID мода и как его отключить. Без UI — MessageBox и локализация
/// остались в code-behind, сюда ушла только логика (отсюда тесты).
/// </summary>
public static class ModConflictResolver
{
    /// <summary>Ядра и важные моды: их нельзя переименовывать при авто-исправлении.</summary>
    public static readonly IReadOnlySet<string> ImmovableMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "fabric-api", "forge", "neoforge", "fabric-loader",
        "sodium", "lithium", "indium", "architectury",
        "cloth-config", "kotlin", "minecraft"
    };

    /// <summary>Запрет на отключение (ядро/важный мод), регистронезависимо.</summary>
    public static bool IsImmovable(string modId) => ImmovableMods.Contains(modId);

    /// <summary>
    /// Кого отключать при конфликте: ядро не трогаем; иначе — у кого больше записей
    /// в статистике конфликтов; при равных — детерминированный tie-break по ordinal
    /// (F: раньше при равных счётчиках брался modA — выбор зависел от порядка слов в логе).
    /// </summary>
    public static string SelectWorseMod(
        string modA, string modB, IReadOnlyDictionary<string, int> conflictStats)
    {
        // Если один из модов — из списка недвижимых (ядро), никогда не переименовываем его
        if (ImmovableMods.Contains(modA) && !ImmovableMods.Contains(modB))
            return modB;
        if (ImmovableMods.Contains(modB) && !ImmovableMods.Contains(modA))
            return modA;

        conflictStats.TryGetValue(modA, out int countA);
        conflictStats.TryGetValue(modB, out int countB);

        // Отключаем того, у кого больше записей в логе конфликтов
        if (countA != countB) return countA > countB ? modA : modB;

        // При равных счётчиках побеждает ID, больший по ordinal — при перестановке
        // аргументов ответ тот же (симметрично).
        return string.CompareOrdinal(modA, modB) >= 0 ? modA : modB;
    }

    /// <summary>Учитывает конфликт в статистике (влияет на следующие решения и сохраняется в конфиг).</summary>
    public static void RecordConflict(IDictionary<string, int> conflictStats, string modId)
    {
        if (conflictStats.ContainsKey(modId))
            conflictStats[modId]++;
        else
            conflictStats[modId] = 1;
    }

    /// <summary>
    /// F: точное сопоставление ID мода с именем файла. Раньше было по подстроке
    /// («sodium» совпадал с «sodium-extra.jar») — можно было отключить не тот мод.
    /// Приоритет: 1) «id.jar»; 2) «id-&lt;версия&gt;.jar»/«id_&lt;версия&gt;.jar» — после
    /// разделителя цифра («sodium-0.5.3.jar», но НЕ «sodium-extra.jar»);
    /// 3) единственный файл с префиксом «id-»/«id_» («owo-lib-…» при id «owo»).
    /// Несколько кандидатов без явной версии — не трогаем: честнее сообщить
    /// пользователю, чем отключить случайный jar.
    /// </summary>
    public static string? FindModJarById(IEnumerable<string> files, string modId)
    {
        var stems = files.Select(f => (File: f, Stem: Path.GetFileNameWithoutExtension(f))).ToList();

        // 1) Точное имя файла = ID мода
        var exact = stems.FirstOrDefault(s => s.Stem.Equals(modId, StringComparison.OrdinalIgnoreCase));
        if (exact.File != null) return exact.File;

        // 2) Префикс «id-»/«id_»: сначала версионные (цифра после разделителя),
        //    затем единственный кандидат без версии в имени
        var prefixed = stems.Where(s =>
            s.Stem.Length > modId.Length + 1 &&
            s.Stem.StartsWith(modId, StringComparison.OrdinalIgnoreCase) &&
            (s.Stem[modId.Length] == '-' || s.Stem[modId.Length] == '_')).ToList();

        var versioned = prefixed.Where(s => char.IsDigit(s.Stem[modId.Length + 1])).ToList();
        if (versioned.Count > 0) return versioned[0].File;

        if (prefixed.Count == 1) return prefixed[0].File;

        return null;
    }

    /// <summary>
    /// Отключает jar мода: переименовывает «id….jar» в «id….jar.disabled».
    /// Возвращает имя отключённого файла или null (нет папки/файла/однозначного кандидата).
    /// Исключения пробрасываются — их ловит вызывающий код и пишет в лог.
    /// </summary>
    public static string? TryDisableModJar(string modsPath, string modId)
    {
        if (!Directory.Exists(modsPath)) return null;

        var files = Directory.GetFiles(modsPath, "*.jar");
        string? targetFile = FindModJarById(files, modId);
        if (targetFile == null) return null;

        string disabledPath = targetFile + ".disabled";
        if (File.Exists(disabledPath)) File.Delete(disabledPath);
        File.Move(targetFile, disabledPath);
        return Path.GetFileName(targetFile);
    }
}
