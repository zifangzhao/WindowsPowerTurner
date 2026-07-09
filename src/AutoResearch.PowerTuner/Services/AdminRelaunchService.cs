using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using AutoResearch.PowerTuner.Models;
using MessageBox = System.Windows.MessageBox;

namespace AutoResearch.PowerTuner.Services;

public enum AdminPromptResult
{
    Cancelled,
    Proceed,
    Relaunching,
}

public sealed class AdminRelaunchService(AppLogger logger)
{
    public bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public AdminPromptResult EnsureAdministrator(Window owner, string actionName, StartupRequest request)
    {
        if (IsAdministrator())
        {
            return AdminPromptResult.Proceed;
        }

        var result = MessageBox.Show(
            owner,
            $"{actionName} needs administrator privileges.\n\nRelaunch the app as administrator now?",
            "Administrator Required",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes)
        {
            logger.Info($"{actionName} was cancelled because the app is not elevated.");
            return AdminPromptResult.Cancelled;
        }

        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                throw new InvalidOperationException("Could not determine the current executable path.");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = processPath,
                UseShellExecute = true,
                Verb = "runas",
            };

            foreach (var argument in request.ToArguments())
            {
                startInfo.ArgumentList.Add(argument);
            }

            Process.Start(startInfo);
            logger.Info("Relaunching as administrator.");
            return AdminPromptResult.Relaunching;
        }
        catch (Win32Exception ex) when ((uint)ex.NativeErrorCode == 1223)
        {
            logger.Info("Administrator relaunch was cancelled at the UAC prompt.");
            return AdminPromptResult.Cancelled;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                owner,
                $"Windows could not start the elevated copy.\n\n{ex.Message}",
                "Elevation Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            logger.Info($"Administrator relaunch failed: {ex.Message}");
            return AdminPromptResult.Cancelled;
        }
    }
}
