# Windows Power Turner

Windows Power Turner is a Windows-only laptop power tuning utility. The main app is a native WPF tray application under `src/AutoResearch.PowerTuner`, with the original Python prototype kept under `src/autoresearch/power_tuner` for reference and tests.

## Run

```powershell
.\run_power_tuner.bat
```

The runner builds the WPF app in Debug mode, requests administrator elevation, and launches `WindowsPowerTurner.exe`.

## Build

```powershell
dotnet build .\src\AutoResearch.PowerTuner\AutoResearch.PowerTuner.csproj
```

The WPF project targets `net8.0-windows` and uses Windows power settings through `powercfg`, so profile application needs administrator privileges.

## Installer

```powershell
.\build_power_tuner_installer.bat
```

This publishes a framework-dependent `win-x64` build to `artifacts\powertuner-publish` and then invokes NSIS to create `artifacts\WindowsPowerTurner.Setup.exe`.

## Release Version

Set `<Version>` in `src/AutoResearch.PowerTuner/AutoResearch.PowerTuner.csproj` before building a release. Use `major.minor.patch`; when publishing, tag the release commit with the matching `V`-prefixed version, such as `V1.1.0`. The app title, installer metadata, and Windows Installed Apps entry use the same version. The download filename stays unchanged.

## GitHub Pages Manual

A static manual site is available under `docs/`. The repository includes `.github/workflows/pages.yml` to deploy that folder with GitHub Pages on pushes to `main`. In the repository's GitHub Pages settings, set **Source** to **GitHub Actions** so the workflow can publish the manual.

## Behavior

- All presets reuse one `Windows Power Turner Calibrated` scheme based on Windows Balanced. The app does not automatically delete other plans.
- With Quiet Fan off, High Performance requests Prefer performant processors (2) for short threads; Balanced requests Prefer efficient processors (4). Both request Efficient processors (3) for long threads and 100% maximum state. High leaves P-core turbo uncapped by the app and requests a 3.2 GHz E-core ceiling. Balanced requests ceilings of 3.5 GHz P / 3.0 GHz E. Windows classifies each thread; these policies do not disable any core or pin an app.
- Balanced uses Windows Best power efficiency in both fan states. This avoided the frequency-cap resets seen with Windows Balanced in the AC benchmark. It keeps the app's active cooling request and 75% `CPHEADROOM` on AC and battery; firmware still controls cooling and platform limits.
- Power Saving requests Efficient processors (3) for both short and long threads, 0% minimum and 100% maximum processor state, efficient boost, and 2.2 GHz P / 2.5 GHz E ceilings. On AC and battery, it requests a 25% unparked-core ceiling, 95% `CPHEADROOM`, and one-at-a-time expansion after at least eight standard or four heterogeneous check intervals. Re-parking is eligible after one check. Windows controls the actual count and core placement; this does not guarantee LP E-core use. The app does not change the check interval.
- **Peripheral Power** shows the current plan settings, Wi-Fi transmit level, and internal display brightness. Each row has **Enable**, **Disable**, and **Restore**, also available as bulk actions. Disable undoes Turner's changes but keeps the original values backed up; Restore reapplies those values and clears the backups. Press `Alt+Shift+3` to enable all or `Alt+Shift+4` to restore all. Presets leave these settings alone. The internal display is never made brighter by enabling savings, and Intel AX211 transmit changes still ask before a possible disconnect.
- Power Saving checks its CPU settings once after selection and restores them if Windows or Lenovo replaced them. Watchlist scans run less often in Power Saving or the tray, and routine Lenovo battery-care queries are limited to once every three minutes unless the power source changes. Manual refresh still checks Smart Charge immediately.
- Quiet Fan requests Windows Best power efficiency for Lenovo Intelligent Cooling. High and Balanced allow 100% maximum state and prefer E-cores for short threads. High requests clock ceilings of 3.7 GHz P / 3.0 GHz E, while Balanced requests 3.5 GHz P / 2.8 GHz E. Power Saving keeps the same CPU limits in both fan states. With Quiet Fan off, the CPU plan editor can optionally use Windows Balanced instead of Best power efficiency for Power Saving.
- High Performance requests EPP 35 normally and 45 with Quiet Fan. Balanced requests 60 and Power Saving requests 80 in both fan states. The same EPP values are requested on AC and battery.
- Includes tray controls, global hotkeys, Quiet Fan, and battery time display. Startup is configured in the main window. Profiles are selected manually; plugging or unplugging never switches the app's profile.
- **Show power telemetry** controls battery and CPU package watt readings in the window and tray, independently of the selected profile. Turning it off stops Intel energy meter sampling without disabling battery time estimates or calibration. When enabled, the CPU package meter reuses battery refreshes, reads no more than once per 9 seconds, and pauses when the screen is off. Package power is not total laptop draw.
- Shows and toggles Lenovo Smart Charge in Battery Care where supported. Smart Charge uses Lenovo's 75-80% automatic limit.
- On the laptop with the Wacom and Intel sensor instance IDs from the `PC Control` shortcuts, press `Alt+Shift+1` to enable the digitizer and rotation sensor. Press `Alt+Shift+2` to disable both and request the laptop layout in Windows 11. The main window shows the device and Windows posture states separately. Both actions are also available in the window and tray menu. If the old desktop shortcuts already own those keys, clear their shortcut keys and restart the app.
- Persists settings in `%AppData%\Windows Power Turner\settings.json`.
- Writes a debug log to `%AppData%\Windows Power Turner\windows_power_turner.log`.

