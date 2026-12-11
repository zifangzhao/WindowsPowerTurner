using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AutoResearch.PowerTuner.Models;
using AutoResearch.PowerTuner.Services;
using Forms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;

namespace AutoResearch.PowerTuner;

public partial class MainWindow : Window
{
    private const int WmHotKey = 0x0312;
    private const int WmPowerBroadcast = 0x0218;
    private const int PowerSettingChange = 0x8013;
    private const int PowerSuspend = 0x0004;
    private const int PowerResume = 0x0012;
    private static readonly Guid SessionDisplayStatus = new("2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkF1 = 0x70;
    private const uint VkF2 = 0x71;
    private const uint VkF3 = 0x72;
    private const uint VkF4 = 0x73;
    private const int HotkeyHighPerformance = 1;
    private const int HotkeyBalanced = 2;
    private const int HotkeyPowerSaving = 3;
    private const int HotkeyFanControl = 4;
    private const int HotkeyEnableTablet = 5;
    private const int HotkeyDisableTablet = 6;
    private const int HotkeyEnablePeripherals = 7;
    private const int HotkeyRestorePeripherals = 8;
    private const string EnableTabletShortcut = "Alt+Shift+1";
    private const string DisableTabletShortcut = "Alt+Shift+2";
    private const string EnablePeripheralShortcut = "Alt+Shift+3";
    private const string RestorePeripheralShortcut = "Alt+Shift+4";
    private static readonly string ReleaseVersion = typeof(MainWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "unknown";

    private readonly StartupRequest _startupRequest;
    private readonly SettingsService _settingsService;
    private readonly AppLogger _logger;
    private readonly WindowsPowerService _powerService;
    private readonly AdminRelaunchService _adminService;
    private readonly StartupService _startupService;
    private readonly DispatcherTimer _automationTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _powerSavingPolicyTimer;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _batteryTrayItem;
    private readonly Forms.ToolStripMenuItem _smartChargeStatusItem;
    private readonly Forms.ToolStripMenuItem _smartChargeToggleItem = new("Enable Smart Charge") { Enabled = false };
    private readonly Forms.ToolStripMenuItem _fanControlTrayItem;
    private readonly Forms.ToolStripMenuItem _autoEfficiencyTrayItem;
    private readonly Forms.ToolStripMenuItem _tabletModeTrayMenu = new("Tablet Mode");
    private readonly Forms.ToolStripMenuItem _packagePowerTrayItem = new("CPU package: sampling...") { Enabled = false };
    private readonly PackagePowerSampler _packagePower = new();
    private Icon? _trayIcon;
    private (string Text, string? Tier, bool Quiet, bool ShowsTime, bool PluggedIn)? _trayIconState;
    private BatteryEstimate? _lastBatteryEstimate;
    private double? _packageWatts;
    private long? _lastBatteryCarePoll;
    private bool _smartChargeEnabled;
    private long _lastTabletPoll;
    private IntPtr _displayRegistration;
    private string? _pendingPowerSavingScheme;

    private AppSettings _settings;
    private string? _currentProfileKey;
    private bool _isHiddenToTray;
    private bool _allowClose;
    private bool _hotkeysRegistered;
    private bool _tabletModeBusy;
    private bool _peripheralPowerBusy;
    private int _peripheralPlanRevision;
    private int _peripheralDeviceRevision;
    private bool _calibrationActive;
    private bool _cpuEditorOpen;
    private bool _displayOff;
    private readonly Dictionary<int, string> _handledEfficiencyProcesses = [];

    public MainWindow(
        StartupRequest startupRequest,
        SettingsService settingsService,
        AppLogger logger,
        WindowsPowerService powerService,
        AdminRelaunchService adminService,
        StartupService startupService)
    {
        _startupRequest = startupRequest;
        _settingsService = settingsService;
        _logger = logger;
        _powerService = powerService;
        _adminService = adminService;
        _startupService = startupService;
        _settings = settingsService.Load();

        InitializeComponent();
        Title = $"{Title} {ReleaseVersion}";

        _automationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _automationTimer.Tick += AutomationTimer_OnTick;

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(30),
        };
        _statusTimer.Tick += StatusTimer_OnTick;

        _powerSavingPolicyTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _powerSavingPolicyTimer.Tick += PowerSavingPolicyTimer_OnTick;

        (_batteryTrayItem, _smartChargeStatusItem, _fanControlTrayItem, _autoEfficiencyTrayItem, var trayMenu) = BuildTrayMenu();
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = true,
            Text = "Windows Power Turner",
            ContextMenuStrip = trayMenu,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowFromTray();
        trayMenu.Opening += (_, _) => RefreshTabletModeState();

        Loaded += MainWindow_OnLoaded;
        SourceInitialized += MainWindow_OnSourceInitialized;
        StateChanged += MainWindow_OnStateChanged;
        Closing += MainWindow_OnClosing;

        _logger.MessageLogged += Logger_OnMessageLogged;
        InitializeUiFromSettings();
        UpdateAdminLabel();
        RefreshScheme();
    }

    private void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        _logger.Info($"Windows Power Turner {ReleaseVersion} started.");
        _logger.Info($"Settings path: {_settingsService.SettingsPath}");
        _logger.Info($"Log path: {_logger.LogPath}");
        MigrateLegacyStartupRegistration();
        ApplyStartupRequest();
        UpdateAutomationTimer();
        RefreshBatteryStatus();
        RefreshTabletModeState();
        if (!_displayOff) _statusTimer.Start();

        if (_startupRequest.StartMinimized)
        {
            HideToTray();
        }
        else
        {
            _ = RefreshPeripheralPowerStatusAsync();
        }
    }

    private void MainWindow_OnSourceInitialized(object? sender, EventArgs e)
    {
        RegisterGlobalHotkeys();
    }

    private void InitializeUiFromSettings()
    {
        WatchlistBox.Text = NormalizeWatchlistForEditor(_settings.Watchlist);
        ModeText.Text = "Mode: idle";
        CpuCapText.Text = "CPU policy: not applied";
        BatteryEstimateText.Text = "Battery: checking...";
        PowerSourceText.Text = "Power source: unknown";
        PackagePowerText.Text = _packagePowerTrayItem.Text;
        PowerTelemetryCheckBox.IsChecked = _settings.PowerTelemetryEnabled;
        RefreshPowerTelemetryVisibility();
        RefreshFanControlState();
        RefreshEfficiencyState();
        RefreshStartupState();
    }

    private void ApplyStartupRequest()
    {
        if (!string.IsNullOrWhiteSpace(_startupRequest.Watchlist))
        {
            var normalizedWatchlist = NormalizeWatchlistForEditor(_startupRequest.Watchlist);
            WatchlistBox.Text = normalizedWatchlist;
            _settings.Watchlist = normalizedWatchlist;
        }

        if (_startupRequest.QuietFan)
        {
            _settings.QuietFan = true;
        }

        if (_startupRequest.EnableEfficiency)
        {
            EnableEfficiencyInternal();
        }

        SaveSettings();
        RefreshFanControlState();
        RefreshEfficiencyState();
        RefreshStartupState();

        if (!string.IsNullOrWhiteSpace(_startupRequest.TierKey) &&
            PowerProfileCatalog.DefaultTiers.TryGetValue(_startupRequest.TierKey, out var baseTier))
        {
            ApplyTierInternal(baseTier);
        }
    }

