using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoResearch.PowerTuner.Models;
using AutoResearch.PowerTuner.Services;
using MessageBox = System.Windows.MessageBox;
using QuickComparisonScope = AutoResearch.PowerTuner.Services.PowerCalibrationService.QuickComparisonScope;

namespace AutoResearch.PowerTuner;

public partial class CalibrationWindow : Window
{
    private readonly string _stateFolder;
    private readonly string _outputFolder;
    private readonly bool _quietFan;
    private readonly bool _benchmark;
    private readonly IReadOnlyDictionary<string, PowerTier> _settings;
    private CancellationTokenSource? _running;

    internal CalibrationWindow(string stateFolder, bool quietFan, IReadOnlyDictionary<string, PowerTier> settings, bool benchmark)
    {
        _stateFolder = stateFolder;
        _outputFolder = Path.Combine(stateFolder, "Calibration");
        _quietFan = quietFan;
        _benchmark = benchmark;
        _settings = settings;
        InitializeComponent();
        if (_benchmark)
        {
            Title = TitleText.Text = "Benchmark";
            StartButton.Content = "Start Benchmark";
            DescriptionText.Text = "Compare idle, bursts, and one- and three-worker efficiency. The AC core parking test tries earlier unparking without changing clocks, EPP, or the Windows power mode.";
            TimingText.Text = "Allow about 25-40 minutes for a focused comparison, or 10-15 for Core Sweep. Keep Energy Saver off and leave the power source unchanged.";
            SafetyText.Text = "Uses temporary power plans and keeps thermal limits in place. The app restores the original plan and modes when the test ends.";
            BenchmarkOptions.Visibility = AllCoreCheckBox.Visibility = CoreSweepButton.Visibility = LastCurvesButton.Visibility = Visibility.Visible;
        }
        UpdateSource();
        FolderButton.IsEnabled = Directory.Exists(_outputFolder);
    }

    private bool? UpdateSource()
    {
        try
        {
            var (ac, _, _) = WindowsPowerService.ReadCalibrationPowerSource();
            SourceText.Text = (ac ? "AC power" : "Battery power") + (_benchmark
                ? " | Daily-use tests before all-core load" : $" | Final check: Quiet Fan {(_quietFan ? "on" : "off")}");
            BatteryPhaseCheckBox.Visibility = ac && !_benchmark ? Visibility.Visible : Visibility.Collapsed;
            if (_benchmark) LastCurvesButton.IsEnabled = PowerCalibrationService.LoadCoreBenchmark(_outputFolder, ac) != null;
            return ac;
        }
        catch (InvalidOperationException error)
        {
            SourceText.Text = error.Message;
            BatteryPhaseCheckBox.Visibility = Visibility.Collapsed;
            LastCurvesButton.IsEnabled = false;
            return null;
        }
    }

    private async void StartButton_OnClick(object sender, RoutedEventArgs e) => await RunAsync(coreSweep: false);

    private async void CoreSweepButton_OnClick(object sender, RoutedEventArgs e) => await RunAsync(coreSweep: true);

