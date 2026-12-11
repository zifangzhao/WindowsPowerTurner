using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using static AutoResearch.PowerTuner.Services.PowerCalibrationService;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Path = System.IO.Path;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace AutoResearch.PowerTuner;

public partial class QuickComparisonWindow : Window
{
    private readonly string _reportFolder;
    private readonly QuickComparisonReport _report;
    private readonly QuickSeries[] _series;
    private View _view;

    private enum View { Bursts, SingleThread, Idle, MultiThread, ThreadEfficiency, AllCore }

    internal QuickComparisonWindow(QuickComparisonResult result)
    {
        _reportFolder = Path.GetDirectoryName(result.ReportPath)!;
        _report = result.Report;
        _series = SummarizeQuickComparison(_report);
        InitializeComponent();
        if (_report.StrategyTest)
        {
            DecisionText.Visibility = Visibility.Visible;
            DecisionText.Text = (_report.Decision ?? DecideDailyStrategy(_report)).Summary;
            ViewPicker.Items.Add(new ComboBoxItem { Content = "Short-task energy and response", Tag = View.Bursts });
        }
        if (_report.SingleSeconds > 0) ViewPicker.Items.Add(new ComboBoxItem() { Content = "Single-thread efficiency", Tag = View.SingleThread });
        if (_report.IdleSeconds > 0) ViewPicker.Items.Add(new ComboBoxItem() { Content = "Idle power", Tag = View.Idle });
        if (_report.MultiSeconds > 0 && _report.MultiWorkers >= 2)
        {
            ViewPicker.Items.Add(new ComboBoxItem { Content = $"Multithread efficiency ({_report.MultiWorkers} workers)", Tag = View.MultiThread });
            if (_report.SingleSeconds > 0)
                ViewPicker.Items.Add(new ComboBoxItem { Content = "Single vs. multithread efficiency", Tag = View.ThreadEfficiency });
        }
        if (_report.Seconds > 0) ViewPicker.Items.Add(new ComboBoxItem() { Content = "All-core throughput and efficiency", Tag = View.AllCore });
        if (_report.ParkingBudgetTest && _report.MultiSeconds > 0 && _report.MultiWorkers == 3)
            ViewPicker.SelectedItem = ViewPicker.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, View.MultiThread));
        else ViewPicker.SelectedIndex = 0;
    }

    private sealed record ResultRow(int Number, string Label, string First, string Tail, string? Extra, string Valid, string? Notes);

    private static string Format(QuickPoint? point) =>
        point is { } p ? $"{p.Throughput:F2} GiB/s at {p.Watts:F2} W" : "Unavailable";

    private static string Watts(double? value) => value is { } w ? $"{w:F2} W" : "Unavailable";

    private static string Efficiency(QuickPoint? point) =>
        point?.GiBPerJoule is double value ? $"{value:F3} GiB/J" : "Unavailable";

    private int Valid(QuickSeries item) => _view switch
    {
        View.Bursts => item.BurstValid, View.Idle => item.IdleValid, View.SingleThread => item.SingleValid,
        View.MultiThread => item.MultiValid, View.ThreadEfficiency => Math.Min(item.SingleValid, item.MultiValid), _ => item.Valid,
    };
    private string? Notes(QuickSeries item) => _view switch
    {
        View.Bursts => item.BurstNotes, View.Idle => item.IdleNotes, View.SingleThread => item.SingleNotes,
        View.MultiThread => item.MultiNotes, View.ThreadEfficiency => item.SingleNotes ?? item.MultiNotes, _ => item.Notes,
    };

    private void ViewPicker_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewPicker.SelectedItem is not ComboBoxItem { Tag: View view }) return;
        _view = view;
        var plotted = _series.Count(item => Valid(item) == item.Expected);
        var window = view switch
        {
            View.Bursts => $"{_report.BurstTasks} equal-work bursts of {_report.BurstMiB} MiB per run",
            View.Idle => $"{_report.IdleSeconds} s with no test load",
            View.SingleThread => $"{_report.SingleSeconds} s, one unpinned worker",
            View.MultiThread => $"{_report.MultiSeconds} s, {_report.MultiWorkers} unpinned workers",
            View.ThreadEfficiency => $"One vs. {_report.MultiWorkers} workers, final 10 s of each test",
            _ => $"{_report.Seconds} s, {_report.Workers} workers",
        };
        RunInfo.Text = $"{_report.PowerSource} | {window} | {plotted}/{_series.Length} settings plotted.";
        EfficiencyColumn.Visibility = view == View.AllCore ? Visibility.Visible : Visibility.Collapsed;
        (PrimaryColumn.Header, SecondaryColumn.Header, PlotKey.Text) = view switch
        {
            View.Bursts => ("Energy per task", "Response time (p95)", "Lower is better on both axes. Energy includes the idle gaps and final tail; p95 includes dispatch and work."),
            View.Idle => ("CPU package", "Battery (whole laptop)", "* At least one repeat had over 2% background CPU or unknown CPU activity."),
            View.SingleThread or View.MultiThread => ("Final 10 s", "Work per joule", "Final 10 s only. Windows = diamond; Turner = circle; Quiet Fan = square. Power is CPU package only."),
            View.ThreadEfficiency => ("One worker", $"{_report.MultiWorkers} workers", "Higher is better on either axis. Work per CPU-package joule; no combined score."),
            _ => ("First 10 s", "Final 10 s", "Hollow = first 10 s. Filled = final 10 s. Windows = diamond; Turner = circle; Quiet Fan = square."),
        };
        Summary.ItemsSource = _series.Select((item, i) =>
        {
            var (first, tail) = _view switch
            {
                View.Idle => (Watts(item.IdleWatts) + (item.IdleBusyRuns > 0 ? " *" : ""), Watts(item.IdleBatteryWatts)),
                View.Bursts => (BurstEnergy(item), BurstLatency(item)),
                View.SingleThread => (Format(item.Single), Efficiency(item.Single)),
                View.MultiThread => (Format(item.Multi), Efficiency(item.Multi)),
                View.ThreadEfficiency => (Efficiency(item.Single), Efficiency(item.Multi)),
                _ => (Format(item.First), Format(item.Tail)),
            };
            var valid = view == View.ThreadEfficiency ? $"{item.SingleValid}/{item.MultiValid} of {item.Expected}" : $"{Valid(item)}/{item.Expected}";
            return new ResultRow(i + 1, item.Plan.Label, first, tail, view == View.AllCore ? Efficiency(item.Tail) : null, valid, Notes(item));
        }).ToArray();
        Warnings.Text = string.Join(Environment.NewLine, _series.Where(item => Valid(item) < item.Expected)
            .Select(item => $"{item.Plan.Label}: {Notes(item) ?? "No comparable sample."}"));
        RenderPlot();
    }

    private void Plot_OnSizeChanged(object sender, SizeChangedEventArgs e) => RenderPlot();

    private void RenderPlot()
    {
        if (Plot == null) return;
        Plot.Children.Clear();
        var width = Plot.ActualWidth;
        var height = Plot.ActualHeight;
        if (width < 200 || height < 120) return;
        if (_view == View.Idle) { RenderIdle(width, height); return; }
        var allCore = _view == View.AllCore;
        var burst = _view == View.Bursts;
        var compare = _view == View.ThreadEfficiency;
        var completed = _series.Select((series, i) => (series, Number: i + 1))
            .Where(item => Valid(item.series) == item.series.Expected)
            .Select(item => (item.series, item.Number, First: Coordinates(item.series, first: true),
                Tail: Coordinates(item.series, first: false)))
            .Where(item => item.First != null && item.Tail != null).ToArray();
        if (completed.Length == 0)
        {
            Place(new TextBlock { Text = "No setting completed every verified repeat. See the results below." }, 15, 15);
            return;
        }
        const double left = 48, top = 29;
        var right = width - 30;
        var bottom = height - 43;
        var xMax = 1.12 * completed.Max(item => Math.Max(item.First!.Value.X, item.Tail!.Value.X));
        var yMax = 1.14 * completed.Max(item => Math.Max(item.First!.Value.Y, item.Tail!.Value.Y));
        if (compare) xMax = yMax = Math.Max(xMax, yMax);
        Label(left, 7, burst ? "Task response, p95 (ms)" : compare ? $"{_report.MultiWorkers} workers (GiB/J)" : "SHA-256 throughput (GiB/s)");
        Label(left + (right - left) / 2, height - 20, burst ? "CPU package energy per task (mJ)"
            : compare ? "One worker (GiB/J)" : "CPU package power (W)", center: true);
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4.0;
            var x = left + (right - left) * fraction;
            var y = bottom - (bottom - top) * fraction;
            DrawLine(x, top, x, bottom, Brushes.Gainsboro);
            DrawLine(left, y, right, y, Brushes.Gainsboro);
            Label(x, bottom + 4, (xMax * fraction).ToString(compare ? "0.##" : "0.#"), center: true);
            Label(left - 7, y - 8, (yMax * fraction).ToString(compare ? "0.##" : "0.#"), rightAligned: true);
        }
        if (compare) DrawLine(left, bottom, right, top, Brushes.SlateGray, .5);

        var plotPoints = completed.Select(item => (item.series, item.Number, From: Map(item.First!.Value), To: Map(item.Tail!.Value))).ToArray();
        if (allCore)
            foreach (var item in plotPoints)
                DrawLine(item.From.X, item.From.Y, item.To.X, item.To.Y, Color(item.series.Plan), .7);
        foreach (var item in plotPoints)
        {
            var nearby = plotPoints.Where(other => (item.To - other.To).Length <= 14 || (item.To - other.From).Length <= 14 ||
                (item.From - other.From).Length <= 14 || (item.From - other.To).Length <= 14);
            var tooltip = string.Join(Environment.NewLine + Environment.NewLine, nearby.Select(other =>
                $"{other.Number}. {other.series.Plan.Label} ({Valid(other.series)}/{other.series.Expected} valid)\n" +
                (_view switch
                {
                    View.Bursts => $"{BurstEnergy(other.series)} | {BurstLatency(other.series)}",
                    View.SingleThread => $"{Format(other.series.Single)} | {Efficiency(other.series.Single)}",
                    View.MultiThread => $"{Format(other.series.Multi)} | {Efficiency(other.series.Multi)}",
                    View.ThreadEfficiency => $"One worker: {Efficiency(other.series.Single)}\n{_report.MultiWorkers} workers: {Efficiency(other.series.Multi)}",
                    _ => $"First 10 s: {Format(other.series.First)}\nFinal 10 s: {Format(other.series.Tail)} | {Efficiency(other.series.Tail)}",
                })));
            if (allCore) Marker(item.From, item.series.Plan, filled: false, tooltip);
            Marker(item.To, item.series.Plan, filled: true, tooltip);
        }
        var occupied = new List<Rect>();
        foreach (var item in plotPoints.OrderByDescending(item => item.To.X))
        {
            var offsets = new (int X, int Y)[] { (8, -16), (8, 5), (-22, -16), (-22, 5), (8, -31), (-22, -31), (8, 19) };
            foreach (var offset in offsets)
            {
                var rect = new Rect(item.To.X + offset.X, item.To.Y + offset.Y, 16, 13);
                if (rect.Left < left || rect.Top < top || rect.Right > width - 5 || rect.Bottom > bottom ||
                    occupied.Any(other => other.IntersectsWith(rect)) ||
                    plotPoints.Any(other => HitsMarker(rect, other.To) || HitsMarker(rect, other.From))) continue;
                occupied.Add(rect);
                Label(rect.X, rect.Y, item.Number.ToString());
                break;
            }
        }

        static bool HitsMarker(Rect rect, Point point) =>
            rect.IntersectsWith(new Rect(point.X - 4, point.Y - 4, 8, 8));

        Point? Coordinates(QuickSeries item, bool first)
        {
            if (burst) return item.BurstMillijoules is double energy && item.BurstP95Ms is double response ? new(energy, response) : null;
            if (compare) return item.Single?.GiBPerJoule is double one && item.Multi?.GiBPerJoule is double many ? new(one, many) : null;
            var point = allCore ? (first ? item.First : item.Tail) : _view == View.MultiThread ? item.Multi : item.Single;
            return point is { } p ? new(p.Watts, p.Throughput) : null;
        }

        Point Map(Point p) => new(left + (right - left) * p.X / xMax, bottom - (bottom - top) * p.Y / yMax);

        void DrawLine(double x1, double y1, double x2, double y2, Brush color, double opacity = 1) =>
            Plot.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = color, Opacity = opacity, IsHitTestVisible = false });

    }

    private static string BurstEnergy(QuickSeries item) => item.BurstMillijoules is double energy ? $"{energy:F0} mJ/task" : "Unavailable";

    private static string BurstLatency(QuickSeries item) => item.BurstP95Ms is double response ? $"{response:F1} ms p95" : "Unavailable";

    private void RenderIdle(double width, double height)
    {
        const double left = 39, top = 28;
        var available = _series.Where(item => item.IdleValid == item.Expected && item.IdleWatts.HasValue).ToArray();
        if (available.Length == 0)
        {
            Label(left, top, "No setting completed every idle repeat.");
            return;
        }
        var scale = available.Max(item => item.IdleWatts!.Value) * 1.18;
        var pitch = (height - top - 8) / _series.Length;
        Label(left, 7, "Idle CPU package (W)");
        for (var i = 0; i < _series.Length; i++)
        {
            var item = _series[i];
            var y = top + i * pitch;
            Label(left - 7, y + 1, (i + 1).ToString(), rightAligned: true);
            if (item.IdleValid != item.Expected || item.IdleWatts is not { } watts) continue;
            var length = (width - left - 74) * watts / scale;
            Place(new Rectangle { Width = length, Height = Math.Min(pitch - 4, 13), Fill = Color(item.Plan),
                Opacity = item.IdleBusyRuns > 0 ? .55 : .9,
                ToolTip = $"{item.Plan.Label}\nCPU package: {Watts(watts)} | Battery: {Watts(item.IdleBatteryWatts)}\n" +
                    $"Average CPU busy: {item.IdleBusyPercent:F1}% ({item.IdleBusyRuns} busy or unverified repeats)"
            }, left, y + 3);
            Label(left + length + 6, y + 1, Watts(watts) + (item.IdleBusyRuns > 0 ? " *" : ""));
        }
    }

    private void Label(double x, double y, string text, bool center = false, bool rightAligned = false)
    {
        var label = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.DimGray, IsHitTestVisible = false };
        label.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        Place(label, x - label.DesiredSize.Width * (center ? .5 : rightAligned ? 1 : 0), y);
    }

    private static Brush Color(QuickPlan plan) =>
        plan.Preset == null ? Brushes.DarkSlateGray : plan.QuietFan ? Brushes.DarkGoldenrod : Brushes.RoyalBlue;

    private void Marker(Point at, QuickPlan plan, bool filled, string tooltip)
    {
        Shape shape = plan.Preset == null ? new Polygon { Points = [new(4.5, 0), new(9, 4.5), new(4.5, 9), new(0, 4.5)] }
            : plan.QuietFan ? new Rectangle() : new Ellipse();
        shape.Width = shape.Height = 9;
        shape.Stroke = Color(plan);
        shape.StrokeThickness = 1.5;
        shape.Fill = filled ? Color(plan) : Brushes.White;
        shape.ToolTip = tooltip;
        Place(shape, at.X - 4.5, at.Y - 4.5);
    }

    private void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        Plot.Children.Add(element);
    }

    private void ReportButton_OnClick(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_reportFolder) { UseShellExecute = true });
}