    private (
        Forms.ToolStripMenuItem BatteryTrayItem,
        Forms.ToolStripMenuItem SmartChargeStatusItem,
        Forms.ToolStripMenuItem FanControlStatusItem,
        Forms.ToolStripMenuItem AutoEfficiencyStatusItem,
        Forms.ContextMenuStrip Menu) BuildTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        var batteryTrayItem = new Forms.ToolStripMenuItem("Battery: checking...")
        {
            Enabled = false,
        };
        var smartChargeStatusItem = new Forms.ToolStripMenuItem("Smart Charge: checking...")
        {
            Enabled = false,
        };
        var fanControlStatusItem = new Forms.ToolStripMenuItem("Fan control: normal")
        {
            Enabled = false,
        };
        var autoEfficiencyStatusItem = new Forms.ToolStripMenuItem("Auto efficiency: off")
        {
            Enabled = false,
        };
        var batteryCareMenu = new Forms.ToolStripMenuItem("Battery Care");
        var powerPlansMenu = new Forms.ToolStripMenuItem("Power Plans");
        var fanControlMenu = new Forms.ToolStripMenuItem("Fan Control");
        var autoEfficiencyMenu = new Forms.ToolStripMenuItem("Auto Efficiency");

        powerPlansMenu.DropDownItems.Add(PowerProfileCatalog.DefaultTiers["high"].Label, null, (_, _) => Dispatcher.Invoke(() => ApplyTierFromTray("high")));
        powerPlansMenu.DropDownItems.Add(PowerProfileCatalog.DefaultTiers["mid"].Label, null, (_, _) => Dispatcher.Invoke(() => ApplyTierFromTray("mid")));
        powerPlansMenu.DropDownItems.Add(PowerProfileCatalog.DefaultTiers["low"].Label, null, (_, _) => Dispatcher.Invoke(() => ApplyTierFromTray("low")));

        fanControlMenu.DropDownItems.Add(fanControlStatusItem);
        fanControlMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        fanControlMenu.DropDownItems.Add("Enable Quiet Fan", null, (_, _) => Dispatcher.Invoke(() => SetQuietFan(true)));
        fanControlMenu.DropDownItems.Add("Disable Quiet Fan", null, (_, _) => Dispatcher.Invoke(() => SetQuietFan(false)));

        autoEfficiencyMenu.DropDownItems.Add(autoEfficiencyStatusItem);
        autoEfficiencyMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        autoEfficiencyMenu.DropDownItems.Add("Enable Auto Efficiency", null, (_, _) => Dispatcher.Invoke(() => EnableEfficiencyFromTray()));
        autoEfficiencyMenu.DropDownItems.Add("Disable Auto Efficiency", null, (_, _) => Dispatcher.Invoke(DisableEfficiencyInternal));
        autoEfficiencyMenu.DropDownItems.Add("Open App To Edit Watchlist", null, (_, _) => Dispatcher.Invoke(ShowFromTray));

        batteryCareMenu.DropDownItems.Add(smartChargeStatusItem);
        batteryCareMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        _smartChargeToggleItem.Click += (_, _) => Dispatcher.Invoke(ToggleSmartCharge);
        batteryCareMenu.DropDownItems.Add(_smartChargeToggleItem);
        batteryCareMenu.DropDownItems.Add("Refresh Battery Care Status", null, (_, _) => Dispatcher.Invoke(() => RefreshBatteryStatus()));