The defaults are based on measurements from a ThinkPad X13 2-in-1 Gen 5 (Core Ultra 7 165U). The updated clock requests target the regular E-core's measured efficiency plateau in the AC Core Sweep; they are not a confirmed battery-life or sustained-performance improvement. Select a tier after upgrading to apply its defaults if it has no saved override. To keep custom settings and adopt only the new ceilings, edit those fields in **CPU Plan Settings**. The app adds no load watcher and does not adjust firmware limits.

## Power Calibration

Open **Benchmark > Start Benchmark** for the focused Balanced strategy test. It compares stock Windows Balanced and Best power efficiency, saved Turner Balanced with Quiet Fan off and on, and two temporary variants that keep the same Turner Balanced CPU settings but request Windows Balanced or Best performance. Each setting gets three passes in varied order: 45 seconds with no test load, 24 equal 32 MiB SHA-256 tasks on one unpinned thread with fixed gaps and a 2-second final tail, then separate 20-second runs with one and up to three unpinned workers. The first graph shows energy per task versus p95 time from scheduled dispatch through completion.

The test flags a candidate to retest only if all three passes save at least 5% package energy per short task, with no more than 10% higher p95 response, 10% lower single-thread throughput, or 5% higher idle power than saved Turner Balanced. Idle uses battery watts on battery and CPU package watts on AC. Missing data, failed policy verification, idle windows over 2% CPU, or mismatched burst timing/starting temperature are not used to pick a candidate. Nothing is applied. Equal-work SHA-256 is a repeatable proxy, not a battery-life or app-specific workload score.

Use **Single vs. multithread efficiency** to compare work per CPU-package joule over the final 10 seconds of each load. It only plots settings with all repeats valid for both loads. Separate views show throughput and watts for each worker count; the daily-use recommendation does not combine the scores. Select **All presets and Windows defaults** to compare all presets in two passes. **Also test all logical CPUs** adds the full-load test if it would use more workers than the moderate run.

Select **Balanced CPU tuning (96% max state)** to compare temporary CPU limits against saved Balanced, Balanced + Quiet Fan, and Windows Best power efficiency. One variant limits the E-classes to 96% and preserves the saved P-class maximum; the other limits all classes to at most 96%. Windows mode, EPP, clock targets, and parking settings stay unchanged for the variants. A candidate needs at least 5% more multithread work per joule and 95% of saved Balanced's multithread speed in every paired pass, with no more than 10% worse short-task latency or single-thread speed and 5% higher short-task energy or idle draw. The maximum state is a request to Windows, not a measured clock. No settings are applied automatically.

