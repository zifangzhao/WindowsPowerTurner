using AutoResearch.PowerTuner.Models;
using AutoResearch.PowerTuner.Services;

namespace AutoResearch.PowerTuner;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        var startupRequest = StartupRequest.Parse(e.Args);
        var settingsService = new SettingsService();
        var logger = new AppLogger(settingsService.LogPath);
        try
        {
            PowerCalibrationService.Recover(settingsService.RootPath);
        }
        catch (Exception error)
        {
            System.Windows.MessageBox.Show($"Could not recover the previous power calibration or another calibration is active.\n\n{error.Message}",
                "Windows Power Turner", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        var powerService = new WindowsPowerService();
        var adminService = new AdminRelaunchService(logger);
        var startupService = new StartupService();

        var window = new MainWindow(startupRequest, settingsService, logger, powerService, adminService, startupService);
        MainWindow = window;
        window.Show();
    }
}
