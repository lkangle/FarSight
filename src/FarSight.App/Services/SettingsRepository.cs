using System.IO;
using System.Text;
using System.Text.Json;
using FarSight.Core.Models;

namespace FarSight.App.Services;

public sealed class SettingsRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string DataDirectory { get; }
    public string SettingsPath { get; }
    public string LogsDirectory { get; }

    public SettingsRepository(string? overrideDataDirectory = null)
    {
        DataDirectory = string.IsNullOrWhiteSpace(overrideDataDirectory)
            ? ResolveWritableDataDirectory()
            : overrideDataDirectory;
        Directory.CreateDirectory(DataDirectory);
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        LogsDirectory = Path.Combine(DataDirectory, "logs");
        Directory.CreateDirectory(LogsDirectory);
    }

    public bool HasExistingSettings => File.Exists(SettingsPath);

    public AppSettings Load()
    {
        if (!File.Exists(SettingsPath))
        {
            var defaults = new AppSettings();
            Save(defaults);
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded != null)
            {
                bool migrated = false;
                if (loaded.DisplaySchedule == null || loaded.DisplaySchedule.Count == 0)
                {
                    loaded.DisplaySchedule = AppSettings.CreateDefaultSchedule();
                    migrated = true;
                }
                else if (loaded.DisplaySchedule.Count == 5)
                {
                    loaded.DisplaySchedule = AppSettings.MigrateLegacy5To4(loaded.DisplaySchedule);
                    migrated = true;
                }
                // Migrate legacy 90s silent typing deferral (not exposed in UI) to instant 0s non-activating pill
                if (loaded.SmartTypingDelayMaxSeconds >= 90)
                {
                    loaded.SmartTypingDelayMaxSeconds = 0;
                    migrated = true;
                }
                if (loaded.LongBreakAwayResetMinutes <= 0)
                {
                    loaded.LongBreakAwayResetMinutes = 10;
                    migrated = true;
                }
                if (migrated)
                {
                    Save(loaded);
                }
                return loaded;
            }
        }
        catch
        {
            // Fallback to defaults if config file is corrupted
        }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        string tmp = SettingsPath + ".tmp";
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, SettingsPath, overwrite: true);
    }

    private static string ResolveWritableDataDirectory()
    {
        string portableDir = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            Directory.CreateDirectory(portableDir);
            string probe = Path.Combine(portableDir, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return portableDir;
        }
        catch
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FarSight");
        }
    }
}
