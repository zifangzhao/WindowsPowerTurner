using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AutoResearch.PowerTuner.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace AutoResearch.PowerTuner;

public partial class CoreCurveView : System.Windows.Controls.UserControl
{
    private static readonly Brush[] Colors = [Brushes.DarkCyan, Brushes.RoyalBlue, Brushes.DarkGoldenrod, Brushes.Firebrick, Brushes.SlateGray];
    private IReadOnlyList<PowerCalibrationService.CpuCurveSample> _samples = [];
    private string _context = "";
    private bool _updating;

    public CoreCurveView() => InitializeComponent();

    internal void ShowSamples(IReadOnlyList<PowerCalibrationService.CpuCurveSample> samples, string context)
    {
        _samples = samples;
        _context = context;
        _updating = true;
        var selected = EppPicker.SelectedItem as int?;
        EppPicker.ItemsSource = samples.Select(sample => sample.Epp).Distinct().OrderBy(epp => epp).ToArray();
        EppPicker.SelectedItem = selected is { } epp && samples.Any(sample => sample.Epp == epp) ? epp :
            samples.Select(sample => sample.Epp).DefaultIfEmpty().Min();
        _updating = false;
        Render();
    }

    private void Picker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating) Render();
    }

    private void Plot_OnSizeChanged(object sender, SizeChangedEventArgs e) => Render();

    private void Render()
    {
        if (Plot == null || Legend == null || Info == null) return;
        Plot.Children.Clear();
        Legend.Children.Clear();
        var mode = MetricPicker.SelectedIndex;
        var points = _samples.Where(sample => sample.Epp == EppPicker.SelectedItem as int? &&
            double.IsFinite(sample.ObservedMhz) && sample.ObservedMhz > 0 &&
            double.IsFinite(sample.Watts) && sample.Watts > 0 &&
            double.IsFinite(sample.GiBPerSecond) && sample.GiBPerSecond > 0 &&
            double.IsFinite(sample.GiBPerJoule) && sample.GiBPerJoule > 0).ToArray();
        var labels = mode switch
        {
            1 => (X: "Observed frequency (GHz)", Y: "CPU package power (W)"),
            2 => (X: "Observed frequency (GHz)", Y: "Efficiency (GiB/J)"),
            3 => (X: "CPU package power (W)", Y: "Throughput (GiB/s)"),
            _ => (X: "Observed frequency (GHz)", Y: "Throughput (GiB/s)")
        };
        Info.Text = points.Length == 0 ? "No valid samples for this EPP." :
            $"{_context} | EPP {EppPicker.SelectedItem} | {points.Length} measured samples | {labels.Y}";
        if (points.Length == 0 || Plot.ActualWidth < 180 || Plot.ActualHeight < 130) return;

        double X(PowerCalibrationService.CpuCurveSample point) => mode == 3 ? point.Watts : point.ObservedMhz / 1000;
        double Y(PowerCalibrationService.CpuCurveSample point) => mode switch { 1 => point.Watts, 2 => point.GiBPerJoule, _ => point.GiBPerSecond };
        const double left = 58, top = 22, rightPadding = 24, bottomPadding = 48;
        var right = Plot.ActualWidth - rightPadding;
        var bottom = Plot.ActualHeight - bottomPadding;
        var xMax = points.Max(X) * 1.1;
        var yMax = points.Max(Y) * 1.12;
        if (xMax <= 0 || yMax <= 0) return;
        Label(left, 4, labels.Y);
        Label((left + right) / 2, bottom + 24, labels.X, center: true);
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4.0;
            var x = left + (right - left) * fraction;
            var y = bottom - (bottom - top) * fraction;
            Line(x, top, x, bottom, Brushes.Gainsboro);
            Line(left, y, right, y, Brushes.Gainsboro);
            Label(x, bottom + 4, $"{xMax * fraction:0.##}", center: true);
            Label(left - 7, y - 8, $"{yMax * fraction:0.##}", rightAligned: true);
        }
        Line(left, top, left, bottom, Brushes.SlateGray);
        Line(left, bottom, right, bottom, Brushes.SlateGray);
        var color = 0;
        foreach (var group in points.GroupBy(point => point.Core).OrderBy(group => group.Key))
        {
            var brush = Colors[color++ % Colors.Length];
            Legend.Children.Add(new TextBlock { Text = group.Key, Foreground = brush, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 14, 2) });
            foreach (var point in group)
            {
                var x = left + X(point) / xMax * (right - left);
                var y = bottom - Y(point) / yMax * (bottom - top);
                var cap = point.CapMhz == 0 ? "uncapped" : $"{point.CapMhz} MHz requested cap";
                var dot = new Ellipse { Width = 9, Height = 9, Fill = brush, Stroke = Brushes.White, StrokeThickness = 1,
                    ToolTip = $"{point.Core}, EPP {point.Epp}, {cap}\n{point.ObservedMhz / 1000:F2} GHz observed | {point.Watts:F2} W package\n{point.GiBPerSecond:F2} GiB/s | {point.GiBPerJoule:F3} GiB/J" };
                Place(dot, x - 4.5, y - 4.5);
            }
        }

        void Line(double x1, double y1, double x2, double y2, Brush brush) => Plot.Children.Add(new Line
            { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, IsHitTestVisible = false });
        void Label(double x, double y, string text, bool center = false, bool rightAligned = false)
        {
            var label = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.DimGray, IsHitTestVisible = false };
            label.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            Place(label, x - label.DesiredSize.Width * (center ? .5 : rightAligned ? 1 : 0), y);
        }
        void Place(UIElement child, double x, double y)
        {
            Canvas.SetLeft(child, x);
            Canvas.SetTop(child, y);
            Plot.Children.Add(child);
        }
    }
}
