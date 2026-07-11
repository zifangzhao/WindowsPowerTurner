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

- Creates and reuses a dedicated `Windows Power Turner` power scheme so normal Windows plans stay untouched.
- Provides `High Performance`, `Balanced`, and `Power Saving` tiers with profile-specific CPU state, energy preference, boost, cooling, heterogeneous scheduler, and core parking settings.
- Includes tray controls, global hotkeys, quiet fan mode, AC/battery auto switching, auto sleep controls, startup integration, and battery time display.
- Persists settings in `%AppData%\Windows Power Turner\settings.json`.
- Writes a debug log to `%AppData%\Windows Power Turner\windows_power_turner.log`.

## Python Prototype

The prototype is optional. To run its tests:

```powershell
python -m pip install -e .[dev]
python -m unittest discover -s tests -p "test_power_*.py"
```