        _tabletModeTrayMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Enable Tablet Mode", null,
            async (_, _) => await Dispatcher.Invoke(() => SetTabletModeAsync(true)))
        {
            ShortcutKeyDisplayString = EnableTabletShortcut,
        });
        _tabletModeTrayMenu.DropDownItems.Add(new Forms.ToolStripMenuItem("Disable Tablet Mode", null,
            async (_, _) => await Dispatcher.Invoke(() => SetTabletModeAsync(false)))
        {
            ShortcutKeyDisplayString = DisableTabletShortcut,
        });
        menu.Items.Add(batteryTrayItem);
        menu.Items.Add(_packagePowerTrayItem);
        menu.Items.Add(powerPlansMenu);
        menu.Items.Add(fanControlMenu);
        menu.Items.Add(autoEfficiencyMenu);
        menu.Items.Add(batteryCareMenu);
        menu.Items.Add(_tabletModeTrayMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Open", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("Stop", null, (_, _) => Dispatcher.Invoke(StopAutomation));
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        return (batteryTrayItem, smartChargeStatusItem, fanControlStatusItem, autoEfficiencyStatusItem, menu);
    }

    private void ApplyTierFromTray(string key)
    {
        if (PowerProfileCatalog.DefaultTiers.TryGetValue(key, out var tier))
        {
            ApplyTierWithAdminGuard(tier);
        }
    }

    private void UpdateAdminLabel()
    {
        PrivilegesText.Text = _adminService.IsAdministrator()
            ? "Privileges: administrator"
            : "Privileges: standard user";
    }

    private void RefreshFanControlState()
    {
        var text = _settings.QuietFan ? "Fan control: quiet" : "Fan control: normal";
        FanControlText.Text = text;
        _fanControlTrayItem.Text = text;
        HighPolicyText.Text = PowerProfileCatalog.Resolve("high", _settings.QuietFan, _settings.CpuPlans).PolicySummary;
        MidPolicyText.Text = PowerProfileCatalog.Resolve("mid", _settings.QuietFan, _settings.CpuPlans).PolicySummary;
        LowPolicyText.Text = PowerProfileCatalog.Resolve("low", _settings.QuietFan, _settings.CpuPlans).PolicySummary;
    }

    private void RefreshEfficiencyState()
    {
        var text = _settings.EfficiencyEnabled
            ? $"Efficiency rules: {FormatWatchlist(_settings.Watchlist)}"
            : "Efficiency rules: off";
        EfficiencyRulesText.Text = text;
        _autoEfficiencyTrayItem.Text = _settings.EfficiencyEnabled
            ? $"Auto efficiency: {FormatWatchlist(_settings.Watchlist)}"
            : "Auto efficiency: off";
    }

    private void RefreshStartupState()
    {
        _settings.LaunchAtStartup = _startupService.IsEnabled();
        StartupText.Text = _settings.LaunchAtStartup ? "Startup: on" : "Startup: off";
    }

    private void RefreshPowerTelemetryVisibility()
    {
        var enabled = _settings.PowerTelemetryEnabled;
        BatteryRateText.Visibility = PackagePowerText.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _packagePowerTrayItem.Available = enabled;
    }

    private static string GetTierLabel(string? key)
    {
        if (!string.IsNullOrWhiteSpace(key) && PowerProfileCatalog.DefaultTiers.TryGetValue(key, out var tier))
        {
            return tier.Label;
        }

        return key ?? "Unknown";
    }

    private void RefreshScheme(bool checkPowerSaving = true)
    {
        try
        {
            var scheme = _powerService.GetActiveScheme();
            SchemeText.Text = $"Scheme: {scheme.Name}";
            if (scheme.Name.Equals(WindowsPowerService.ManagedSchemeName, StringComparison.OrdinalIgnoreCase) &&
                _settings.LastTierKey is string key && PowerProfileCatalog.DefaultTiers.TryGetValue(key, out var tier))
            {
                ShowAppliedTier(LastAppliedCpuPlan(tier.Key));
                if (checkPowerSaving) SchedulePowerSavingPolicyCheck(scheme, tier);
            }
            else
            {
                _powerSavingPolicyTimer.Stop();
                _pendingPowerSavingScheme = null;
                _currentProfileKey = null;
                ModeText.Text = "Mode: idle";
                CpuCapText.Text = "CPU policy: not applied";
            }
        }
        catch (Exception ex)
        {
            SchemeText.Text = "Scheme: unavailable";
            _logger.Info($"Could not read active power scheme: {ex.Message}");
        }
    }

    private void RefreshBatteryStatus(bool forceBatteryCare = true)
    {
        var telemetry = _settings.PowerTelemetryEnabled;
        var estimate = _powerService.GetBatteryEstimate(includeBatteryPower: telemetry);
        _packageWatts = telemetry && !_displayOff ? _packagePower.Sample() : null;
        UpdateStatusRefreshInterval(estimate);
        BatteryEstimateText.Text = $"Battery: {estimate.Summary}";
        PowerSourceText.Text = estimate.IsOnAcPower switch
        {
            true => "Power source: AC",
            false => "Power source: battery",
            null => "Power source: unknown",
        };
        BatteryRateText.Text = estimate.BatteryRateWatts is double watts
            ? FormatBatteryRateText(watts)
            : "Battery power: unavailable";
        PackagePowerText.Text = _packagePowerTrayItem.Text = _displayOff ? "CPU package: paused"
            : _packageWatts is double packageWatts
            ? $"CPU package: {packageWatts:0.0} W"
            : _packagePower.IsAvailable ? "CPU package: sampling..." : "CPU package: unavailable";
        _batteryTrayItem.Text = $"Battery: {estimate.Summary}";

        if (forceBatteryCare || _lastBatteryCarePoll is not long previous ||
            estimate.IsOnAcPower != _lastBatteryEstimate?.IsOnAcPower ||
            Stopwatch.GetElapsedTime(previous) >= TimeSpan.FromMinutes(3))
        {
            RefreshBatteryCare();
        }

        _lastBatteryEstimate = estimate;
        RefreshTrayMode();
    }

    private void RefreshBatteryCare()
    {
        var batteryCare = _powerService.GetLenovoBatteryCareStatus();
        _lastBatteryCarePoll = Stopwatch.GetTimestamp();
        BatteryCareDetailsText.Text = _smartChargeStatusItem.Text = batteryCare.SmartChargeText;
        _smartChargeEnabled = batteryCare.SmartChargeEnabled;
        SmartChargeButton.Content = _smartChargeToggleItem.Text = _smartChargeEnabled ? "Disable Smart Charge" : "Enable Smart Charge";
        SmartChargeButton.IsEnabled = _smartChargeToggleItem.Enabled = batteryCare.IsAvailable && batteryCare.SmartChargeSupported;
    }

    private void UpdateStatusRefreshInterval(BatteryEstimate estimate)
    {
        var desiredInterval = estimate.IsCharging && estimate.RemainingTime is not null
            ? TimeSpan.FromSeconds(5)
            : estimate.RemainingTime is not null
                ? TimeSpan.FromSeconds(15)
                : TimeSpan.FromSeconds(30);

        if (_statusTimer.Interval != desiredInterval)
        {
            _statusTimer.Interval = desiredInterval;
        }
    }

    private void ApplyTierWithAdminGuard(PowerTier baseTier)
    {
        if (_cpuEditorOpen || _calibrationActive || _peripheralPowerBusy) return;
        var result = _adminService.EnsureAdministrator(this, "Applying power tiers", BuildStartupRequest(baseTier.Key));
        if (result == AdminPromptResult.Relaunching)
        {
            _allowClose = true;
            Close();
            return;
        }

        if (result != AdminPromptResult.Proceed)
        {
            return;
        }

        ApplyTierInternal(baseTier);
    }

    private void ApplyTierInternal(PowerTier baseTier, bool? quietFan = null)
    {
        if (_cpuEditorOpen || _calibrationActive || _peripheralPowerBusy) return;
        _powerSavingPolicyTimer.Stop();
        var useQuiet = quietFan ?? _settings.QuietFan;
        try
        {
            var tier = PowerProfileCatalog.Resolve(baseTier.Key, useQuiet, _settings.CpuPlans);
            var scheme = _powerService.ApplyResolvedTier(tier, useQuiet);
            _settings.LastTierKey = baseTier.Key;
            _settings.QuietFan = useQuiet;
            _settings.LastAppliedCpuPlan = tier;
            SchemeText.Text = $"Scheme: {scheme.Name}";
            ShowAppliedTier(tier);
            SchedulePowerSavingPolicyCheck(scheme, baseTier);
            RefreshFanControlState();
            if (IsVisible) _ = RefreshPeripheralPowerStatusAsync(scheme);
            SaveSettings();
            _logger.Info($"{ModeText.Text}; {CpuCapText.Text}.");
            UpdateAutomationTimer();
            RefreshTrayMode();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Power Configuration Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            _logger.Info($"Failed to apply {baseTier.Label}: {ex.Message}");
        }
    }

    private async void EnablePeripheralButton_OnClick(object sender, RoutedEventArgs e) =>
        await ChangePeripheralPowerFromButtonAsync(sender, PeripheralPowerAction.Enable);

    private async void DisablePeripheralButton_OnClick(object sender, RoutedEventArgs e) =>
        await ChangePeripheralPowerFromButtonAsync(sender, PeripheralPowerAction.Disable);

    private async void RestorePeripheralButton_OnClick(object sender, RoutedEventArgs e) =>
        await ChangePeripheralPowerFromButtonAsync(sender, PeripheralPowerAction.Restore);

    private Task ChangePeripheralPowerFromButtonAsync(object sender, PeripheralPowerAction action) =>
        sender is FrameworkElement { Tag: string tag } && Enum.TryParse<PeripheralDevice>(tag, out var device)
            ? ChangePeripheralPowerAsync(device, action) : Task.CompletedTask;

    private async Task ChangePeripheralPowerAsync(PeripheralDevice device, PeripheralPowerAction action)
    {
        if (_allowClose || _calibrationActive || _cpuEditorOpen || _peripheralPowerBusy) return;
        _peripheralPowerBusy = true;
        PeripheralPowerPanel.IsEnabled = false;
        PeripheralPowerText.Text = action switch
        {
            PeripheralPowerAction.Enable => "Enabling peripheral savings...",
            PeripheralPowerAction.Disable => "Disabling peripheral savings...",
            _ => "Restoring saved peripheral settings...",
        };
        var messages = new List<string>();
        try
        {
            await Task.Run(() => _powerService.SetPeripheralPower(device, action,
                () => Dispatcher.Invoke(() => ConfirmWifiRestart(action == PeripheralPowerAction.Enable)), messages.Add));
        }
        catch (Exception ex)
        {
            messages.Add($"Could not finish updating peripheral power: {ex.Message}");
        }
        finally
        {
            if (IsVisible) _ = RefreshPeripheralPowerStatusAsync();
            _peripheralPowerBusy = false;
            PeripheralPowerPanel.IsEnabled = true;
        }
        PeripheralPowerText.Text = string.Join(Environment.NewLine, messages);
        foreach (var message in messages) _logger.Info(message);
        if (_isHiddenToTray)
            _notifyIcon.ShowBalloonTip(2000, "Peripheral Power", "Action finished. Open Turner to check the results.", Forms.ToolTipIcon.Info);
    }

    private async Task RefreshPeripheralPowerStatusAsync(PowerSchemeInfo? appliedPlan = null)
    {
        var revision = ++_peripheralPlanRevision;
        if (appliedPlan == null) _peripheralDeviceRevision = revision;
        var (plan, devices) = await Task.Run(() => _powerService.ReadPeripheralPowerPlan(appliedPlan));
        if (_allowClose) return;
        if (revision == _peripheralPlanRevision)
        {
            PeripheralPlanText.Text = plan;
            SetStatus(GpuPeripheralStatus, devices[PeripheralDevice.Gpu]);
            SetStatus(NvmePeripheralStatus, devices[PeripheralDevice.Nvme]);
            SetStatus(UsbPeripheralStatus, devices[PeripheralDevice.Usb]);
            SetStatus(WifiPeripheralStatus, devices[PeripheralDevice.Wifi]);
        }
        if (appliedPlan != null || revision != _peripheralDeviceRevision || _calibrationActive) return;

        var brightness = await Task.Run(() => WindowsPowerService.ReadPeripheralDeviceStatus(PeripheralDevice.Brightness));
        if (_allowClose || revision != _peripheralDeviceRevision) return;
        SetStatus(BrightnessPeripheralStatus, brightness);
        if (_calibrationActive) return;
        var transmit = await Task.Run(() => WindowsPowerService.ReadPeripheralDeviceStatus(PeripheralDevice.WifiTransmit));
        if (!_allowClose && revision == _peripheralDeviceRevision)
            SetStatus(WifiTransmitPeripheralStatus, transmit);

        static void SetStatus(System.Windows.Controls.TextBlock label, PeripheralStatus status)
        {
            label.Text = status.HasBackup ? status.Text + "\nBackup saved" : status.Text;
            label.ToolTip = status.Detail;
        }
    }

    private bool ConfirmWifiRestart(bool powerSaving)
    {
        var change = powerSaving ? "lower the Wi-Fi transmit power" : "restore the previous Wi-Fi transmit power";
        var message = $"Do you want to {change}? This can briefly disconnect Wi-Fi.\n\n" +
            "Choose No to leave transmit power unchanged. Other peripheral settings still apply.";
        const string title = "Wi-Fi Adapter Restart";
        return (IsVisible
            ? MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)) ==
            MessageBoxResult.Yes;
    }

    private void SchedulePowerSavingPolicyCheck(PowerSchemeInfo scheme, PowerTier tier)
    {
        _powerSavingPolicyTimer.Stop();
        _pendingPowerSavingScheme = tier.Key == "low" ? scheme.Guid : null;
        if (_pendingPowerSavingScheme != null) _powerSavingPolicyTimer.Start();
    }

    private void PowerSavingPolicyTimer_OnTick(object? sender, EventArgs e)
    {
        _powerSavingPolicyTimer.Stop();
        if (_calibrationActive || _currentProfileKey != "low" || _pendingPowerSavingScheme is not string scheme) return;
        _pendingPowerSavingScheme = null;
        try
        {
            if (_powerService.ReconcileResolvedPowerSavingCpuPolicy(scheme, LastAppliedCpuPlan("low"), _settings.QuietFan))
                _logger.Info("Restored Power Saving CPU settings after the Windows power-mode transition.");
        }
        catch (Exception error)
        {
            _logger.Info($"Could not recheck Power Saving CPU settings: {error.Message}");
        }
    }

    private void ShowAppliedTier(PowerTier selected)
    {
        _currentProfileKey = selected.Key;
        ModeText.Text = _settings.QuietFan ? $"Mode: {selected.Label} + Quiet Fan" : $"Mode: {selected.Label}";
        if (selected.Key == "low" && !_settings.QuietFan && selected.Overlay == PowerOverlay.Balanced)
            ModeText.Text += " (Windows Balanced)";
        CpuCapText.Text = $"CPU policy: {selected.PolicySummary}";
    }

    private PowerTier LastAppliedCpuPlan(string key)
    {
        var fallback = PowerProfileCatalog.Resolve(key, _settings.QuietFan, null);
        var previous = _settings.LastAppliedCpuPlan;
        return previous?.Key == key && PowerProfileCatalog.IsValid(previous)
            ? previous with { Label = fallback.Label, Overlay = PowerProfileCatalog.SavedMode(fallback, previous), ConsolidateCores = fallback.ConsolidateCores }
            : fallback;
    }

    private void EnableEfficiencyInternal()
    {
        var watchlist = ParseWatchlist();
        if (watchlist.Count == 0)
        {
            MessageBox.Show(this, "Enter one or more process names such as Discord.exe.", "No Apps Listed", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _settings.EfficiencyEnabled = true;
        _settings.Watchlist = NormalizeWatchlistForStorage(WatchlistBox.Text);
        ReconcileEfficiencyAssignments(watchlist);
        SaveSettings();
        RefreshEfficiencyState();
        _logger.Info($"Auto efficiency mode enabled for: {string.Join(", ", watchlist.OrderBy(item => item))}.");
        UpdateAutomationTimer();
        ApplyEfficiencyRules();
    }

    private void DisableEfficiencyInternal()
    {
        RestoreManagedEfficiencyProcesses();
        _settings.EfficiencyEnabled = false;
        SaveSettings();
        RefreshEfficiencyState();
        _logger.Info("Auto efficiency mode disabled.");
        UpdateAutomationTimer();
    }

    private void ApplyEfficiencyRules()
    {
        if (!_settings.EfficiencyEnabled)
        {
            return;
        }

        var watchlist = ParseWatchlist();
        if (watchlist.Count == 0)
        {
            return;
        }

        foreach (var (pid, name) in _powerService.ListProcesses())
        {
            if (!watchlist.Contains(name) || _handledEfficiencyProcesses.ContainsKey(pid))
            {
                continue;
            }

            try
            {
                _powerService.EnableEfficiencyMode(pid);
                _handledEfficiencyProcesses[pid] = name;
                _logger.Info($"Enabled efficiency mode for {name} ({pid}).");
            }
            catch (Exception ex)
            {
                _logger.Info($"Could not set efficiency mode for {name} ({pid}): {ex.Message}");
            }
        }
    }

    private void ReconcileEfficiencyAssignments(IReadOnlySet<string> watchlist)
    {
        if (_handledEfficiencyProcesses.Count == 0)
        {
            return;
        }

        Dictionary<int, string> currentProcesses;
        try
        {
            currentProcesses = _powerService.ListProcesses()
                .ToDictionary(item => item.Pid, item => item.Name);
        }
        catch (Exception ex)
        {
            _logger.Info($"Could not scan processes for efficiency mode cleanup: {ex.Message}");
            return;
        }

        foreach (var (pid, expectedName) in _handledEfficiencyProcesses.ToArray())
        {
            if (!currentProcesses.TryGetValue(pid, out var currentName) ||
                !string.Equals(currentName, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                _handledEfficiencyProcesses.Remove(pid);
                continue;
            }

            if (watchlist.Contains(currentName))
            {
                continue;
            }

            try
            {
                _powerService.DisableEfficiencyMode(pid);
                _logger.Info($"Restored normal mode for {currentName} ({pid}).");
            }
            catch (Exception ex)
            {
                _logger.Info($"Could not restore normal mode for {currentName} ({pid}): {ex.Message}");
            }
            finally
            {
                _handledEfficiencyProcesses.Remove(pid);
            }
        }
    }

    private void RestoreManagedEfficiencyProcesses() => ReconcileEfficiencyAssignments(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    private void UpdateAutomationTimer()
    {
        if (_settings.EfficiencyEnabled && ParseWatchlist().Count != 0)
        {
            var interval = TimeSpan.FromSeconds(_displayOff ? 60 : _currentProfileKey == "low" || _isHiddenToTray ? 30 : 5);
            if (_automationTimer.Interval != interval) _automationTimer.Interval = interval;
            if (!_automationTimer.IsEnabled)
            {
                _automationTimer.Start();
            }

            return;
        }

        _automationTimer.Stop();
    }

    private void SaveSettings()
    {
        _settings.Watchlist = NormalizeWatchlistForStorage(WatchlistBox.Text);
        _settingsService.Save(_settings);
    }

    private StartupRequest BuildStartupRequest(string? tierKey = null)
    {
        return new StartupRequest(
            tierKey,
            _settings.EfficiencyEnabled,
            NormalizeWatchlistForStorage(WatchlistBox.Text),
            _settings.QuietFan,
            _isHiddenToTray);
    }

    private HashSet<string> ParseWatchlist()
    {
        return WatchlistBox.Text
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string FormatWatchlist(string watchlist)
    {
        var items = watchlist
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length == 0 ? "off" : string.Join(", ", items);
    }

    private static string NormalizeWatchlistForEditor(string watchlist)
    {
        var items = watchlist
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(Environment.NewLine, items);
    }

    private static string NormalizeWatchlistForStorage(string watchlist)
    {
        var items = watchlist
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", items);
    }

    private void HideToTray()
    {
        if (_isHiddenToTray)
        {
            return;
        }

        _isHiddenToTray = true;
        Hide();
        UpdateAutomationTimer();
        _notifyIcon.ShowBalloonTip(1800, "Windows Power Turner", "The app is still running in the notification area.", Forms.ToolTipIcon.Info);
        _logger.Info("App hidden to tray. Double-click the tray icon to reopen it.");
    }

    private void RegisterGlobalHotkeys()
    {
        if (_hotkeysRegistered)
        {
            return;
        }

        if (PresentationSource.FromVisual(this) is not HwndSource source)
        {
            return;
        }

        source.AddHook(WndProc);
        _displayRegistration = RegisterPowerSettingNotification(source.Handle, SessionDisplayStatus, 0);
        RegisterHotkey(source.Handle, HotkeyHighPerformance, VkF1, "Ctrl+F1");
        RegisterHotkey(source.Handle, HotkeyBalanced, VkF2, "Ctrl+F2");
        RegisterHotkey(source.Handle, HotkeyPowerSaving, VkF3, "Ctrl+F3");
        RegisterHotkey(source.Handle, HotkeyFanControl, VkF4, "Ctrl+F4");
        const uint modifiers = ModAlt | ModShift | ModNoRepeat;
        if (_powerService.GetTabletModeState().Available)
        {
            var enableRegistered = RegisterHotkey(source.Handle, HotkeyEnableTablet, '1', EnableTabletShortcut, modifiers);
            var disableRegistered = RegisterHotkey(source.Handle, HotkeyDisableTablet, '2', DisableTabletShortcut, modifiers);
            TabletShortcutsText.Text = (enableRegistered, disableRegistered) switch
            {
                (true, true) => $"{EnableTabletShortcut} on  /  {DisableTabletShortcut} off",
                (false, true) => $"{EnableTabletShortcut} unavailable  /  {DisableTabletShortcut} off",
                (true, false) => $"{EnableTabletShortcut} on  /  {DisableTabletShortcut} unavailable",
                _ => "Tablet shortcuts unavailable",
            };
        }
        var enablePeripherals = RegisterHotkey(source.Handle, HotkeyEnablePeripherals, '3', EnablePeripheralShortcut, modifiers);
        var restorePeripherals = RegisterHotkey(source.Handle, HotkeyRestorePeripherals, '4', RestorePeripheralShortcut, modifiers);
        PeripheralShortcutsText.Text = $"{EnablePeripheralShortcut} {(enablePeripherals ? "enable all" : "unavailable")}  /  " +
            $"{RestorePeripheralShortcut} {(restorePeripherals ? "restore all" : "unavailable")}";

        _hotkeysRegistered = true;
    }

    private bool RegisterHotkey(IntPtr handle, int id, uint virtualKey, string label, uint modifiers = ModControl)
    {
        if (!RegisterHotKey(handle, id, modifiers, virtualKey))
        {
            var error = Marshal.GetLastWin32Error();
            _logger.Info($"Could not register global hotkey {label} (error {error}).");
            return false;
        }

        _logger.Info($"Registered global hotkey {label}.");
        return true;
    }

    private void UnregisterGlobalHotkeys()
    {
        if (!_hotkeysRegistered || PresentationSource.FromVisual(this) is not HwndSource source)
        {
            return;
        }

        source.RemoveHook(WndProc);
        if (_displayRegistration != IntPtr.Zero) _ = UnregisterPowerSettingNotification(_displayRegistration);
        UnregisterHotKey(source.Handle, HotkeyHighPerformance);
        UnregisterHotKey(source.Handle, HotkeyBalanced);
        UnregisterHotKey(source.Handle, HotkeyPowerSaving);
        UnregisterHotKey(source.Handle, HotkeyFanControl);
        UnregisterHotKey(source.Handle, HotkeyEnableTablet);
        UnregisterHotKey(source.Handle, HotkeyDisableTablet);
        UnregisterHotKey(source.Handle, HotkeyEnablePeripherals);
        UnregisterHotKey(source.Handle, HotkeyRestorePeripherals);
        _hotkeysRegistered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            HandleGlobalHotkey(wParam.ToInt32());
            handled = true;
        }
        else if (msg == WmPowerBroadcast)
        {
            var powerEvent = wParam.ToInt32();
            if (powerEvent == PowerSettingChange && lParam != IntPtr.Zero &&
                Marshal.PtrToStructure<Guid>(lParam) == SessionDisplayStatus && Marshal.ReadInt32(lParam, 16) == 4)
            {
                var off = Marshal.ReadInt32(lParam, 20) == 0;
                if (off != _displayOff)
                {
                    _displayOff = off;
                    if (off) _packagePower.Dispose();
                    else _packagePower.ResetWindow();
                    if (IsLoaded && !_calibrationActive)
                    {
                        UpdateAutomationTimer();
                        if (off) _statusTimer.Stop();
                        else
                        {
                            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, ResumeStatusSampling);
                        }
                    }
                }
            }
            else if (powerEvent is PowerSuspend or PowerResume)
            {
                _packagePower.Dispose();
                if (powerEvent == PowerResume)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, ResumeStatusSampling);
            }
        }

        return IntPtr.Zero;
    }

    private void ResumeStatusSampling()
    {
        if (!IsLoaded || _allowClose || _displayOff || _calibrationActive) return;
        RefreshBatteryStatus(forceBatteryCare: false);
        _statusTimer.Start();
    }

    private void HandleGlobalHotkey(int id)
    {
        if (_calibrationActive || _cpuEditorOpen || _peripheralPowerBusy) return;
        switch (id)
        {
            case HotkeyHighPerformance:
                _logger.Info("Global hotkey Ctrl+F1 pressed.");
                ApplyTierFromTray("high");
                break;
            case HotkeyBalanced:
                _logger.Info("Global hotkey Ctrl+F2 pressed.");
                ApplyTierFromTray("mid");
                break;
            case HotkeyPowerSaving:
                _logger.Info("Global hotkey Ctrl+F3 pressed.");
                ApplyTierFromTray("low");
                break;
            case HotkeyFanControl:
                _logger.Info("Global hotkey Ctrl+F4 pressed.");
                SetQuietFan(!_settings.QuietFan);
                break;
            case HotkeyEnableTablet:
                _ = SetTabletModeAsync(true);
                break;
            case HotkeyDisableTablet:
                _ = SetTabletModeAsync(false);
                break;
            case HotkeyEnablePeripherals:
                _ = ChangePeripheralPowerAsync(PeripheralDevice.All, PeripheralPowerAction.Enable);
                break;
            case HotkeyRestorePeripherals:
                _ = ChangePeripheralPowerAsync(PeripheralDevice.All, PeripheralPowerAction.Restore);
                break;
        }
    }

    private void ShowFromTray()
    {
        _isHiddenToTray = false;
        Show();
        WindowState = WindowState.Normal;
        Activate();
        UpdateAutomationTimer();
        RefreshBatteryStatus(forceBatteryCare: false);
        RefreshTabletModeState();
        if (!_peripheralPowerBusy) _ = RefreshPeripheralPowerStatusAsync();
    }

    private void StopAutomation()
    {
        RestoreManagedEfficiencyProcesses();
        _settings.EfficiencyEnabled = false;
        SaveSettings();
        RefreshEfficiencyState();
        UpdateAutomationTimer();
        _logger.Info("Automation stopped. The current power plan remains active until you change it.");
        RefreshBatteryStatus();
    }

    private void OpenLogFolder()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = _settingsService.RootPath,
            UseShellExecute = true,
        });
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
    }

    private void Logger_OnMessageLogged(string message)
    {
        Dispatcher.Invoke(() =>
        {
            ActivityLogTextBox.AppendText(message + Environment.NewLine);
            ActivityLogTextBox.ScrollToEnd();
        });
    }

    private void AutomationTimer_OnTick(object? sender, EventArgs e) => ApplyEfficiencyRules();

    private void StatusTimer_OnTick(object? sender, EventArgs e)
    {
        RefreshBatteryStatus(forceBatteryCare: false);
        if (!_isHiddenToTray && Stopwatch.GetElapsedTime(_lastTabletPoll) >= TimeSpan.FromSeconds(30))
            RefreshTabletModeState();
    }

    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            HideToTray();
        }
    }

    private void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_calibrationActive || _cpuEditorOpen)
        {
            _allowClose = false;
            e.Cancel = true;
            return;
        }
        if (_allowClose)
        {
            if (_tabletModeBusy || _peripheralPowerBusy)
            {
                _allowClose = false;
                e.Cancel = true;
                return;
            }

            _automationTimer.Stop();
            _statusTimer.Stop();
            _powerSavingPolicyTimer.Stop();
            _packagePower.Dispose();
            UnregisterGlobalHotkeys();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayIcon?.Dispose();
            _logger.MessageLogged -= Logger_OnMessageLogged;
            return;
        }

        e.Cancel = true;
        HideToTray();
    }

    private void ApplyHighButton_OnClick(object sender, RoutedEventArgs e) =>
        ApplyTierFromTray("high");

    private void ApplyMidButton_OnClick(object sender, RoutedEventArgs e) =>
        ApplyTierFromTray("mid");

    private void ApplyLowButton_OnClick(object sender, RoutedEventArgs e) =>
        ApplyTierFromTray("low");

    private void RefreshStatusButton_OnClick(object sender, RoutedEventArgs e)
    {
        RefreshScheme();
        UpdateAutomationTimer();
        RefreshBatteryStatus();
        RefreshTabletModeState();
        RefreshStartupState();
        if (!_peripheralPowerBusy) _ = RefreshPeripheralPowerStatusAsync();
        SaveSettings();
    }

    private void PowerTelemetryCheckBox_OnClick(object sender, RoutedEventArgs e)
    {
        _settings.PowerTelemetryEnabled = PowerTelemetryCheckBox.IsChecked == true;
        if (!_settings.PowerTelemetryEnabled) _packagePower.Dispose();
        RefreshPowerTelemetryVisibility();
        SaveSettings();
        RefreshBatteryStatus(forceBatteryCare: false);
    }

    private void CalibrateButton_OnClick(object sender, RoutedEventArgs e) => ShowCalibration(benchmark: false);

    private void BenchmarkButton_OnClick(object sender, RoutedEventArgs e) => ShowCalibration(benchmark: true);

    private void ShowCalibration(bool benchmark)
    {
        if (_calibrationActive || _cpuEditorOpen || _tabletModeBusy || _peripheralPowerBusy) return;
        var copies = Process.GetProcessesByName("WindowsPowerTurner");
        try
        {
            if (copies.Any(process => process.Id != Environment.ProcessId))
            {
                MessageBox.Show(this, "Exit other copies of Windows Power Turner before calibrating.",
                    benchmark ? "Benchmark" : "CPU Calibration", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        finally { foreach (var copy in copies) copy.Dispose(); }
        _calibrationActive = true;
        _automationTimer.Stop();
        _statusTimer.Stop();
        _powerSavingPolicyTimer.Stop();
        _packagePower.Dispose();
        var wasVisible = _notifyIcon.Visible;
        _notifyIcon.Visible = false;
        try
        {
            new CalibrationWindow(_settingsService.RootPath, _settings.QuietFan, _settings.CpuPlans, benchmark) { Owner = this }.ShowDialog();
        }
        finally
        {
            _calibrationActive = false;
            _notifyIcon.Visible = wasVisible;
            if (!_displayOff) _statusTimer.Start();
            RefreshScheme(checkPowerSaving: false);
            UpdateAutomationTimer();
            RefreshBatteryStatus();
        }
    }

    private void CpuPlanSettingsButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_cpuEditorOpen || _calibrationActive || _peripheralPowerBusy) return;
        _cpuEditorOpen = true;
        var wasVisible = _notifyIcon.Visible;
        _notifyIcon.Visible = false;
        var previous = _settings.CpuPlans;
        try
        {
            var editor = new CpuPlanWindow(_settingsService.RootPath, _settings.QuietFan, previous) { Owner = this };
            if (editor.ShowDialog() != true) return;
            _settings.CpuPlans = editor.Settings;
            SaveSettings();
            RefreshFanControlState();
            _logger.Info("CPU plan settings saved. Reselect a preset to apply them.");
        }
        catch (Exception error)
        {
            _settings.CpuPlans = previous;
            MessageBox.Show(this, error.Message, "CPU Plan Settings", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _notifyIcon.Visible = wasVisible;
            _cpuEditorOpen = false;
        }
    }

    private void MinimizeToTrayButton_OnClick(object sender, RoutedEventArgs e) => HideToTray();

    private void SetQuietFan(bool enabled)
    {
        if (_cpuEditorOpen || _calibrationActive || _peripheralPowerBusy) return;
        if (_settings.QuietFan == enabled && (!enabled || _currentProfileKey is not null))
        {
            RefreshFanControlState();
            return;
        }

        if (_currentProfileKey is null && !enabled)
        {
            _settings.QuietFan = false;
            SaveSettings();
            RefreshFanControlState();
            RefreshTrayMode();
            return;
        }

        var tier = PowerProfileCatalog.DefaultTiers[_currentProfileKey ?? "mid"];
        var result = _adminService.EnsureAdministrator(this, "Applying Quiet Fan", BuildStartupRequest(tier.Key) with { QuietFan = enabled });
        if (result == AdminPromptResult.Relaunching)
        {
            _settings.QuietFan = enabled;
            SaveSettings();
            _allowClose = true;
            Close();
            return;
        }

        if (result != AdminPromptResult.Proceed)
        {
            return;
        }

        ApplyTierInternal(tier, enabled);
    }

    private void EnableQuietFanButton_OnClick(object sender, RoutedEventArgs e) => SetQuietFan(true);

    private void DisableQuietFanButton_OnClick(object sender, RoutedEventArgs e) => SetQuietFan(false);

    private void RefreshTabletModeState()
    {
        _lastTabletPoll = Stopwatch.GetTimestamp();
        var (available, enabled) = _tabletModeBusy ? (true, (bool?)null) : _powerService.GetTabletModeState();
        var status = _tabletModeBusy ? "Updating devices..." : (available, enabled) switch
        {
            (false, _) => "Unavailable on this device",
            (_, true) => "Digitizer and rotation on",
            (_, false) => "Digitizer and rotation off",
            _ => "Devices partially enabled",
        };
        var posture = available && !_tabletModeBusy ? WindowsPowerService.IsWindowsInTabletPosture() : null;
        TabletModeText.Text = posture is bool tablet ? $"{status}\nWindows posture: {(tablet ? "tablet" : "laptop")}" : status;
        _tabletModeTrayMenu.Text = $"Tablet Mode: {status}";
        EnableTabletButton.IsEnabled = DisableTabletButton.IsEnabled = _tabletModeTrayMenu.Enabled = available && !_tabletModeBusy;
    }

    private async void EnableTabletButton_OnClick(object sender, RoutedEventArgs e) => await SetTabletModeAsync(true);

    private async void DisableTabletButton_OnClick(object sender, RoutedEventArgs e) => await SetTabletModeAsync(false);

    private async Task SetTabletModeAsync(bool enabled)
    {
        if (_tabletModeBusy)
        {
            return;
        }

        _tabletModeBusy = true;
        RefreshTabletModeState();
        try
        {
            var warning = await Task.Run(() => _powerService.SetTabletMode(enabled));
            var message = enabled ? "Digitizer and rotation enabled." : "Digitizer and rotation disabled.";
            if (warning is not null)
            {
                message = $"{message} {warning}";
            }
            else if (!enabled && WindowsPowerService.IsWindowsInTabletPosture() == false)
            {
                message = $"{message} Windows reports laptop posture.";
            }

            _logger.Info(message);
            if (_isHiddenToTray)
            {
                _notifyIcon.ShowBalloonTip(2200, "Tablet Mode", message,
                    warning is null ? Forms.ToolTipIcon.Info : Forms.ToolTipIcon.Warning);
            }
            else if (warning is not null)
            {
                MessageBox.Show(this, message, "Tablet Mode", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _logger.Info($"Tablet mode update failed: {ex.Message}");
            if (_isHiddenToTray)
            {
                _notifyIcon.ShowBalloonTip(3500, "Tablet Mode Update Failed", ex.Message, Forms.ToolTipIcon.Error);
            }
            else
            {
                MessageBox.Show(this, ex.Message, "Tablet Mode Update Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _tabletModeBusy = false;
            RefreshTabletModeState();
        }
    }

    private void EnableEfficiencyButton_OnClick(object sender, RoutedEventArgs e)
    {
        var pendingRequest = BuildStartupRequest() with { EnableEfficiency = true };
        var result = _adminService.EnsureAdministrator(this, "Auto efficiency mode", pendingRequest);
        if (result == AdminPromptResult.Relaunching)
        {
            _allowClose = true;
            Close();
            return;
        }

        if (result != AdminPromptResult.Proceed)
        {
            return;
        }

        EnableEfficiencyInternal();
    }

    private void EnableEfficiencyFromTray()
    {
        EnableEfficiencyButton_OnClick(this, new RoutedEventArgs());
    }

    private void DisableEfficiencyButton_OnClick(object sender, RoutedEventArgs e) => DisableEfficiencyInternal();

    private void EnableStartupButton_OnClick(object sender, RoutedEventArgs e) => SetStartupEnabled(true);

    private void DisableStartupButton_OnClick(object sender, RoutedEventArgs e) => SetStartupEnabled(false);

    private void SetStartupEnabled(bool enabled)
    {
        try
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                throw new InvalidOperationException("Could not determine the installed executable path.");
            }

            _startupService.SetEnabled(enabled, executablePath);
            _settings.LaunchAtStartup = enabled;
            SaveSettings();
            RefreshStartupState();
            _logger.Info(enabled
                ? "Windows startup enabled."
                : "Windows startup disabled.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Startup Update Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            _logger.Info($"Startup update failed: {ex.Message}");
        }
    }

    private void MigrateLegacyStartupRegistration()
    {
        try
        {
            var executablePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(executablePath) && _startupService.MigrateLegacyRegistryEntry(executablePath))
            {
                _logger.Info("Migrated the legacy startup registry entry to a Windows logon task.");
            }
        }
        catch (Exception ex)
        {
            _logger.Info($"Startup registration migration failed: {ex.Message}");
        }
    }

    private void WatchlistBox_OnTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_settings is null)
        {
            return;
        }

        SaveSettings();
        if (_settings.EfficiencyEnabled)
        {
            var watchlist = ParseWatchlist();
            ReconcileEfficiencyAssignments(watchlist);
            RefreshEfficiencyState();
            if (IsLoaded) UpdateAutomationTimer();
            ApplyEfficiencyRules();
        }
    }

    private void StopAutomationButton_OnClick(object sender, RoutedEventArgs e) => StopAutomation();

    private void OpenLogFolderButton_OnClick(object sender, RoutedEventArgs e) => OpenLogFolder();

    private void ExitButton_OnClick(object sender, RoutedEventArgs e) => ExitApplication();

    private void SmartChargeButton_OnClick(object sender, RoutedEventArgs e) => ToggleSmartCharge();

    private void RefreshBatteryCareButton_OnClick(object sender, RoutedEventArgs e) => RefreshBatteryStatus();

    private void ToggleSmartCharge()
    {
        var enabled = !_smartChargeEnabled;
        var result = _adminService.EnsureAdministrator(this,
            enabled ? "Enabling Lenovo Smart Charge" : "Disabling Lenovo Smart Charge", BuildStartupRequest(_currentProfileKey));
        if (result == AdminPromptResult.Relaunching)
        {
            _allowClose = true;
            Close();
            return;
        }

        if (result != AdminPromptResult.Proceed)
        {
            return;
        }

        try
        {
            _powerService.SetLenovoSmartCharge(enabled);
            _logger.Info(enabled ? "Lenovo Smart Charge enabled." : "Lenovo Smart Charge disabled.");
            RefreshBatteryStatus();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Battery Care Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            _logger.Info($"Battery care update failed: {ex.Message}");
        }
    }

    private string BuildTrayToolTip(BatteryEstimate estimate)
    {
        var parts = new List<string> { estimate.Summary };
        if (estimate.BatteryRateWatts is not null)
        {
            parts.Add(FormatBatteryRateText(estimate.BatteryRateWatts.Value));
        }

        if (_packageWatts is double watts) parts.Add($"CPU {watts.ToString("0.0", CultureInfo.InvariantCulture)}W");
        var text = string.Join(" | ", parts);
        var mode = BuildCompactModeText();
        return text.Length + mode.Length + 3 <= 63 ? $"{text} | {mode}" : text[..Math.Min(text.Length, 63)];
    }

    private static string FormatBatteryRateText(double batteryRateWatts)
    {
        var magnitude = Math.Abs(batteryRateWatts).ToString("0.0", CultureInfo.InvariantCulture);
        return batteryRateWatts > 0
            ? $"{magnitude}W in"
            : $"{magnitude}W out";
    }

    private string BuildCompactModeText()
    {
        var tier = _currentProfileKey switch
        {
            null => "idle",
            "high" => "High",
            "mid" => "Balanced",
            "low" => "Saving",
            _ => GetTierLabel(_currentProfileKey),
        };
        return _currentProfileKey is not null && _settings.QuietFan ? $"{tier}+Quiet" : tier;
    }

    private void RefreshTrayMode()
    {
        if (_lastBatteryEstimate is not { } estimate)
        {
            return;
        }

        var showsTime = estimate.RemainingTime.HasValue;
        var pluggedIn = !showsTime && estimate.IsOnAcPower == true;
        var text = showsTime
            ? FormatTrayHours(estimate.RemainingTime.GetValueOrDefault().TotalHours)
            : pluggedIn ? "" : estimate.Percentage is int percentage ? Math.Clamp(percentage, 0, 99).ToString(CultureInfo.InvariantCulture) : "DC";
        var state = (text, _currentProfileKey, _settings.QuietFan, showsTime, pluggedIn);
        if (_trayIconState != state)
        {
            var newIcon = CreateBatteryTrayIcon(text, showsTime, pluggedIn, _currentProfileKey, _settings.QuietFan);
            var previousIcon = _trayIcon;
            _trayIcon = newIcon;
            _notifyIcon.Icon = newIcon;
            _trayIconState = state;
            previousIcon?.Dispose();
        }
        var tooltip = BuildTrayToolTip(estimate);
        if (_notifyIcon.Text != tooltip) _notifyIcon.Text = tooltip;
    }

    private static Icon CreateBatteryTrayIcon(string text, bool showsTime, bool pluggedIn, string? tierKey, bool quietFanEnabled)
    {
        using var bitmap = new Bitmap(16, 16);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.HighQuality;
        graphics.Clear(Color.Transparent);

        var accentColor = GetModeAccentColor(tierKey);
        using var textFont = new System.Drawing.Font("Tahoma", 6.1f, System.Drawing.FontStyle.Bold, GraphicsUnit.Point);
        using var compactTextFont = new System.Drawing.Font("Tahoma", 9.07f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var twoDigitTextFont = new System.Drawing.Font("Tahoma", 6.5f, System.Drawing.FontStyle.Bold, GraphicsUnit.Point);
        using var smallTextFont = new System.Drawing.Font("Tahoma", 5.3f, System.Drawing.FontStyle.Bold, GraphicsUnit.Point);

        if (showsTime)
        {
            DrawRemainingTimeIcon(graphics, text, tierKey, quietFanEnabled, compactTextFont, twoDigitTextFont);
            var handleWithText = bitmap.GetHicon();
            try
            {
                using var temporaryTextIcon = System.Drawing.Icon.FromHandle(handleWithText);
                return (Icon)temporaryTextIcon.Clone();
            }
            finally
            {
                DestroyIcon(handleWithText);
            }
        }

        if (pluggedIn)
        {
            DrawBoltBadgeIcon(graphics, accentColor, quietFanEnabled);
        }
        else
        {
            DrawBadgeTextIcon(graphics, accentColor, quietFanEnabled, text, textFont, twoDigitTextFont, smallTextFont);
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporaryIcon = System.Drawing.Icon.FromHandle(handle);
            return (Icon)temporaryIcon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static void DrawRemainingTimeIcon(
        Graphics graphics,
        string text,
        string? tierKey,
        bool quietFanEnabled,
        System.Drawing.Font compactTextFont,
        System.Drawing.Font twoDigitTextFont)
    {
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var backgroundColor = GetModeAccentColor(tierKey);
        var textBackgroundColor = quietFanEnabled ? GetQuietFanPatternColor() : backgroundColor;
        using var textBrush = new SolidBrush(GetContrastingForegroundColor(textBackgroundColor));
        using var backgroundBrush = new SolidBrush(backgroundColor);
        using var badgePath = CreateFullIconBackground();

        graphics.FillPath(backgroundBrush, badgePath);
        ApplyQuietFanPattern(graphics, quietFanEnabled);
        DrawCompactHourText(graphics, text, textBrush, compactTextFont, twoDigitTextFont);
    }

    private static string FormatTrayHours(double totalHours)
    {
        var clampedHours = Math.Clamp(Math.Round(totalHours, 1), 0.0, 99.9);
        if (clampedHours >= 10.0)
            return Math.Clamp((int)Math.Round(clampedHours), 10, 99).ToString(CultureInfo.InvariantCulture);
        return clampedHours.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static void DrawCompactHourText(
        Graphics graphics,
        string text,
        Brush textBrush,
        System.Drawing.Font compactTextFont,
        System.Drawing.Font twoDigitTextFont)
    {
        if (text.Length == 2)
        {
            DrawTwoDigitText(graphics, text, twoDigitTextFont, textBrush);
            return;
        }

        var wholeText = text[..1];
        var tenthText = text[2..];
        using var format = StringFormat.GenericTypographic;
        var halfDigitWidth = graphics.MeasureString(wholeText, compactTextFont, PointF.Empty, format).Width / 2.0f;
        const float digitY = 3.0f;

        graphics.DrawString(wholeText, compactTextFont, textBrush, new PointF(3.75f - halfDigitWidth, digitY), format);
        graphics.DrawString(tenthText, compactTextFont, textBrush, new PointF(12.25f - halfDigitWidth, digitY), format);
        // Place the decimal immediately below the baseline so wide feet cannot touch it.
        var previousSmoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.None;
        graphics.FillRectangle(textBrush, 7, 12, 2, 2);
        graphics.SmoothingMode = previousSmoothing;
    }

    private static void DrawTwoDigitText(
        Graphics graphics,
        string text,
        System.Drawing.Font font,
        Brush textBrush)
    {
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Near,
            FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces,
        };
        var size = graphics.MeasureString(text, font, PointF.Empty, format);
        var x = Math.Max(0.25f, (16.0f - size.Width) / 2.0f);
        graphics.DrawString(text, font, textBrush, new PointF(x, 2.0f), format);
    }

    private static void DrawCenteredText(
        Graphics graphics,
        string text,
        System.Drawing.Font font,
        Brush textBrush,
        RectangleF layout)
    {
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.NoWrap,
        };
        graphics.DrawString(text, font, textBrush, layout, format);
    }

    private static void DrawBadgeTextIcon(
        Graphics graphics,
        Color backgroundColor,
        bool quietFanEnabled,
        string text,
        System.Drawing.Font largeFont,
        System.Drawing.Font twoDigitTextFont,
        System.Drawing.Font smallFont)
    {
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var textBackgroundColor = quietFanEnabled ? GetQuietFanPatternColor() : backgroundColor;
        using var textBrush = new SolidBrush(GetContrastingForegroundColor(textBackgroundColor));
        using var backgroundBrush = new SolidBrush(backgroundColor);
        using var badgePath = CreateFullIconBackground();
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoClip | StringFormatFlags.NoWrap,
        };
        var font = text.Length == 1
            ? largeFont
            : text.Length == 2 && text.All(char.IsDigit)
                ? twoDigitTextFont
                : smallFont;
        var layout = text.Length == 1
            ? new RectangleF(0.05f, 0.65f, 16.4f, 16.4f)
            : new RectangleF(0.15f, 0.75f, 16.2f, 16.2f);

        graphics.FillPath(backgroundBrush, badgePath);
        ApplyQuietFanPattern(graphics, quietFanEnabled);
        graphics.DrawString(text, font, textBrush, layout, format);
    }

    private static void DrawBoltBadgeIcon(Graphics graphics, Color backgroundColor, bool quietFanEnabled)
    {
        using var backgroundBrush = new SolidBrush(backgroundColor);
        var boltBackgroundColor = quietFanEnabled ? GetQuietFanPatternColor() : backgroundColor;
        using var boltBrush = new SolidBrush(GetContrastingForegroundColor(boltBackgroundColor));
        using var badgePath = CreateFullIconBackground();
        graphics.FillPath(backgroundBrush, badgePath);
        ApplyQuietFanPattern(graphics, quietFanEnabled);

        PointF[] bolt =
        [
            new(8.7f, 1.8f),
            new(5.4f, 7.2f),
            new(8.1f, 7.2f),
            new(6.5f, 13.8f),
            new(10.9f, 7.0f),
            new(8.4f, 7.0f),
        ];
        graphics.FillPolygon(boltBrush, bolt);
    }

    private static void ApplyQuietFanPattern(Graphics graphics, bool quietFanEnabled)
    {
        if (!quietFanEnabled)
        {
            return;
        }

        // The hexagon distinguishes Quiet Fan mode while keeping the numeric value in the foreground.
        using var hexagonFill = new SolidBrush(GetQuietFanPatternColor());
        var hexagon = CreateQuietHexagon();
        graphics.FillPolygon(hexagonFill, hexagon);
    }

    private static PointF[] CreateQuietHexagon()
    {
        const float center = 8.0f;
        const float radius = 7.0f;
        var points = new PointF[6];
        for (var vertex = 0; vertex < points.Length; vertex++)
        {
            var angle = (-MathF.PI / 2.0f) + (vertex * MathF.PI / 3.0f);
            points[vertex] = new PointF(
                center + (MathF.Cos(angle) * radius),
                center + (MathF.Sin(angle) * radius));
        }

        return points;
    }

    private static Color GetQuietFanPatternColor() => Color.FromArgb(255, 86, 69, 166);

    private static Color GetContrastingForegroundColor(Color backgroundColor)
    {
        var relativeLuminance = ((0.2126f * LinearizeColorChannel(backgroundColor.R))
            + (0.7152f * LinearizeColorChannel(backgroundColor.G))
            + (0.0722f * LinearizeColorChannel(backgroundColor.B)));
        var whiteContrast = 1.05f / (relativeLuminance + 0.05f);
        var blackContrast = (relativeLuminance + 0.05f) / 0.05f;
        return whiteContrast >= blackContrast ? Color.White : Color.Black;
    }

    private static float LinearizeColorChannel(byte channel)
    {
        var normalized = channel / 255.0f;
        return normalized <= 0.04045f
            ? normalized / 12.92f
            : MathF.Pow((normalized + 0.055f) / 1.055f, 2.4f);
    }

    private static GraphicsPath CreateFullIconBackground()
    {
        var path = new GraphicsPath();
        path.AddRectangle(new RectangleF(0.0f, 0.0f, 16.0f, 16.0f));
        return path;
    }

    private static Color GetModeAccentColor(string? tierKey)
    {
        return tierKey?.ToLowerInvariant() switch
        {
            "high" => Color.FromArgb(255, 198, 40, 40),
            "mid" => Color.FromArgb(255, 52, 120, 246),
            "low" => Color.FromArgb(255, 46, 125, 50),
            _ => Color.FromArgb(255, 35, 64, 77),
        };
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, in Guid setting, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
