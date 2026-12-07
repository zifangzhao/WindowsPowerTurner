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

## GitHub Pages Manual

A static manual site is available under `docs/`. The repository includes `.github/workflows/pages.yml` to deploy that folder with GitHub Pages on pushes to `main`. In the repository's GitHub Pages settings, set **Source** to **GitHub Actions** so the workflow can publish the manual.

## Behavior

- Creates and reuses a `Windows Power Turner Calibrated` scheme based on Windows Balanced. Leaves the previous app scheme and normal Windows plans in place.
- Provides fixed CPU presets for `High Performance`, `Balanced`, and `Power Saving`. High allows P-core turbo on supported hybrid processors and retains the 96% maximum state for the other cores. Balanced favors work per watt, and Power Saving favors the lowest draw. The presets do not poll load or set a firmware watt limit.
- Quiet Fan applies a lower-power CPU policy and requests Windows Best Power Efficiency. Turning it off restores the selected tier, and enabling it on Power Saving never raises the CPU limits.
- Includes tray controls, global hotkeys, quiet fan mode, AC/battery auto switching, auto sleep controls, startup integration, and battery time display.
- Exposes Lenovo Battery Care in the main window, including the 75-80% charge threshold where supported.
- On the laptop with the Wacom and Intel sensor instance IDs from the `PC Control` shortcuts, press `Alt+Shift+1` to enable the digitizer and rotation sensor. Press `Alt+Shift+2` to disable both and request the laptop layout in Windows 11. The main window shows the device and Windows posture states separately. Both actions are also available in the window and tray menu. If the old desktop shortcuts already own those keys, clear their shortcut keys and restart the app.
- Persists settings in `%AppData%\Windows Power Turner\settings.json`.
- Writes a debug log to `%AppData%\Windows Power Turner\windows_power_turner.log`.

The CPU presets were calibrated on a ThinkPad X13 2-in-1 Gen 5 (Core Ultra 7 165U), using CPU package energy and SHA-256 throughput at 10 seconds and under sustained load. Other workloads, battery operation, and firmware can behave differently. Select a tier once after upgrading if automatic profile switching is off.

## Python Prototype

The prototype is optional. To run its tests:

```powershell
python -m pip install -e .[dev]
python -m unittest discover -s tests -p "test_power_*.py"
```