    private async Task RunAsync(bool coreSweep)
    {
        if (_running != null || UpdateSource() is not bool startsOnAc) return;
        var testBattery = !_benchmark && startsOnAc && BatteryPhaseCheckBox.IsChecked == true;
        var includeAllCore = AllCoreCheckBox.IsChecked == true;
        var scope = Enum.Parse<QuickComparisonScope>((string)((ComboBoxItem)BenchmarkTestPicker.SelectedItem).Tag);
        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        StartButton.IsEnabled = BatteryPhaseCheckBox.IsEnabled = FolderButton.IsEnabled = CoreSweepButton.IsEnabled =
            BenchmarkTestPicker.IsEnabled = AllCoreCheckBox.IsEnabled = LastCurvesButton.IsEnabled = false;
        CancelButton.Content = "Cancel";
        Results.Clear();
        IProgress<string> progress = new Progress<string>(Append);
        try
        {
            for (var remaining = _benchmark ? 10 : 30; remaining > 0; remaining -= 5)
            {
                Results.Text = $"Starting in {remaining} seconds. Minimize Codex and other interactive work. Keep telemetry running.";
                await Task.Delay(TimeSpan.FromSeconds(5), cancellation.Token);
            }
            Results.Clear();
            if (coreSweep)
            {
                var core = await Task.Run(() => PowerCalibrationService.RunCoreBenchmark(_stateFolder,
                    _outputFolder, startsOnAc, progress.Report, cancellation.Token), cancellation.Token);
                Append($"Report: {Path.GetFileName(core.ReportPath)}");
                ShowCurves(core);
                return;
            }
            if (_benchmark)
            {
                var comparison = await Task.Run(() => PowerCalibrationService.RunQuickComparison(_stateFolder,
                    _outputFolder, _settings, startsOnAc, includeAllCore, scope, progress.Report, cancellation.Token), cancellation.Token);
                Append($"Report: {Path.GetFileName(comparison.ReportPath)}");
                new QuickComparisonWindow(comparison) { Owner = this }.ShowDialog();
                return;
            }
            await RunPhase(startsOnAc);
            if (testBattery && ConfirmBattery()) await RunPhase(false);
            Append("Open CPU Plan Settings to inspect the curves and load recommendations.");
        }
        catch (OperationCanceledException) { Append("Canceled. Any temporary plan was restored."); }
        catch (Exception error) { Append(error.GetBaseException().Message); }
        finally
        {
            _running = null;
            CancelButton.Content = "Close";
            StartButton.IsEnabled = BatteryPhaseCheckBox.IsEnabled = CoreSweepButton.IsEnabled =
                BenchmarkTestPicker.IsEnabled = AllCoreCheckBox.IsEnabled = true;
            FolderButton.IsEnabled = Directory.Exists(_outputFolder);
            UpdateSource();
        }

        async Task RunPhase(bool ac)
        {
            var result = await Task.Run(() => PowerCalibrationService.RunCpuCalibration(_stateFolder, _outputFolder,
                _quietFan, _settings, ac, progress.Report, cancellation.Token), cancellation.Token);
            Append($"Report: {Path.GetFileName(result.ReportPath)}");
        }

        bool ConfirmBattery()
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var message = "The AC report is saved and your original plan was restored. Unplug, check charge is at least 25%, " +
                "and turn Windows Energy Saver off. Select Yes to continue on battery or No to finish.";
            while (MessageBox.Show(this, message, "Continue on Battery?", MessageBoxButton.YesNo,
                       MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var (ac, charge, saver) = WindowsPowerService.ReadCalibrationPowerSource();
                if (!ac && charge is >= 25 and <= 100 && !saver) return true;
                message = "Not ready yet. Unplug, keep at least 25% charge, and turn Windows Energy Saver off.";
            }
            return false;
        }
    }

    private void LastCurvesButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (UpdateSource() is bool ac && PowerCalibrationService.LoadCoreBenchmark(_outputFolder, ac) is { } core) ShowCurves(core);
    }

    private void ShowCurves(PowerCalibrationService.CoreBenchmarkResult result)
    {
        var view = new CoreCurveView { Margin = new Thickness(16) };
        view.ShowSamples(result.Curve, $"{(result.Ac ? "AC" : "Battery")} | {result.Compared}/{result.Requested} requests with two verified repeats");
        var window = new Window
        {
            Owner = this, Title = "Benchmark: Core Curves", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 860, Height = 580, MinWidth = 500, MinHeight = 360, Content = view,
        };
        window.ShowDialog();
    }

    private void Append(string text)
    {
        Results.AppendText(text + Environment.NewLine);
        Results.ScrollToEnd();
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_running == null) Close();
        else _running.Cancel();
    }

    private void Window_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_running == null) return;
        e.Cancel = true;
        _running.Cancel();
    }

    private void FolderButton_OnClick(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_outputFolder) { UseShellExecute = true });
}
