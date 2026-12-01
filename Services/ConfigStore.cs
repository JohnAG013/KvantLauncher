using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace KVANTLauncher.Services;

/// <summary>
/// Единая точка чтения/записи настроек лаунчера.
///
/// Почему отдельный класс:
/// 1) Путь ВСЕГДА абсолютный (%LOCALAPPDATA%\KVANTLauncher\launcher_config.json).
///    Раньше писали относительный путь ("launcher_config.json") — настройки зависели
///    от текущей рабочей папки процесса и терялись/дублировались при запуске exe
///    из другого каталога.
/// 2) Секреты (токены) шифруются через DPAPI (CurrentUser) — раньше лежали открытым текстом.
/// 3) Ошибка записи НЕ глотается: Save() возвращает false + текст ошибки, всё пишется в лог.
/// </summary>
public static class ConfigStore
{
    /// <summary>Папка данных лаунчера: %LOCALAPPDATA%\KVANTLauncher.</summary>
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KVANTLauncher");

    public static string ConfigPath { get; } = Path.Combine(DataDirectory, "launcher_config.json");

    /// <summary>
    /// Резервная копия последних НЕ изменённых настроек. Обновляется перед каждой записью,
    /// поэтому если основной конфиг затёрт/бит — его можно восстановить.
    /// </summary>
    public static string BackupPath { get; } = ConfigPath + ".bak";

    /// <summary>Старые места, куда конфиг мог записаться до исправления.</summary>
    private static readonly string[] LegacyPaths =
    {
        Path.Combine(Environment.CurrentDirectory, "launcher_config.json"),
        Path.Combine(AppContext.BaseDirectory, "launcher_config.json"),
    };

    private const string SecretPrefix = "enc:";

