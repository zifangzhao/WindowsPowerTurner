using System.Diagnostics;
using System.IO;
using System.Xml.Linq;
using Microsoft.Win32;

namespace AutoResearch.PowerTuner.Services;

public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "WindowsPowerTurner";
    private const string TaskName = @"\WindowsPowerTurner Startup";

    public bool IsEnabled()
    {
        var taskXml = TryGetTaskXml();
        if (taskXml is null)
        {
            return false;
        }

        try
        {
            var document = XDocument.Parse(taskXml);
            var enabledValue = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "Enabled")?.Value;
            return !bool.TryParse(enabledValue, out var enabled) || enabled;
        }
        catch
        {
            return false;
        }
    }

    public bool MigrateLegacyRegistryEntry(string executablePath)
    {
        if (!HasLegacyRegistryEntry())
        {
            return false;
        }

        if (IsEnabled())
        {
            DeleteLegacyRegistryEntry();
            return true;
        }

        SetEnabled(true, executablePath);
        return true;
    }

    public void SetEnabled(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            if (TryGetTaskXml() is not null)
            {
                RunSchtasks(["/Delete", "/TN", TaskName, "/F"], throwOnFailure: true);
            }

            DeleteLegacyRegistryEntry();
            return;
        }

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("An executable path is required for Windows startup.", nameof(executablePath));
        }

        var command = $"\"{executablePath}\" --startup-minimized";
        RunSchtasks(
        [
            "/Create",
            "/TN", TaskName,
            "/TR", command,
            "/SC", "ONLOGON",
            "/RL", "HIGHEST",
            "/DELAY", "0000:10",
            "/F",
        ],
        throwOnFailure: true);

        DeleteLegacyRegistryEntry();
    }

    private static (int ExitCode, string Output, string Error) RunSchtasks(IReadOnlyList<string> arguments, bool throwOnFailure)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Could not start Windows Task Scheduler.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(outputTask, errorTask);

        var result = (ExitCode: process.ExitCode, Output: outputTask.Result, Error: errorTask.Result);
        if (throwOnFailure && result.ExitCode != 0)
        {
            var details = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
            throw new InvalidOperationException($"Windows could not update the startup task. {details.Trim()}");
        }

        return result;
    }

    private static string? TryGetTaskXml()
    {
        try
        {
            var result = RunSchtasks(["/Query", "/TN", TaskName, "/XML"], throwOnFailure: false);
            return result.ExitCode == 0 ? result.Output : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasLegacyRegistryEntry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(EntryName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    private static void DeleteLegacyRegistryEntry()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                       ?? throw new InvalidOperationException("Could not open the Windows startup registry key.");
        key.DeleteValue(EntryName, throwOnMissingValue: false);
    }
}
