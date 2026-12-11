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
                return new AppSettings();
            }

            var json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.CpuPlans = settings.CpuPlans == null ? new(StringComparer.OrdinalIgnoreCase)
                : new(settings.CpuPlans, StringComparer.OrdinalIgnoreCase);
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var temp = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json);
            File.Move(temp, SettingsPath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
