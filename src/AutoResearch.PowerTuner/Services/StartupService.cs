using Microsoft.Win32;

namespace AutoResearch.PowerTuner.Services;

public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "WindowsPowerTurner";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        var value = key?.GetValue(EntryName) as string;
        return !string.IsNullOrWhiteSpace(value);
    }

    public void SetEnabled(bool enabled, string executablePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                       ?? throw new InvalidOperationException("Could not open the Windows startup registry key.");

        if (!enabled)
        {
            key.DeleteValue(EntryName, throwOnMissingValue: false);
            return;
        }

        var command = $"\"{executablePath}\" --startup-minimized";
        key.SetValue(EntryName, command, RegistryValueKind.String);
    }
}
