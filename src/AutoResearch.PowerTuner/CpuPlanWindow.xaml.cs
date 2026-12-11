using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoResearch.PowerTuner.Models;
using AutoResearch.PowerTuner.Services;
using Brush = System.Windows.Media.Brush;
using ComboBox = System.Windows.Controls.ComboBox;
using Path = System.IO.Path;
using TextBox = System.Windows.Controls.TextBox;

namespace AutoResearch.PowerTuner;

public partial class CpuPlanWindow : Window
{
    private static readonly string[] Keys = ["high", "mid", "low"];
    private static readonly string[] BoostModes = ["Disabled", "Enabled", "Aggressive", "Efficient enabled",
        "Efficient aggressive", "Aggressive at guaranteed", "Efficient at guaranteed"];
    private static readonly string[] Schedules = ["All", "Performance only", "Prefer performance", "Efficient only", "Prefer efficient", "Automatic"];
    private readonly EditField[][] _fields = new EditField[3][];
    private readonly string _outputFolder;
    private bool _quiet;
    private bool _built;
    private PowerCalibrationService.CpuCalibrationResult? _result;

    private sealed record EditField(FrameworkElement Control, Func<PowerTier, int?> Read, Func<PowerTier, int?, PowerTier> Write);

    internal Dictionary<string, PowerTier> Settings { get; }

    internal CpuPlanWindow(string stateFolder, bool quiet, IReadOnlyDictionary<string, PowerTier> settings)
    {
        _outputFolder = Path.Combine(stateFolder, "Calibration");
        _quiet = quiet;
        Settings = new(settings, StringComparer.OrdinalIgnoreCase);
        InitializeComponent();
        QuietView.IsChecked = quiet;
        try { PlanSourceView.SelectedIndex = WindowsPowerService.ReadCalibrationPowerSource().Ac ? 0 : 1; }
        catch (InvalidOperationException) { }
        BuildGrid();
        _built = true;
        LoadView();
    }

    private void BuildGrid()
    {
        PlanGrid.ColumnDefinitions.Add(new() { Width = new GridLength(190) });
        foreach (var _ in Keys) PlanGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        PlanGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var col = 0; col < Keys.Length; col++)
        {
            var title = new TextBlock { Text = PowerProfileCatalog.DefaultTiers[Keys[col]].Label, FontWeight = FontWeights.SemiBold,
                FontSize = 17, Foreground = (Brush)FindResource("HighlightBrush"), Margin = new(5, 6, 8, 10) };
            Grid.SetColumn(title, col + 1);
            PlanGrid.Children.Add(title);
        }
        var fields = Keys.Select(_ => new List<EditField>()).ToArray();
        Choices("Windows power mode", ["Best power efficiency", "Balanced", "Best performance"],
            tier => PowerProfileCatalog.WindowsMode(tier, _quiet) switch { PowerOverlay.Balanced => 1, PowerOverlay.Efficiency => 0, _ => 2 },
            (tier, n) => tier with { Overlay = n == 1 ? PowerOverlay.Balanced : PowerOverlay.Efficiency });
        ((ComboBox)fields[2][0].Control).ItemsSource = new[] { "Best power efficiency", "Balanced" };
        Number("E ceiling (MHz)", tier => tier.MaxFrequencyMhz, (tier, n) => tier with { MaxFrequencyMhz = n!.Value });
        Number("P ceiling (MHz)", tier => tier.EffectivePCoreFrequency, (tier, n) => tier with
            { SeparatePerformanceCoreFrequency = true, PerformanceCoreMaxFrequencyMhz = n!.Value });
        Number("E-core EPP (%)", tier => tier.Epp, (tier, n) => tier with { Epp = n!.Value });
        Number("P-core EPP (%)", tier => tier.PerformanceCoreEpp ?? tier.Epp, (tier, n) => tier with { PerformanceCoreEpp = n });
        Number("Minimum state (%)", tier => tier.MinCpuPercent, (tier, n) => tier with { MinCpuPercent = n!.Value });
        Number("Maximum state (%)", tier => tier.MaxCpuPercent, (tier, n) => tier with { MaxCpuPercent = n!.Value });
        Choices("P exception to max state", ["Follow maximum state", "Allow 100% on P-cores"],
            tier => tier.AllowPerformanceCoreTurbo ? 1 : 0, (tier, n) => tier with { AllowPerformanceCoreTurbo = n == 1 });
        Choices("Boost policy", BoostModes, tier => tier.BoostMode, (tier, n) => tier with { BoostMode = n!.Value });
        Choices("Short-thread placement", Schedules, tier => tier.ShortSchedPolicy, (tier, n) => tier with { ShortSchedPolicy = n!.Value });
        Choices("Long-thread placement", Schedules, tier => tier.LongSchedPolicy, (tier, n) => tier with { LongSchedPolicy = n!.Value });
        Number("Max unparked (%)", tier => tier.MaxCoresPercent, (tier, n) => tier with { MaxCoresPercent = n!.Value });
        Number("Parking headroom (%)", tier => tier.ParkingHeadroomPercent, (tier, n) => tier with { ParkingHeadroomPercent = n }, optional: true);
        Choices("Unpark policy", ["Preset default", "Ideal count", "One core at a time", "All possible cores", "One eighth of cores"],
            tier => tier.UnparkPolicy + 1 ?? 0, (tier, n) => tier with { UnparkPolicy = n == 0 ? null : n - 1 });
        Number("Unpark delay (checks)", tier => tier.UnparkDelay, (tier, n) => tier with { UnparkDelay = n }, optional: true);
        Number("Hetero unpark delay (checks)", tier => tier.HeterogeneousUnparkDelay, (tier, n) => tier with { HeterogeneousUnparkDelay = n }, optional: true);
        Number("Re-park delay (checks)", tier => tier.ReparkDelay, (tier, n) => tier with { ReparkDelay = n }, optional: true);
        Number("Hetero re-park delay (checks)", tier => tier.HeterogeneousReparkDelay, (tier, n) => tier with { HeterogeneousReparkDelay = n }, optional: true);
        for (var col = 0; col < Keys.Length; col++) _fields[col] = fields[col].ToArray();

