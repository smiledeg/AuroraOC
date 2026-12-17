using System.IO;
using System.Text.Json;

namespace AuroraOC;

/// <summary>Desired overclock configuration that survives restarts (0 = factory).</summary>
internal sealed class SavedConfig
{
    public int CoreOffset { get; set; }
    public int MemOffset { get; set; }
    /// <summary>Target power limit in watts; 0 means factory default.</summary>
    public int PowerW { get; set; }
    public bool AutoStart { get; set; }
}

/// <summary>
/// Persists the desired config and distinguishes a clean exit from a crash /
/// power loss via a session lock file:
///   - lock exists at startup  -> previous session ended abnormally
///   - lock removed at exit    -> clean shutdown, config is re-applied next launch
/// </summary>
internal static class StateStore
{
    private static readonly object Sync = new();

    public static string Dir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuroraOC");

    public static string ConfigPath => Path.Combine(Dir, "config.json");
    public static string LockPath => Path.Combine(Dir, "session.lock");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static SavedConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<SavedConfig>(File.ReadAllText(ConfigPath));
                if (cfg != null) return cfg;
            }
        }
        catch
        {
            // corrupt config -> factory defaults
        }
        return new SavedConfig();
    }

    public static void SaveConfig(SavedConfig cfg)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
            }
        }
        catch
        {
            // ignored
        }
    }

    public static bool LockExists => File.Exists(LockPath);

    public static void CreateLock()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(LockPath, $"{Environment.ProcessId}|{DateTime.Now:O}");
        }
        catch
        {
            // ignored
        }
    }

    public static void RemoveLock()
    {
        try
        {
            lock (Sync)
            {
                if (File.Exists(LockPath)) File.Delete(LockPath);
            }
        }
        catch
        {
            // ignored
        }
    }
}