**Core parking at 8 W and 16 W (AC)** tests one change: lower the actual plan's `CPHEADROOM` by 15 percentage points on a temporary copy. It pairs saved Balanced + Quiet Fan with its own variant at 8 W, and Windows Best power efficiency with its own variant at 16 W. These are observed CPU-package targets for three unpinned workers on this laptop, not PL1 limits or wall power. The test leaves clock requests, EPP, scheduling preferences and thermal protection alone. The log shows system-wide busy and unparked percentages by core group; those snapshots do not identify which core ran a worker.

Each target gets its own verdict. In all three matched passes the control must land within 5% of target. In the final 10 seconds the variant must keep throughput, gain at least 5% in GiB/J and draw no more than its paired control. Idle draw and short-task energy may rise at most 5%; burst latency and single-thread speed keep the daily tuning limits above. Missing samples, policy drift or unmatched temperatures make a result inconclusive. Nothing is applied to saved plans and no background monitoring is added.

**Run Core Sweep** is separate: one worker is pinned to a representative CPU from each detected core class. It measures two passes across a range of requested clocks at one EPP, with the same temporary Windows power mode. The plots overlay all classes by observed clock, package power, throughput and energy efficiency. An ignored cap, thermal stop, incomplete pair or unstable clock is not scored. The plotted watts are for the whole CPU package, not just the loaded core.

Allow roughly 30-40 minutes for the focused comparison, or 10-15 for Core Sweep, longer if cooling is needed. Keep Energy Saver off, leave background telemetry running, keep brightness and the power source fixed, and leave the laptop untouched. Both tests save reports and restore the original plan and modes. They do not apply recommendations or overwrite saved peripheral settings, brightness, or transmit power.

Open **CPU Calibration** for one combined test. Allow roughly 45-90 minutes per power source. Start on AC and optionally continue unplugged, or start on battery with at least 25% charge. Keep Windows Energy Saver off, leave telemetry running, and keep brightness and the power source fixed during each phase. Final validation uses the current Quiet Fan state; change it before starting a separate run for the other state.

1. A temporary Best Performance configuration with turbo allowed and all cores eligible measures a grid of requested caps and EPP levels on one representative CPU per detected class. Where the Meteor Lake topology is recognized, P-, E-, and LP E-cores are labeled separately; other hardware uses Windows topology groups. The CSV records measured clock, busy time, throughput, package watts, and work per joule over the final ten seconds of each 12-second sample. Invalid or unenforced points remain in the report but are not ranked.
2. The same Windows mode screens selected CPU state limits, boost policies, core placement, parking ceilings, headroom, and unpark/re-park behavior. This is a staged search of the app's settings, not an exhaustive sweep of every Windows or firmware parameter.
3. Baselines and finalists run twice in each preset's own Windows mode. High emphasizes burst speed and the final ten seconds of sustained work; Balanced emphasizes work per joule; Power Saving emphasizes idle draw with latency and performance guardrails. Two passes hold the Power Saving CPU settings fixed across Windows Best power efficiency, Balanced, and Best Performance, measuring sustained work and LP E-core clocks where detected. The run keeps the baseline when valid repeats do not support a change. AC tests measure CPU-package energy, not whole-laptop draw, and sustained watts are not a PL1 register reading. Battery recommendations additionally use discharge readings.

Open **CPU Plan Settings** to compare or edit High, Balanced, and Power Saving side by side or see **Core Curves**. Choose an AC or battery report and the matching fan view, load suggestions into the draft, review, and save. Saved values are fixed for AC and battery, and only take effect on your next preset selection. High and Balanced can have separate Quiet Fan values; Power Saving is shared. The editor exposes P/E ceilings and EPP, state limits, boost, scheduling and parking. On the tested Intel platform, the regular and LP E-cores share an app-level E policy. A cap of 0 MHz removes that app ceiling.

Calibration never alters PL1/PL2, disables thermal protection, changes peripherals, or applies recommendations. Loads stop at an 86 C ACPI zone reading or reported throttling. The original plan, CPU indexes and both configured power modes are restored; restart the app to recover after interruption. Reports are in `%AppData%\Windows Power Turner\Calibration`. Targeted legacy diagnostics remain in `tests/Invoke-PowerCalibration.ps1`.

## Python Prototype

The prototype is optional. To run its tests:

```powershell
python -m pip install -e .[dev]
python -m unittest discover -s tests -p "test_power_*.py"
```