        void Number(string name, Func<PowerTier, int?> read, Func<PowerTier, int?, PowerTier> write, bool optional = false) =>
            Add(name, () => new TextBox { Padding = new(7, 4, 7, 4), Margin = new(5, 2, 8, 4),
                Tag = optional, MaxLength = 5 }, read, write);

        void Choices(string name, string[] values, Func<PowerTier, int?> read, Func<PowerTier, int?, PowerTier> write) =>
            Add(name, () => new ComboBox { ItemsSource = values, Margin = new(5, 2, 8, 4), Padding = new(5, 3, 5, 3) }, read, write);

        void Add(string name, Func<FrameworkElement> control, Func<PowerTier, int?> read, Func<PowerTier, int?, PowerTier> write)
        {
            var row = PlanGrid.RowDefinitions.Count;
            PlanGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            if (row % 2 == 1)
            {
                var stripe = new Border { Background = (Brush)FindResource("HighlightSoftBrush"), CornerRadius = new(4) };
                Grid.SetRow(stripe, row);
                Grid.SetColumnSpan(stripe, 4);
                PlanGrid.Children.Add(stripe);
            }
            var label = new TextBlock { Text = name, Margin = new(5, 4, 8, 4), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, row);
            PlanGrid.Children.Add(label);
            for (var col = 0; col < Keys.Length; col++)
            {
                var editor = control();
                System.Windows.Automation.AutomationProperties.SetName(editor, $"{PowerProfileCatalog.DefaultTiers[Keys[col]].Label}: {name}");
                Grid.SetRow(editor, row);
                Grid.SetColumn(editor, col + 1);
                PlanGrid.Children.Add(editor);
                fields[col].Add(new(editor, read, write));
            }
        }
    }

    private void LoadView()
    {
        for (var col = 0; col < Keys.Length; col++)
        {
            LoadColumn(col, PowerProfileCatalog.Resolve(Keys[col], _quiet, Settings));
            _fields[col][0].Control.IsEnabled = !_quiet && Keys[col] == "low";
        }
        RefreshReport();
    }

    private void LoadColumn(int col, PowerTier tier)
    {
        foreach (var field in _fields[col])
        {
            var value = field.Read(tier);
            if (field.Control is TextBox text) text.Text = value?.ToString(CultureInfo.InvariantCulture) ?? "";
            else ((ComboBox)field.Control).SelectedIndex = value ?? 0;
        }
    }

    private bool ReadDraft()
    {
        var edits = new PowerTier[Keys.Length];
        for (var col = 0; col < Keys.Length; col++)
        {
            var tier = PowerProfileCatalog.Resolve(Keys[col], _quiet, Settings);
            foreach (var field in _fields[col])
            {
                int? value;
                if (field.Control is ComboBox choice) value = choice.SelectedIndex;
                else
                {
                    var text = (TextBox)field.Control;
                    if (string.IsNullOrWhiteSpace(text.Text) && text.Tag is true) value = null;
                    else if (int.TryParse(text.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) value = number;
                    else { text.Focus(); Status.Text = $"Enter a whole number for {System.Windows.Automation.AutomationProperties.GetName(text)}."; return false; }
                }
                if (value != field.Read(tier)) tier = field.Write(tier, value);
            }
            if (!PowerProfileCatalog.IsValid(tier))
            {
                Status.Text = $"Check {tier.Label}: clocks 0-10000 MHz; percentages 0-100 (maximum state and max unparked at least 1); delays 1-100; minimum cannot exceed maximum.";
                return false;
            }
            edits[col] = tier;
        }
        for (var col = 0; col < Keys.Length; col++)
        {
            var key = PowerProfileCatalog.SettingsKey(Keys[col], _quiet);
            if (edits[col] == PowerProfileCatalog.Resolve(Keys[col], _quiet, null)) Settings.Remove(key);
            else Settings[key] = edits[col];
        }
        Status.Text = "";
        return true;
    }

    private void QuietView_OnClick(object sender, RoutedEventArgs e)
    {
        if (!ReadDraft()) { QuietView.IsChecked = _quiet; return; }
        _quiet = QuietView.IsChecked == true;
        LoadView();
    }

    private void PlanSourceView_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_built) RefreshReport();
    }

    private void RefreshReport()
    {
        _result = PowerCalibrationService.LoadCpuCalibration(_outputFolder, PlanSourceView.SelectedIndex == 0, _quiet);
        RecommendButton.IsEnabled = _result?.Recommendations.Any(item => item.Recommended != null) == true;
        RecommendationText.Text = _result == null ? "No completed calibration for this source and fan state." :
            string.Join(Environment.NewLine, _result.Recommendations.Select(item => $"{item.Baseline.Label}: {item.Reason}").Concat(_result.Findings ?? []));
        var ac = PlanSourceView.SelectedIndex == 0;
        var core = PowerCalibrationService.LoadCoreBenchmark(_outputFolder, ac);
        var curve = core is { Curve.Length: > 0 } ? core.Curve : _result?.Curve ?? [];
        var source = ac ? "AC" : "Battery";
        CoreCurves.ShowSamples(curve, core is { Curve.Length: > 0 }
            ? $"{source} core sweep | {core.Compared}/{core.Requested} requests with two valid repeats"
            : $"{source} CPU calibration");
        RawReportButton.IsEnabled = Directory.Exists(_outputFolder);
    }

    private void RecommendButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        if (Keys.Any(key => _result.Recommendations.FirstOrDefault(item => item.Key == key)?.Baseline is { } baseline &&
                            !PowerProfileCatalog.Resolve(key, _quiet, Settings).Equals(baseline with
                            { ConsolidateCores = PowerProfileCatalog.DefaultTiers[key].ConsolidateCores })))
        {
            if (System.Windows.MessageBox.Show(this, "Saved plan settings differ from the calibration baseline. Replace the draft with the older recommendations?",
                    "CPU Plan Settings", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        for (var col = 0; col < Keys.Length; col++)
            if (_result.Recommendations.FirstOrDefault(item => item.Key == Keys[col])?.Recommended is { } tier && PowerProfileCatalog.IsValid(tier))
                LoadColumn(col, tier);
        Status.Text = "Recommendations loaded into the draft. Review them, then save if you want to keep them.";
    }

    private void ResetButton_OnClick(object sender, RoutedEventArgs e)
    {
        for (var col = 0; col < Keys.Length; col++) LoadColumn(col, PowerProfileCatalog.Resolve(Keys[col], _quiet, null));
        Status.Text = "Built-in settings loaded into this draft. Power Saving is shared across both fan views.";
    }

    private void SaveButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ReadDraft()) DialogResult = true;
    }

    private void RawReportButton_OnClick(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_outputFolder) { UseShellExecute = true });
}
