using System.Text.Json;
using System.IO;
using AutoResearch.PowerTuner.Models;

namespace AutoResearch.PowerTuner.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public SettingsService()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        RootPath = Path.Combine(appData, "Windows Power Turner");
        SettingsPath = Path.Combine(RootPath, "settings.json");
        LogPath = Path.Combine(RootPath, "windows_power_turner.log");
        Directory.CreateDirectory(RootPath);
    }

    public string RootPath { get; }

    public string SettingsPath { get; }

    public string LogPath { get; }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                var defaults = new AppSettings();
                defaults.Normalize();
                return defaults;
            }

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch
        {
            var fallback = new AppSettings();
            fallback.Normalize();
            return fallback;
        }
    }

    public void Save(AppSettings settings)
    {
        settings.Normalize();
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(SettingsPath, json);
    }
}
