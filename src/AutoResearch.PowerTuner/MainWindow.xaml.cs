using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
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
    private const string EnableTabletShortcut = "Alt+Shift+1";
    private const string DisableTabletShortcut = "Alt+Shift+2";

    private readonly StartupRequest _startupRequest;
    private readonly SettingsService _settingsService;
    private readonly AppLogger _logger;
    private readonly WindowsPowerService _powerService;
    private readonly AdminRelaunchService _adminService;
    private readonly StartupService _startupService;
    private readonly DispatcherTimer _automationTimer;
    private readonly DispatcherTimer _statusTimer;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _batteryTrayItem;
    private readonly Forms.ToolStripMenuItem _batteryCareStatusItem;
    private readonly Forms.ToolStripMenuItem _smartChargeStatusItem;
    private readonly Forms.ToolStripMenuItem _chargeThresholdStatusItem;
    private readonly Forms.ToolStripMenuItem _fanControlTrayItem;
    private readonly Forms.ToolStripMenuItem _autoEfficiencyTrayItem;
    private readonly Forms.ToolStripMenuItem _startupTrayItem;
    private readonly Forms.ToolStripMenuItem _autoSleepTrayItem;
    private readonly Forms.ToolStripMenuItem _tabletModeTrayMenu = new("Tablet Mode");
    private Icon? _trayIcon;
    private BatteryEstimate? _lastBatteryEstimate;

    private AppSettings _settings;
    private string? _currentProfileKey;
    private string? _currentSourceMode;
    private bool _isHiddenToTray;
    private bool _allowClose;
    private bool _hotkeysRegistered;
    private bool _tabletModeBusy;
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

        _automationTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _automationTimer.Tick += AutomationTimer_OnTick;

        _statusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30),
        };
        _statusTimer.Tick += StatusTimer_OnTick;

        (_batteryTrayItem, _batteryCareStatusItem, _smartChargeStatusItem, _chargeThresholdStatusItem, _fanControlTrayItem, _autoEfficiencyTrayItem, _startupTrayItem, _autoSleepTrayItem, var trayMenu) = BuildTrayMenu();
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = true,
            Text = "Windows Power Turner",
            ContextMenuStrip = trayMenu,
        };
        _notifyIcon.DoubleClick += (_, _) => ShowFromTray();

        Loaded += MainWindow_OnLoaded;
        SourceInitialized += MainWindow_OnSourceInitialized;
        StateChanged += MainWindow_OnStateChanged;
        Closing += MainWindow_OnClosing;

        _logger.MessageLogged += Logger_OnMessageLogged;
        InitializeUiFromSettings();
        UpdateAdminLabel();
        UpdateTelemetryState();
        RefreshScheme();
    }

    private void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        _logger.Info("WPF power tuner started.");
        _logger.Info($"Settings path: {_settingsService.SettingsPath}");
        _logger.Info($"Log path: {_logger.LogPath}");
        MigrateLegacyStartupRegistration();
        ApplyStartupRequest();
        UpdateAutomationTimer();
        UpdatePowerSourceLabel();
        RefreshBatteryStatus();
        RefreshTabletModeState();
        _statusTimer.Start();

        if (_startupRequest.StartMinimized)
        {
            HideToTray();
        }
    }

    private void MainWindow_OnSourceInitialized(object? sender, EventArgs e)
    {
        RegisterGlobalHotkeys();
    }

    private void InitializeUiFromSettings()
    {
        HighPolicyText.Text = PowerProfileCatalog.DefaultTiers["high"].PolicySummary;
        MidPolicyText.Text = PowerProfileCatalog.DefaultTiers["mid"].PolicySummary;
        LowPolicyText.Text = PowerProfileCatalog.DefaultTiers["low"].PolicySummary;

        var tiers = PowerProfileCatalog.DefaultTiers.Values.ToList();
        AcProfileComboBox.ItemsSource = tiers;
        BatteryProfileComboBox.ItemsSource = tiers;
        AcProfileComboBox.SelectedValue = _settings.AcTierKey;
        BatteryProfileComboBox.SelectedValue = _settings.BatteryTierKey;
        WatchlistBox.Text = NormalizeWatchlistForEditor(_settings.Watchlist);
        ModeText.Text = "Mode: idle";
        CpuCapText.Text = "CPU policy: not applied";
        BatteryEstimateText.Text = "Battery: checking...";
        RefreshFanControlState();
        RefreshEfficiencyState();
        RefreshAutoSourceState();
        RefreshStartupState();
        RefreshAutoSleepState();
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

        if (_startupRequest.AutoSourceEnabled)
        {
            if (!string.IsNullOrWhiteSpace(_startupRequest.AutoSourceAcTier))
            {
                AcProfileComboBox.SelectedValue = _startupRequest.AutoSourceAcTier;
                _settings.AcTierKey = _startupRequest.AutoSourceAcTier;
            }

            if (!string.IsNullOrWhiteSpace(_startupRequest.AutoSourceBatteryTier))
            {
                BatteryProfileComboBox.SelectedValue = _startupRequest.AutoSourceBatteryTier;
                _settings.BatteryTierKey = _startupRequest.AutoSourceBatteryTier;
            }

            _settings.AutoSourceEnabled = true;
        }

        if (_startupRequest.EnableEfficiency)
        {
            EnableEfficiencyInternal();
        }

        SaveSettings();
        RefreshFanControlState();
        RefreshEfficiencyState();
        RefreshAutoSourceState();
        RefreshStartupState();
        RefreshAutoSleepState();

        if (!string.IsNullOrWhiteSpace(_startupRequest.TierKey) &&
            PowerProfileCatalog.DefaultTiers.TryGetValue(_startupRequest.TierKey, out var baseTier))
        {
            ApplyTierInternal(baseTier);
            return;
        }

        if (_settings.AutoSourceEnabled)
        {
            ApplyPowerSourceProfile(force: true);
        }
    }

    private (
        Forms.ToolStripMenuItem BatteryTrayItem,
        Forms.ToolStripMenuItem BatteryCareStatusItem,
        Forms.ToolStripMenuItem SmartChargeStatusItem,
        Forms.ToolStripMenuItem ChargeThresholdStatusItem,
        Forms.ToolStripMenuItem FanControlStatusItem,
        Forms.ToolStripMenuItem AutoEfficiencyStatusItem,
        Forms.ToolStripMenuItem StartupStatusItem,
        Forms.ToolStripMenuItem AutoSleepStatusItem,
        Forms.ContextMenuStrip Menu) BuildTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        var batteryTrayItem = new Forms.ToolStripMenuItem("Battery: checking...")
        {
            Enabled = false,
        };
        var batteryCareStatusItem = new Forms.ToolStripMenuItem("Lenovo battery care: checking...")
        {
            Enabled = false,
        };
        var smartChargeStatusItem = new Forms.ToolStripMenuItem("Smart charge: checking...")
        {
            Enabled = false,
        };
        var chargeThresholdStatusItem = new Forms.ToolStripMenuItem("Charge threshold: checking...")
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
        var startupStatusItem = new Forms.ToolStripMenuItem("Startup: off")
        {
            Enabled = false,
        };
        var autoSleepStatusItem = new Forms.ToolStripMenuItem("Auto sleep: checking...")
        {
            Enabled = false,
        };
        var batteryCareMenu = new Forms.ToolStripMenuItem("Battery Care");
        var powerPlansMenu = new Forms.ToolStripMenuItem("Power Plans");
        var fanControlMenu = new Forms.ToolStripMenuItem("Fan Control");
        var autoEfficiencyMenu = new Forms.ToolStripMenuItem("Auto Efficiency");
        var startupMenu = new Forms.ToolStripMenuItem("Startup");
        var autoSleepMenu = new Forms.ToolStripMenuItem("Auto Sleep");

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

        startupMenu.DropDownItems.Add(startupStatusItem);
        startupMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        startupMenu.DropDownItems.Add("Enable Startup", null, (_, _) => Dispatcher.Invoke(() => SetStartupEnabled(true)));
        startupMenu.DropDownItems.Add("Disable Startup", null, (_, _) => Dispatcher.Invoke(() => SetStartupEnabled(false)));

        autoSleepMenu.DropDownItems.Add(autoSleepStatusItem);
        autoSleepMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        autoSleepMenu.DropDownItems.Add("Enable Auto Sleep", null, (_, _) => Dispatcher.Invoke(() => SetAutoSleepEnabled(true)));
        autoSleepMenu.DropDownItems.Add("Disable Auto Sleep", null, (_, _) => Dispatcher.Invoke(() => SetAutoSleepEnabled(false)));

        batteryCareMenu.DropDownItems.Add(batteryCareStatusItem);
        batteryCareMenu.DropDownItems.Add(smartChargeStatusItem);
        batteryCareMenu.DropDownItems.Add(chargeThresholdStatusItem);
        batteryCareMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        batteryCareMenu.DropDownItems.Add("Enable 75-80% Threshold", null, (_, _) => Dispatcher.Invoke(() => SetChargeThreshold(true)));
        batteryCareMenu.DropDownItems.Add("Disable Threshold", null, (_, _) => Dispatcher.Invoke(() => SetChargeThreshold(false)));
        batteryCareMenu.DropDownItems.Add("Refresh Battery Care Status", null, (_, _) => Dispatcher.Invoke(RefreshBatteryStatus));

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
        menu.Items.Add(powerPlansMenu);
        menu.Items.Add(fanControlMenu);
        menu.Items.Add(autoEfficiencyMenu);
        menu.Items.Add(startupMenu);
        menu.Items.Add(autoSleepMenu);
        menu.Items.Add(batteryCareMenu);
        menu.Items.Add(_tabletModeTrayMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Open", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("Stop", null, (_, _) => Dispatcher.Invoke(StopAutomation));
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        return (batteryTrayItem, batteryCareStatusItem, smartChargeStatusItem, chargeThresholdStatusItem, fanControlStatusItem, autoEfficiencyStatusItem, startupStatusItem, autoSleepStatusItem, menu);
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

    private void UpdateTelemetryState()
    {
        PowerSourceText.Text = "Power source: unknown";
        BatteryEstimateText.Text = "Battery: checking...";
    }

    private void RefreshFanControlState()
    {
        var text = _settings.QuietFan ? "Fan control: quiet" : "Fan control: normal";
        FanControlText.Text = text;
        _fanControlTrayItem.Text = text;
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

    private void RefreshAutoSourceState()
    {
        AutoSourceText.Text = _settings.AutoSourceEnabled
            ? $"Automatic profiles: AC={GetTierLabel(_settings.AcTierKey)} | battery={GetTierLabel(_settings.BatteryTierKey)}"
            : "Automatic profiles: off";
    }

    private void RefreshStartupState()
    {
        _settings.LaunchAtStartup = _startupService.IsEnabled();
        var text = _settings.LaunchAtStartup ? "Startup: on" : "Startup: off";
        StartupText.Text = text;
        _startupTrayItem.Text = text;
    }

    private void RefreshAutoSleepState()
    {
        try
        {
            var scheme = _powerService.GetActiveScheme();
            var (acMinutes, dcMinutes) = _powerService.GetSleepTimeoutMinutes(scheme.Guid);
            var enabled = (acMinutes ?? 0) > 0 || (dcMinutes ?? 0) > 0;
            var text = enabled
                ? $"Auto sleep: on (AC {FormatMinutes(acMinutes)}, battery {FormatMinutes(dcMinutes)})"
                : "Auto sleep: off";
            AutoSleepText.Text = text;
            _autoSleepTrayItem.Text = text;
        }
        catch (Exception ex)
        {
            AutoSleepText.Text = "Auto sleep: unavailable";
            _autoSleepTrayItem.Text = "Auto sleep: unavailable";
            _logger.Info($"Could not read auto sleep state: {ex.Message}");
        }
    }

    private static string FormatMinutes(int? minutes) =>
        minutes is > 0 ? $"{minutes} min" : "off";

    private static string GetTierLabel(string? key)
    {
        if (!string.IsNullOrWhiteSpace(key) && PowerProfileCatalog.DefaultTiers.TryGetValue(key, out var tier))
        {
            return tier.Label;
        }

        return key ?? "Unknown";
    }

    private void RefreshScheme()
    {
        try
        {
            var scheme = _powerService.GetActiveScheme();
            SchemeText.Text = $"Scheme: {scheme.Name}";
            if (scheme.Name.Equals(WindowsPowerService.ManagedSchemeName, StringComparison.OrdinalIgnoreCase) &&
                _settings.LastTierKey is string key && PowerProfileCatalog.DefaultTiers.TryGetValue(key, out var tier))
            {
                ShowAppliedTier(tier, PowerProfileCatalog.Resolve(tier, _settings.QuietFan));
            }
            else
            {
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

    private void UpdatePowerSourceLabel()
    {
        var onAcPower = _powerService.IsOnAcPower();
        PowerSourceText.Text = onAcPower switch
        {
            true => "Power source: AC",
            false => "Power source: battery",
            null => "Power source: unknown",
        };
    }

    private void RefreshBatteryStatus()
    {
        var estimate = _powerService.GetBatteryEstimate();
        UpdateStatusRefreshInterval(estimate);
        BatteryEstimateText.Text = $"Battery: {estimate.Summary}";
        BatteryRateText.Text = estimate.BatteryRateWatts is double watts
            ? FormatBatteryRateText(watts)
            : "Battery power: unavailable";
        _batteryTrayItem.Text = $"Battery: {estimate.Summary}";

        var batteryCare = _powerService.GetLenovoBatteryCareStatus();
        _batteryCareStatusItem.Text = $"Lenovo battery care: {batteryCare.Summary}";
        _smartChargeStatusItem.Text = batteryCare.IsAvailable
            ? $"Smart charge: {(batteryCare.SmartChargeSupported ? (batteryCare.SmartChargeEnabled ? "on" : "off") : "unavailable")}"
            : "Smart charge: unavailable";
        _chargeThresholdStatusItem.Text = batteryCare.IsAvailable
            ? batteryCare.ChargeThresholdSupported
                ? batteryCare.ChargeThresholdEnabled && batteryCare.ChargeThresholdStart is not null && batteryCare.ChargeThresholdStop is not null
                    ? $"Charge threshold: on ({batteryCare.ChargeThresholdStart}-{batteryCare.ChargeThresholdStop}%)"
                    : "Charge threshold: off"
                : "Charge threshold: unavailable"
            : "Charge threshold: unavailable";
        BatteryCareDetailsText.Text = batteryCare.IsAvailable
            ? $"{_smartChargeStatusItem.Text}\n{_chargeThresholdStatusItem.Text}"
            : $"Unavailable ({batteryCare.Summary})";
        EnableThresholdButton.IsEnabled = DisableThresholdButton.IsEnabled =
            batteryCare.IsAvailable && batteryCare.ChargeThresholdSupported;

        _lastBatteryEstimate = estimate;
        RefreshTrayMode();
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
        var useQuiet = quietFan ?? _settings.QuietFan;
        var tier = PowerProfileCatalog.Resolve(baseTier, useQuiet);

        try
        {
            var scheme = _powerService.ApplyTier(tier);
            _settings.LastTierKey = baseTier.Key;
            _settings.QuietFan = useQuiet;
            if (quietFan is null || _currentProfileKey != baseTier.Key)
            {
                _currentSourceMode = null;
            }
            SchemeText.Text = $"Scheme: {scheme.Name}";
            ShowAppliedTier(baseTier, tier);
            RefreshFanControlState();
            SaveSettings();
            _logger.Info($"{tier.Label} applied with CPU policy {tier.PolicySummary}.");
            UpdateAutomationTimer();
            RefreshTrayMode();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Power Configuration Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            _logger.Info($"Failed to apply {baseTier.Label}: {ex.Message}");
        }
    }

    private void ShowAppliedTier(PowerTier selected, PowerTier effective)
    {
        _currentProfileKey = selected.Key;
        ModeText.Text = _settings.QuietFan ? $"Mode: {selected.Label} + Quiet Fan" : $"Mode: {selected.Label}";
        CpuCapText.Text = $"CPU policy: {effective.PolicySummary}";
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
            var normalizedName = name.ToLowerInvariant();
            if (!watchlist.Contains(normalizedName) || _handledEfficiencyProcesses.ContainsKey(pid))
            {
                continue;
            }

            try
            {
                _powerService.EnableEfficiencyMode(pid);
                _handledEfficiencyProcesses[pid] = normalizedName;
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
                .ToDictionary(item => item.Pid, item => item.Name.ToLowerInvariant());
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

    private void ApplyPowerSourceProfile(bool force = false)
    {
        var onAcPower = _powerService.IsOnAcPower();
        if (onAcPower is null)
        {
            PowerSourceText.Text = "Power source: unknown";
            return;
        }

        UpdatePowerSourceLabel();
        var desiredSource = onAcPower.Value ? "ac" : "battery";
        if (!force && desiredSource == _currentSourceMode)
        {
            return;
        }

        var tierKey = onAcPower.Value
            ? (AcProfileComboBox.SelectedValue as string ?? "high")
            : (BatteryProfileComboBox.SelectedValue as string ?? "low");

        if (!PowerProfileCatalog.DefaultTiers.TryGetValue(tierKey, out var tier))
        {
            _logger.Info($"Unknown auto source tier '{tierKey}'.");
            return;
        }

        _logger.Info($"Power source changed to {desiredSource}. Applying {tier.Label} profile.");
        ApplyTierInternal(tier);
        _currentSourceMode = desiredSource;
    }

    private void UpdateAutomationTimer()
    {
        if (_settings.AutoSourceEnabled || _settings.EfficiencyEnabled)
        {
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
        _settings.AcTierKey = AcProfileComboBox.SelectedValue as string ?? "high";
        _settings.BatteryTierKey = BatteryProfileComboBox.SelectedValue as string ?? "low";
        _settingsService.Save(_settings);
    }

    private StartupRequest BuildStartupRequest(string? tierKey = null)
    {
        return new StartupRequest(
            tierKey,
            _settings.EfficiencyEnabled,
            NormalizeWatchlistForStorage(WatchlistBox.Text),
            _settings.QuietFan,
            _settings.AutoSourceEnabled,
            AcProfileComboBox.SelectedValue as string,
            BatteryProfileComboBox.SelectedValue as string,
            _isHiddenToTray);
    }

    private HashSet<string> ParseWatchlist()
    {
        return WatchlistBox.Text
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.ToLowerInvariant())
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
        RegisterHotkey(source.Handle, HotkeyHighPerformance, VkF1, "Ctrl+F1");
        RegisterHotkey(source.Handle, HotkeyBalanced, VkF2, "Ctrl+F2");
        RegisterHotkey(source.Handle, HotkeyPowerSaving, VkF3, "Ctrl+F3");
        RegisterHotkey(source.Handle, HotkeyFanControl, VkF4, "Ctrl+F4");
        if (_powerService.GetTabletModeState().Available)
        {
            const uint modifiers = ModAlt | ModShift | ModNoRepeat;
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
        UnregisterHotKey(source.Handle, HotkeyHighPerformance);
        UnregisterHotKey(source.Handle, HotkeyBalanced);
        UnregisterHotKey(source.Handle, HotkeyPowerSaving);
        UnregisterHotKey(source.Handle, HotkeyFanControl);
        UnregisterHotKey(source.Handle, HotkeyEnableTablet);
        UnregisterHotKey(source.Handle, HotkeyDisableTablet);
        _hotkeysRegistered = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            HandleGlobalHotkey(wParam.ToInt32());
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void HandleGlobalHotkey(int id)
    {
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
        }
    }

    private void ShowFromTray()
    {
        _isHiddenToTray = false;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void StopAutomation()
    {
        RestoreManagedEfficiencyProcesses();
        _settings.AutoSourceEnabled = false;
        _settings.EfficiencyEnabled = false;
        _currentSourceMode = null;
        SaveSettings();
        RefreshEfficiencyState();
        RefreshAutoSourceState();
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

    private void AutomationTimer_OnTick(object? sender, EventArgs e)
    {
        if (_settings.AutoSourceEnabled)
        {
            ApplyPowerSourceProfile();
        }

        if (_settings.EfficiencyEnabled)
        {
            ApplyEfficiencyRules();
        }
    }

    private void StatusTimer_OnTick(object? sender, EventArgs e)
    {
        RefreshBatteryStatus();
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
        if (_allowClose)
        {
            if (_tabletModeBusy)
            {
                _allowClose = false;
                e.Cancel = true;
                return;
            }

            _statusTimer.Stop();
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
        UpdatePowerSourceLabel();
        RefreshBatteryStatus();
        RefreshTabletModeState();
        RefreshStartupState();
        RefreshAutoSleepState();
        SaveSettings();
    }

    private void MinimizeToTrayButton_OnClick(object sender, RoutedEventArgs e) => HideToTray();

    private void SetQuietFan(bool enabled)
    {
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

    private void EnableAutoSourceButton_OnClick(object sender, RoutedEventArgs e)
    {
        var pendingRequest = BuildStartupRequest() with { AutoSourceEnabled = true };
        var result = _adminService.EnsureAdministrator(this, "Automatic AC and battery switching", pendingRequest);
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

        _settings.AutoSourceEnabled = true;
        SaveSettings();
        _logger.Info($"Automatic source switching enabled: AC={_settings.AcTierKey} | battery={_settings.BatteryTierKey}.");
        RefreshAutoSourceState();
        UpdateAutomationTimer();
        ApplyPowerSourceProfile(force: true);
    }

    private void DisableAutoSourceButton_OnClick(object sender, RoutedEventArgs e)
    {
        _settings.AutoSourceEnabled = false;
        _currentSourceMode = null;
        SaveSettings();
        RefreshAutoSourceState();
        UpdateAutomationTimer();
        _logger.Info("Automatic AC and battery switching disabled.");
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

    private void EnableAutoSleepButton_OnClick(object sender, RoutedEventArgs e) => SetAutoSleepEnabled(true);

    private void DisableAutoSleepButton_OnClick(object sender, RoutedEventArgs e) => SetAutoSleepEnabled(false);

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

    private void SetAutoSleepEnabled(bool enabled)
    {
        try
        {
            var scheme = _powerService.GetActiveScheme();
            var (currentAcMinutes, currentDcMinutes) = _powerService.GetSleepTimeoutMinutes(scheme.Guid);

            if (!enabled)
            {
                if ((currentAcMinutes ?? 0) > 0)
                {
                    _settings.SleepRestoreAcMinutes = currentAcMinutes!.Value;
                }

                if ((currentDcMinutes ?? 0) > 0)
                {
                    _settings.SleepRestoreDcMinutes = currentDcMinutes!.Value;
                }

                _powerService.SetSleepTimeoutMinutes(scheme.Guid, 0, 0);
            }
            else
            {
                var acMinutes = _settings.SleepRestoreAcMinutes > 0 ? _settings.SleepRestoreAcMinutes : 30;
                var dcMinutes = _settings.SleepRestoreDcMinutes > 0 ? _settings.SleepRestoreDcMinutes : 15;
                _powerService.SetSleepTimeoutMinutes(scheme.Guid, acMinutes, dcMinutes);
            }

            SaveSettings();
            RefreshAutoSleepState();
            _logger.Info(enabled
                ? "Auto sleep enabled."
                : "Auto sleep disabled.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Auto Sleep Update Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            _logger.Info($"Auto sleep update failed: {ex.Message}");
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
            ApplyEfficiencyRules();
        }
    }

    private void StopAutomationButton_OnClick(object sender, RoutedEventArgs e) => StopAutomation();

    private void OpenLogFolderButton_OnClick(object sender, RoutedEventArgs e) => OpenLogFolder();

    private void ExitButton_OnClick(object sender, RoutedEventArgs e) => ExitApplication();

    private void EnableThresholdButton_OnClick(object sender, RoutedEventArgs e) => SetChargeThreshold(true);

    private void DisableThresholdButton_OnClick(object sender, RoutedEventArgs e) => SetChargeThreshold(false);

    private void RefreshBatteryCareButton_OnClick(object sender, RoutedEventArgs e) => RefreshBatteryStatus();

    private void SetChargeThreshold(bool enabled)
    {
        var request = BuildStartupRequest(_currentProfileKey);
        var actionName = enabled ? "Enabling Lenovo battery threshold" : "Disabling Lenovo battery threshold";
        var result = _adminService.EnsureAdministrator(this, actionName, request);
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
            _powerService.SetLenovoChargeThreshold(enabled);
            _logger.Info(enabled
                ? "Lenovo charge threshold enabled at 75-80%."
                : "Lenovo charge threshold disabled.");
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

        parts.Add(BuildCompactModeText());
        var text = string.Join(" | ", parts);
        return text.Length <= 63 ? text : text[..63];
    }

    private static string FormatBatteryRateText(double batteryRateWatts)
    {
        var magnitude = Math.Abs(batteryRateWatts).ToString("0.0", CultureInfo.InvariantCulture);
        return batteryRateWatts > 0
            ? $"{magnitude}W in"
            : $"{magnitude}W out";
    }

    private string BuildCompactModeText() => _currentProfileKey switch
    {
        null => "idle",
        _ when _settings.QuietFan => "Quiet",
        "high" => "High",
        "mid" => "Balanced",
        "low" => "Saving",
        _ => GetTierLabel(_currentProfileKey),
    };

    private void RefreshTrayMode()
    {
        if (_lastBatteryEstimate is not { } estimate)
        {
            return;
        }

        var newIcon = CreateBatteryTrayIcon(estimate, _currentProfileKey, _settings.QuietFan);
        var previousIcon = _trayIcon;
        _trayIcon = newIcon;
        _notifyIcon.Icon = newIcon;
        previousIcon?.Dispose();
        _notifyIcon.Text = BuildTrayToolTip(estimate);
    }

    private static Icon CreateBatteryTrayIcon(BatteryEstimate estimate, string? tierKey, bool quietFanEnabled)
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

        if (estimate.RemainingTime is not null)
        {
            DrawRemainingTimeIcon(graphics, estimate, tierKey, quietFanEnabled, compactTextFont, twoDigitTextFont);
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

        if (estimate.IsOnAcPower == true)
        {
            DrawBoltBadgeIcon(graphics, accentColor, quietFanEnabled);
        }
        else
        {
            var fallbackText = estimate.Percentage is int percentage
                ? Math.Clamp(percentage, 0, 99).ToString(CultureInfo.InvariantCulture)
                : "DC";
            DrawBadgeTextIcon(graphics, accentColor, quietFanEnabled, fallbackText, textFont, twoDigitTextFont, smallTextFont);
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
        BatteryEstimate estimate,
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
        DrawCompactHourText(graphics, estimate.RemainingTime.GetValueOrDefault().TotalHours, textBrush, compactTextFont, twoDigitTextFont);
    }

    private static void DrawCompactHourText(
        Graphics graphics,
        double totalHours,
        Brush textBrush,
        System.Drawing.Font compactTextFont,
        System.Drawing.Font twoDigitTextFont)
    {
        var clampedHours = Math.Clamp(Math.Round(totalHours, 1), 0.0, 99.9);
        if (clampedHours >= 10.0)
        {
            DrawTwoDigitText(
                graphics,
                Math.Clamp((int)Math.Round(clampedHours), 10, 99).ToString(CultureInfo.InvariantCulture),
                twoDigitTextFont,
                textBrush);
            return;
        }

        var wholeHours = (int)Math.Floor(clampedHours);
        var tenthHours = (int)Math.Round((clampedHours - wholeHours) * 10);
        if (tenthHours == 10)
        {
            wholeHours = Math.Min(99, wholeHours + 1);
            tenthHours = 0;
        }

        var wholeText = wholeHours.ToString(CultureInfo.InvariantCulture);
        var tenthText = tenthHours.ToString(CultureInfo.InvariantCulture);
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
}