    /// <summary>Загружает настройки. При первой загрузке переносит старый конфиг в новое место.</summary>
    public static LauncherConfig? Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                foreach (var legacy in LegacyPaths)
                {
                    if (!File.Exists(legacy)) continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                    File.Copy(legacy, ConfigPath, overwrite: false);
                    LauncherLog.Error($"CONFIG: настройки перенесены из \"{legacy}\" в \"{ConfigPath}\"");
                    break;
                }
            }

            // Основной конфиг пропал/бит — пробуем резервную копию
            if (!File.Exists(ConfigPath) && File.Exists(BackupPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                File.Copy(BackupPath, ConfigPath, overwrite: false);
                LauncherLog.Error($"CONFIG: основной конфиг отсутствовал — восстановлен из \"{BackupPath}\"");
            }

            if (!File.Exists(ConfigPath)) return null;

            LauncherConfig? config;
            try
            {
                config = JsonConvert.DeserializeObject<LauncherConfig>(File.ReadAllText(ConfigPath));
                if (config == null) throw new InvalidOperationException("пустой конфиг");
            }
            catch (Exception mainEx)
            {
                // Основной файл не читается — не даём пользователю потерять настройки
                if (!File.Exists(BackupPath))
                {
                    LauncherLog.Error($"CONFIG: не удалось прочитать настройки ({ConfigPath})", mainEx);
                    return null;
                }

                LauncherLog.Error($"CONFIG: основной конфиг битый, пробуем резервную копию ({BackupPath})", mainEx);
                config = JsonConvert.DeserializeObject<LauncherConfig>(File.ReadAllText(BackupPath));
                if (config == null)
                {
                    LauncherLog.Error($"CONFIG: резервная копия тоже не читается ({BackupPath})");
                    return null;
                }
            }

            DecryptSecrets(config);
            return config;
        }
        catch (Exception ex)
        {
            LauncherLog.Error($"CONFIG: не удалось прочитать настройки ({ConfigPath})", ex);
            return null;
        }
    }

    /// <summary>Сохраняет настройки атомарно (tmp + move). false = ошибка, текст — в error и в лог.</summary>
    public static bool Save(LauncherConfig config, out string? error)
    {
        error = null;
        string tmp = ConfigPath + ".tmp";
        try
        {
            EncryptSecrets(config);
            string json = JsonConvert.SerializeObject(config, Formatting.Indented);

            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(tmp, json, Encoding.UTF8);

            // Резервная копия = ПРЕДЫДУЩЕЕ состояние настроек (до этой записи):
            // если новый конфиг окажется битым или затрёт данные, настройки не потеряны.
            if (File.Exists(ConfigPath))
            {
                try { File.Copy(ConfigPath, BackupPath, overwrite: true); }
                catch (Exception bakEx) { LauncherLog.Error("CONFIG: не удалось обновить резервную копию настроек", bakEx); }
            }

            if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
            File.Move(tmp, ConfigPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LauncherLog.Error($"CONFIG: не удалось записать настройки ({ConfigPath})", ex);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* не мешаем основной ошибке */ }
            return false;
        }
    }

    // ===== Секреты: шифрование/расшифровка DPAPI =====

    private static void EncryptSecrets(LauncherConfig c)
    {
        if (!string.IsNullOrEmpty(c.ElyByToken) && !c.ElyByToken.StartsWith(SecretPrefix, StringComparison.Ordinal))
            c.ElyByToken = Protect(c.ElyByToken);

        if (!string.IsNullOrEmpty(c.MicrosoftSessionJson) && !c.MicrosoftSessionJson.StartsWith(SecretPrefix, StringComparison.Ordinal))
            c.MicrosoftSessionJson = Protect(c.MicrosoftSessionJson);
    }

    private static void DecryptSecrets(LauncherConfig c)
    {
        // Старый формат (открытый текст без префикса) расшифровывать нечего — пропускаем как есть.
        if (!string.IsNullOrEmpty(c.ElyByToken))
        {
            string token = Unprotect(c.ElyByToken);
            // Расшифровка не удалась (чужая машина/учётка) — считаем токен мёртвым, пользователь войдёт заново
            c.ElyByToken = string.IsNullOrEmpty(token) ? null : token;
        }

        if (!string.IsNullOrEmpty(c.MicrosoftSessionJson))
        {
            string json = Unprotect(c.MicrosoftSessionJson);
            c.MicrosoftSessionJson = string.IsNullOrEmpty(json) ? null : json;
        }
    }

    private static string Protect(string plain)
    {
        try
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
            byte[] cipher = Transform(plainBytes, protect: true);
            return SecretPrefix + Convert.ToBase64String(cipher);
        }
        catch (Exception ex)
        {
            LauncherLog.Error("CONFIG: не удалось зашифровать секрет", ex);
            return plain; // не теряем токен из-за сбоя DPAPI
        }
    }

    private static string Unprotect(string value)
    {
        if (!value.StartsWith(SecretPrefix, StringComparison.Ordinal)) return value; // старый формат
        try
        {
            byte[] cipher = Convert.FromBase64String(value[SecretPrefix.Length..]);
            byte[] plain = Transform(cipher, protect: false);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            LauncherLog.Error("CONFIG: не удалось расшифровать секрет (токен сброшен)", ex);
            return "";
        }
    }

    /// <summary>DPAPI CurrentUser: шифрование/расшифровка без новых NuGet-зависимостей (P/Invoke crypt32).</summary>
    private static byte[] Transform(byte[] input, bool protect)
    {
        const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        var dataIn = new DataBlob { Size = input.Length, Data = IntPtr.Zero };
        DataBlob dataOut = default;

        try
        {
            if (input.Length > 0)
            {
                dataIn.Data = Marshal.AllocHGlobal(input.Length);
                Marshal.Copy(input, 0, dataIn.Data, input.Length);
            }

            bool ok = protect
                ? CryptProtectData(ref dataIn, "KVANTLauncher.settings", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                  CRYPTPROTECT_UI_FORBIDDEN, out dataOut)
                : CryptUnprotectData(ref dataIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                     CRYPTPROTECT_UI_FORBIDDEN, out dataOut);

            if (!ok || dataOut.Data == IntPtr.Zero || dataOut.Size <= 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            byte[] result = new byte[dataOut.Size];
            Marshal.Copy(dataOut.Data, result, 0, dataOut.Size);
            return result;
        }
        finally
        {
            if (dataIn.Data != IntPtr.Zero) Marshal.FreeHGlobal(dataIn.Data);
            if (dataOut.Data != IntPtr.Zero) LocalFree(dataOut.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
