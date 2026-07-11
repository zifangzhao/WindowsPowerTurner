from __future__ import annotations

import argparse
import ctypes
import queue
import subprocess
import sys
import threading
import tkinter as tk
from datetime import datetime
from dataclasses import dataclass, replace
from pathlib import Path
from tkinter import messagebox, ttk

from .profiles import DEFAULT_TIERS, PowerTier
from .tray import WindowsTrayIcon
from .windows_power import PowerCommandError, WindowsPowerBackend


@dataclass(frozen=True)
class StartupRequest:
    tier_key: str | None = None
    tier_target_watts: float | None = None
    enable_efficiency: bool = False
    watchlist: str | None = None
    quiet_fan: bool = False
    auto_source_enabled: bool = False
    auto_source_ac_tier: str | None = None
    auto_source_battery_tier: str | None = None


class PowerTunerApp:
    def __init__(self, root: tk.Tk, startup_request: StartupRequest) -> None:
        self.root = root
        self.startup_request = startup_request
        self.backend = WindowsPowerBackend()
        self.ui_queue: queue.Queue[tuple[str, str]] = queue.Queue()
        self.current_tier: PowerTier | None = None
        self.current_profile_key: str | None = None
        self.current_profile_target_watts: float | None = None
        self.current_cpu_percent = 0
        self.current_source_mode: str | None = None
        self.efficiency_enabled = False
        self.efficiency_watchlist: set[str] = set()
        self.efficiency_handled_processes: dict[int, str] = {}
        self.auto_source_enabled = False
        self.stop_event = threading.Event()
        self.worker: threading.Thread | None = None
        self.target_vars = {
            key: tk.StringVar(value=f"{tier.target_watts:.0f}")
            for key, tier in DEFAULT_TIERS.items()
        }
        self.quiet_fan_var = tk.BooleanVar(value=False)
        self.auto_source_ac_var = tk.StringVar(value="high")
        self.auto_source_battery_var = tk.StringVar(value="low")
        self.watchlist_var = tk.StringVar(
            value=startup_request.watchlist or "Teams.exe, Discord.exe, OneDrive.exe"
        )
        self.watchlist_var.trace_add("write", self._on_watchlist_changed)
        self.scheme_var = tk.StringVar(value="Scheme: unknown")
        self.mode_var = tk.StringVar(value="Mode: idle")
        self.power_source_var = tk.StringVar(value="Power source: unknown")
        self.telemetry_var = tk.StringVar(value="Power monitoring: disabled")
        self.cpu_power_var = tk.StringVar(value="CPU telemetry: disabled")
        self.temp_var = tk.StringVar(value="Temperature telemetry: disabled")
        self.telemetry_source_var = tk.StringVar(value="Telemetry source: disabled for responsiveness")
        self.telemetry_status_var = tk.StringVar(value="Telemetry status: fixed profiles only")
        self.cpu_var = tk.StringVar(value="CPU cap: not applied")
        self.efficiency_var = tk.StringVar(value="Efficiency rules: off")
        self.admin_var = tk.StringVar(value=self._build_admin_label())
        self.log_text: tk.Text | None = None
        self.debug_log_path = Path.cwd() / "power_tuner_debug.log"
        self.is_hidden_to_tray = False
        self.tray_icon = WindowsTrayIcon("ThinkPad Power Tuner", self._queue_tray_command)

        self.root.title("AutoResearch Power Tuner")
        self.root.geometry("860x620")
        self.root.minsize(760, 520)

        self._build_ui()
        self._refresh_scheme()
        self.tray_icon.start()
        self.root.after(500, self._flush_logs)
        self.root.after(300, self._apply_startup_request)
        self.root.bind("<Unmap>", self._on_root_unmap)
        self.root.protocol("WM_DELETE_WINDOW", self._on_close)

    def _build_ui(self) -> None:
        style = ttk.Style(self.root)
        try:
            style.theme_use("clam")
        except tk.TclError:
            pass

        shell = ttk.Frame(self.root, padding=20)
        shell.pack(fill="both", expand=True)

        title = ttk.Label(
            shell,
            text="ThinkPad Power Tuner",
            font=("Segoe UI Semibold", 20),
        )
        title.pack(anchor="w")

        subtitle = ttk.Label(
            shell,
            text=(
                "Fast fixed-profile power tuning for ThinkPads. "
                "Power and temperature monitoring are intentionally disabled for responsiveness."
            ),
            wraplength=780,
            justify="left",
        )
        subtitle.pack(anchor="w", pady=(6, 14))

        status = ttk.Frame(shell)
        status.pack(fill="x", pady=(0, 16))
        for column in range(2):
            status.columnconfigure(column, weight=1)

        ttk.Label(status, textvariable=self.admin_var).grid(row=0, column=0, sticky="w", padx=(0, 12))
        ttk.Label(status, textvariable=self.scheme_var).grid(row=0, column=1, sticky="w")
        ttk.Label(status, textvariable=self.mode_var).grid(row=1, column=0, sticky="w", padx=(0, 12), pady=(4, 0))
        ttk.Label(status, textvariable=self.telemetry_var).grid(row=1, column=1, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.cpu_var).grid(row=2, column=0, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.efficiency_var).grid(row=2, column=1, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.power_source_var).grid(row=3, column=0, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.cpu_power_var).grid(row=3, column=1, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.temp_var).grid(row=4, column=0, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.telemetry_source_var).grid(row=4, column=1, sticky="w", pady=(4, 0))
        ttk.Label(status, textvariable=self.telemetry_status_var).grid(
            row=5,
            column=0,
            columnspan=2,
            sticky="w",
            pady=(4, 0),
        )

        tiers = ttk.Frame(shell)
        tiers.pack(fill="x")
        for column in range(3):
            tiers.columnconfigure(column, weight=1)

        for index, tier in enumerate(DEFAULT_TIERS.values()):
            card = ttk.LabelFrame(tiers, text=tier.label, padding=14)
            card.grid(row=0, column=index, sticky="nsew", padx=(0 if index == 0 else 8, 0), pady=(0, 16))

            ttk.Label(card, text=tier.description, wraplength=220, justify="left").pack(anchor="w")
            ttk.Label(card, text="Target watts").pack(anchor="w", pady=(12, 4))
            ttk.Entry(card, textvariable=self.target_vars[tier.key], width=10).pack(anchor="w")
            ttk.Label(
                card,
                text=(
                    f"CPU window {tier.min_cpu_percent}-{tier.max_cpu_percent}% | "
                    f"EPP {tier.epp} | Boost {tier.boost_mode}"
                ),
                wraplength=220,
                justify="left",
            ).pack(anchor="w", pady=(10, 10))
            ttk.Button(card, text=f"Apply {tier.label}", command=lambda tier=tier: self.apply_tier(tier)).pack(
                anchor="w"
            )

        actions = ttk.Frame(shell)
        actions.pack(fill="x", pady=(0, 12))
        ttk.Button(actions, text="Telemetry Disabled", command=self.refresh_telemetry).pack(side="left")
        ttk.Button(actions, text="Stop Automation", command=self.stop_tuning).pack(side="left", padx=(8, 0))
        ttk.Button(actions, text="Refresh Scheme", command=self._refresh_scheme).pack(side="left", padx=(8, 0))
        ttk.Button(actions, text="Open Debug Log", command=self.open_debug_log).pack(side="left", padx=(8, 0))
        ttk.Button(actions, text="Minimize to Tray", command=self.hide_to_tray).pack(side="left", padx=(8, 0))

        thermal = ttk.LabelFrame(shell, text="Thermal Behavior", padding=14)
        thermal.pack(fill="x", pady=(0, 12))
        ttk.Checkbutton(
            thermal,
            text="Quiet Fan Bias (prefer passive cooling and softer boost behavior)",
            variable=self.quiet_fan_var,
            command=self._on_quiet_fan_changed,
        ).pack(anchor="w")
        auto_row = ttk.Frame(thermal)
        auto_row.pack(fill="x", pady=(10, 0))
        ttk.Label(auto_row, text="AC profile").pack(side="left")
        ttk.Combobox(
            auto_row,
            textvariable=self.auto_source_ac_var,
            values=list(DEFAULT_TIERS.keys()),
            state="readonly",
            width=10,
        ).pack(side="left", padx=(8, 16))
        ttk.Label(auto_row, text="Battery profile").pack(side="left")
        ttk.Combobox(
            auto_row,
            textvariable=self.auto_source_battery_var,
            values=list(DEFAULT_TIERS.keys()),
            state="readonly",
            width=10,
        ).pack(side="left", padx=(8, 16))
        ttk.Button(
            auto_row,
            text="Enable Auto AC/Battery Switching",
            command=self.enable_auto_source_switching,
        ).pack(side="left")
        ttk.Button(
            auto_row,
            text="Disable Auto Switching",
            command=self.disable_auto_source_switching,
        ).pack(side="left", padx=(8, 0))

        efficiency = ttk.LabelFrame(shell, text="Auto Efficiency Mode", padding=14)
        efficiency.pack(fill="x", pady=(0, 12))
        ttk.Label(
            efficiency,
            text=(
                "List background or low-importance apps here. The app will watch for matching process names "
                "and apply Windows efficiency mode plus below-normal priority automatically."
            ),
            wraplength=780,
            justify="left",
        ).pack(anchor="w")
        ttk.Label(efficiency, text="Process names").pack(anchor="w", pady=(12, 4))
        ttk.Entry(efficiency, textvariable=self.watchlist_var).pack(fill="x")
        efficiency_actions = ttk.Frame(efficiency)
        efficiency_actions.pack(fill="x", pady=(10, 0))
        ttk.Button(
            efficiency_actions,
            text="Enable Auto Efficiency",
            command=self.enable_efficiency_watchlist,
        ).pack(side="left")
        ttk.Button(
            efficiency_actions,
            text="Disable Auto Efficiency",
            command=self.disable_efficiency_watchlist,
        ).pack(side="left", padx=(8, 0))

        log_box = ttk.LabelFrame(shell, text="Activity", padding=10)
        log_box.pack(fill="both", expand=True)
        self.log_text = tk.Text(log_box, height=16, wrap="word", bg="#faf7f2")
        self.log_text.pack(fill="both", expand=True)
        self.log("Ready. Pick High, Mid, or Low to create the managed tuning scheme.")
        self.log("Power and temperature monitoring are disabled to keep the app responsive.")
        self.log(f"Debug log file: {self.debug_log_path}")

    def apply_tier(self, base_tier: PowerTier) -> None:
        target_override = self._read_target_value(base_tier)
        relaunch_args = ["--startup-tier", base_tier.key]
        if target_override is not None:
            relaunch_args.extend(["--startup-tier-watts", f"{target_override:.2f}"])
        if not self._ensure_admin_for_action("Applying power tiers", relaunch_args):
            return
        self._apply_tier_internal(base_tier, target_override)

    def _apply_tier_internal(self, base_tier: PowerTier, target_override: float | None = None) -> None:
        self.log(f"Applying {base_tier.label} tier.")
        target = target_override if target_override is not None else self._read_target_value(base_tier)
        if target is None:
            messagebox.showerror("Invalid watts", f"Enter a positive watt value for {base_tier.label}.")
            return

        tier = replace(base_tier, target_watts=target)
        tier = self._with_current_thermal_bias(tier)
        try:
            scheme = self.backend.apply_tier(tier, tier.start_cpu_percent)
        except PowerCommandError as exc:
            messagebox.showerror("Power configuration failed", str(exc))
            self.log(f"Failed to apply {tier.label}: {exc}")
            return

        self.current_tier = tier
        self.current_profile_key = base_tier.key
        self.current_profile_target_watts = target
        self.current_cpu_percent = tier.start_cpu_percent
        self.scheme_var.set(f"Scheme: {scheme.name}")
        self.mode_var.set(f"Mode: {tier.label} ({tier.target_watts:.1f} W target)")
        self.cpu_var.set(f"CPU cap: {self.current_cpu_percent}%")
        self.tray_icon.update_tooltip(
            f"{tier.label} mode | {tier.target_watts:.1f} W | CPU {self.current_cpu_percent}%"
        )
        self.log(
            f"{tier.label} applied at {tier.target_watts:.1f} W target with an initial CPU cap of "
            f"{self.current_cpu_percent}%."
        )
        self.log("Fixed-profile mode is active. No live power or temperature monitoring will run.")
        self._start_worker()
        self._apply_telemetry_disabled_state()

    def refresh_telemetry(self) -> None:
        self._apply_telemetry_disabled_state()
        self.log("Power and temperature monitoring are disabled for responsiveness.")

    def stop_tuning(self) -> None:
        self.current_tier = None
        self.current_profile_key = None
        self.current_profile_target_watts = None
        self.current_source_mode = None
        self.mode_var.set("Mode: idle")
        self.tray_icon.update_tooltip("ThinkPad Power Tuner | idle")
        if not self.efficiency_enabled:
            self.stop_event.set()
        self.log("Automation stopped. The managed power scheme remains active until you change it.")

    def enable_efficiency_watchlist(self) -> None:
        relaunch_args = [
            "--startup-enable-efficiency",
            "--startup-watchlist",
            self.watchlist_var.get(),
        ]
        if not self._ensure_admin_for_action("Auto efficiency mode", relaunch_args):
            return
        self._enable_efficiency_watchlist_internal()

    def _enable_efficiency_watchlist_internal(self) -> None:
        watchlist = self._parse_watchlist()
        if not watchlist:
            messagebox.showerror("No apps listed", "Enter one or more process names such as Discord.exe.")
            return
        self.efficiency_enabled = True
        self.efficiency_watchlist = watchlist
        self._reconcile_efficiency_assignments(watchlist)
        self.efficiency_var.set("Efficiency rules: " + ", ".join(sorted(self.efficiency_watchlist)))
        self.log("Auto efficiency mode enabled for: " + ", ".join(sorted(self.efficiency_watchlist)))
        self._start_worker()
        self._apply_efficiency_rules()

    def disable_efficiency_watchlist(self) -> None:
        self._restore_managed_efficiency_processes()
        self.efficiency_enabled = False
        self.efficiency_watchlist.clear()
        if self.current_tier is None:
            self.stop_event.set()
        self.efficiency_var.set("Efficiency rules: off")
        self.log("Auto efficiency mode disabled.")

    def enable_auto_source_switching(self) -> None:
        relaunch_args = [
            "--startup-auto-source",
            "--startup-ac-tier",
            self.auto_source_ac_var.get(),
            "--startup-battery-tier",
            self.auto_source_battery_var.get(),
        ]
        if self.quiet_fan_var.get():
            relaunch_args.append("--startup-quiet-fan")
        if not self._ensure_admin_for_action("Automatic AC/battery switching", relaunch_args):
            return
        self.auto_source_enabled = True
        self.log(
            "Automatic source switching enabled: "
            f"AC={self.auto_source_ac_var.get()} | battery={self.auto_source_battery_var.get()}."
        )
        self._start_worker()
        self._apply_power_source_profile(force=True)

    def disable_auto_source_switching(self) -> None:
        self.auto_source_enabled = False
        self.current_source_mode = None
        self.log("Automatic AC/battery switching disabled.")

    def _on_quiet_fan_changed(self) -> None:
        state = "enabled" if self.quiet_fan_var.get() else "disabled"
        self.log(f"Quiet fan bias {state}.")
        if self.auto_source_enabled:
            self._apply_power_source_profile(force=True)
            return
        if self.current_profile_key is not None:
            base_tier = DEFAULT_TIERS[self.current_profile_key]
            self.log(f"Reapplying {base_tier.label} so the quiet-fan change takes effect.")
            self._apply_tier_internal(base_tier, self.current_profile_target_watts)
        else:
            self.log("Quiet fan bias will take effect the next time you apply a profile.")

    def _start_worker(self) -> None:
        self.stop_event.set()
        if self.worker and self.worker.is_alive():
            self.worker.join(timeout=0.5)
        self.stop_event = threading.Event()
        self.worker = threading.Thread(target=self._automation_loop, daemon=True)
        self.worker.start()

    def _automation_loop(self) -> None:
        while not self.stop_event.wait(5):
            if self.auto_source_enabled:
                self._apply_power_source_profile()

            if self.efficiency_enabled and self.efficiency_watchlist:
                self._apply_efficiency_rules()

    def _apply_efficiency_rules(self) -> None:
        try:
            processes = self.backend.list_processes()
        except PowerCommandError as exc:
            self.ui_queue.put(("log", f"Could not scan processes for efficiency mode: {exc}"))
            return

        self._reconcile_efficiency_assignments(self.efficiency_watchlist, processes)
        matching = [
            (pid, name)
            for pid, name in processes
            if name.lower() in self.efficiency_watchlist
        ]
        if not matching:
            return

        for pid, name in matching:
            normalized_name = name.lower()
            if pid in self.efficiency_handled_processes:
                continue
            try:
                self.backend.enable_efficiency_mode(pid)
            except PowerCommandError as exc:
                self.ui_queue.put(("log", f"Could not set efficiency mode for {name} ({pid}): {exc}"))
                continue
            self.efficiency_handled_processes[pid] = normalized_name
            self.ui_queue.put(("log", f"Enabled efficiency mode for {name} ({pid})."))

    def _reconcile_efficiency_assignments(
        self,
        watchlist: set[str],
        processes: list[tuple[int, str]] | None = None,
    ) -> None:
        if not self.efficiency_handled_processes:
            return

        if processes is None:
            try:
                processes = self.backend.list_processes()
            except PowerCommandError as exc:
                self.ui_queue.put(("log", f"Could not scan processes for efficiency mode cleanup: {exc}"))
                return

        current_processes = {pid: name.lower() for pid, name in processes}
        for pid, expected_name in list(self.efficiency_handled_processes.items()):
            current_name = current_processes.get(pid)
            if current_name != expected_name:
                self.efficiency_handled_processes.pop(pid, None)
                continue

            if current_name in watchlist:
                continue

            try:
                self.backend.disable_efficiency_mode(pid)
            except PowerCommandError as exc:
                self.ui_queue.put(("log", f"Could not restore normal mode for {current_name} ({pid}): {exc}"))
            else:
                self.ui_queue.put(("log", f"Restored normal mode for {current_name} ({pid})."))
            finally:
                self.efficiency_handled_processes.pop(pid, None)

    def _restore_managed_efficiency_processes(self) -> None:
        self._reconcile_efficiency_assignments(set())

    def _refresh_scheme(self) -> None:
        try:
            scheme = self.backend.get_active_scheme()
        except PowerCommandError as exc:
            self.scheme_var.set("Scheme: unavailable")
            self.log(f"Could not read active power scheme: {exc}")
            return
        self.scheme_var.set(f"Scheme: {scheme.name}")

    def _flush_logs(self) -> None:
        while True:
            try:
                event, value = self.ui_queue.get_nowait()
            except queue.Empty:
                break
            if event == "log":
                self.log(value)
            elif event == "tooltip":
                self.tray_icon.update_tooltip(value)
            elif event == "tray":
                self._handle_tray_command(value)
        self.root.after(500, self._flush_logs)

    def log(self, message: str) -> None:
        timestamped = f"[{datetime.now().strftime('%Y-%m-%d %H:%M:%S')}] {message}"
        self._append_debug_log(timestamped)
        print(timestamped, file=sys.stderr, flush=True)
        if not self.log_text:
            return
        self.log_text.insert("end", timestamped + "\n")
        self.log_text.see("end")

    def _append_debug_log(self, message: str) -> None:
        try:
            self.debug_log_path.parent.mkdir(parents=True, exist_ok=True)
            with self.debug_log_path.open("a", encoding="utf-8") as handle:
                handle.write(message + "\n")
        except OSError:
            pass

    def _is_admin(self) -> bool:
        try:
            return bool(ctypes.windll.shell32.IsUserAnAdmin())
        except Exception:
            return False

    def _build_admin_label(self) -> str:
        return "Privileges: administrator" if self._is_admin() else "Privileges: standard user"

    def _ensure_admin_for_action(self, action_name: str, relaunch_args: list[str] | None = None) -> bool:
        if self._is_admin():
            return True

        should_relaunch = messagebox.askyesno(
            "Administrator Required",
            f"{action_name} needs administrator privileges.\n\nRelaunch the app as administrator now?",
        )
        if not should_relaunch:
            self.log(f"{action_name} was cancelled because the app is not elevated.")
            return False

        if self._relaunch_as_admin(relaunch_args or []):
            self.log("Relaunching as administrator.")
            self.quit_app()
            return False

        messagebox.showerror(
            "Elevation Failed",
            "Windows did not launch the elevated copy. Please run the app as administrator.",
        )
        self.log("Administrator relaunch failed.")
        return False

    def _relaunch_as_admin(self, extra_args: list[str]) -> bool:
        params = subprocess.list2cmdline(["-m", "autoresearch.power_tuner.app", *sys.argv[1:], *extra_args])
        result = ctypes.windll.shell32.ShellExecuteW(
            None,
            "runas",
            sys.executable,
            params,
            None,
            1,
        )
        return result > 32

    def _on_close(self) -> None:
        if self.is_hidden_to_tray or self.root.state() == "iconic":
            self.quit_app()
            return
        self.hide_to_tray()

    def _on_root_unmap(self, _event: tk.Event) -> None:
        if self.root.state() == "iconic" and not self.is_hidden_to_tray:
            self.hide_to_tray()

    def hide_to_tray(self) -> None:
        if self.is_hidden_to_tray:
            return
        self.is_hidden_to_tray = True
        self.root.withdraw()
        self.log("App hidden to tray. Double-click the tray icon to reopen it.")

    def show_from_tray(self) -> None:
        self.is_hidden_to_tray = False
        self.root.deiconify()
        self.root.state("normal")
        self.root.lift()
        self.root.focus_force()

    def open_debug_log(self) -> None:
        try:
            self.debug_log_path.touch(exist_ok=True)
            if sys.platform.startswith("win"):
                import os

                os.startfile(self.debug_log_path)
            self.log("Opened debug log file.")
        except OSError as exc:
            self.log(f"Could not open debug log file: {exc}")

    def quit_app(self) -> None:
        self._restore_managed_efficiency_processes()
        self.stop_event.set()
        self.tray_icon.stop()
        self.root.destroy()

    def _on_watchlist_changed(self, *_args: object) -> None:
        if not self.efficiency_enabled:
            return

        self.efficiency_watchlist = self._parse_watchlist()
        self._reconcile_efficiency_assignments(self.efficiency_watchlist)
        self.efficiency_var.set(
            "Efficiency rules: " + ", ".join(sorted(self.efficiency_watchlist))
            if self.efficiency_watchlist
            else "Efficiency rules: off"
        )
        self._apply_efficiency_rules()

    def _parse_watchlist(self) -> set[str]:
        return {
            item.strip().lower()
            for item in self.watchlist_var.get().split(",")
            if item.strip()
        }

    def _read_target_value(self, tier: PowerTier) -> float | None:
        try:
            target = float(self.target_vars[tier.key].get().strip())
            if target <= 0:
                raise ValueError
            return target
        except ValueError:
            return None

    def _with_current_thermal_bias(self, tier: PowerTier) -> PowerTier:
        return tier.with_quiet_fan_bias() if self.quiet_fan_var.get() else tier

    def _apply_telemetry_disabled_state(self) -> None:
        self.telemetry_var.set("Power monitoring: disabled")
        self.cpu_power_var.set("CPU telemetry: disabled")
        self.temp_var.set("Temperature telemetry: disabled")
        self.telemetry_source_var.set("Telemetry source: disabled for responsiveness")
        self.telemetry_status_var.set("Telemetry status: fixed profiles only")

    def _queue_tray_command(self, command: str) -> None:
        self.ui_queue.put(("tray", command))

    def _handle_tray_command(self, command: str) -> None:
        if command == "open":
            self.show_from_tray()
        elif command in DEFAULT_TIERS:
            self.apply_tier(DEFAULT_TIERS[command])
            self.show_from_tray()
        elif command == "stop":
            self.stop_tuning()
        elif command == "exit":
            self.quit_app()

    def _apply_startup_request(self) -> None:
        if self.startup_request.watchlist:
            self.watchlist_var.set(self.startup_request.watchlist)

        if self.startup_request.quiet_fan:
            self.quiet_fan_var.set(True)

        if self.startup_request.enable_efficiency:
            self._enable_efficiency_watchlist_internal()

        if self.startup_request.auto_source_enabled:
            if self.startup_request.auto_source_ac_tier:
                self.auto_source_ac_var.set(self.startup_request.auto_source_ac_tier)
            if self.startup_request.auto_source_battery_tier:
                self.auto_source_battery_var.set(self.startup_request.auto_source_battery_tier)
            self.enable_auto_source_switching()

        if self.startup_request.tier_key and self.startup_request.tier_key in DEFAULT_TIERS:
            tier = DEFAULT_TIERS[self.startup_request.tier_key]
            if self.startup_request.tier_target_watts is not None:
                self.target_vars[tier.key].set(f"{self.startup_request.tier_target_watts:.2f}")
            self._apply_tier_internal(tier, self.startup_request.tier_target_watts)
        else:
            self._apply_telemetry_disabled_state()

    def _apply_power_source_profile(self, force: bool = False) -> None:
        on_ac_power = self.backend.is_on_ac_power()
        if on_ac_power is None:
            self.power_source_var.set("Power source: unknown")
            self.ui_queue.put(("log", "Power source detection is unavailable, so auto source switching is paused."))
            return

        self.power_source_var.set("Power source: AC" if on_ac_power else "Power source: battery")

        desired_source = "ac" if on_ac_power else "battery"
        if not force and desired_source == self.current_source_mode:
            return

        tier_key = self.auto_source_ac_var.get() if on_ac_power else self.auto_source_battery_var.get()
        tier = DEFAULT_TIERS.get(tier_key)
        if tier is None:
            self.ui_queue.put(("log", f"Unknown auto source tier '{tier_key}'."))
            return

        self.current_source_mode = desired_source
        self.ui_queue.put(("log", f"Power source changed to {desired_source}. Applying {tier.label} profile."))
        self.root.after(0, lambda: self._apply_tier_internal(tier))


def parse_startup_request(argv: list[str]) -> StartupRequest:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--startup-tier", choices=tuple(DEFAULT_TIERS.keys()))
    parser.add_argument("--startup-tier-watts", type=float)
    parser.add_argument("--startup-enable-efficiency", action="store_true")
    parser.add_argument("--startup-watchlist")
    parser.add_argument("--startup-quiet-fan", action="store_true")
    parser.add_argument("--startup-auto-source", action="store_true")
    parser.add_argument("--startup-ac-tier", choices=tuple(DEFAULT_TIERS.keys()))
    parser.add_argument("--startup-battery-tier", choices=tuple(DEFAULT_TIERS.keys()))
    args, _unknown = parser.parse_known_args(argv)
    return StartupRequest(
        tier_key=args.startup_tier,
        tier_target_watts=args.startup_tier_watts,
        enable_efficiency=args.startup_enable_efficiency,
        watchlist=args.startup_watchlist,
        quiet_fan=args.startup_quiet_fan,
        auto_source_enabled=args.startup_auto_source,
        auto_source_ac_tier=args.startup_ac_tier,
        auto_source_battery_tier=args.startup_battery_tier,
    )


def main() -> None:
    root = tk.Tk()
    app = PowerTunerApp(root, parse_startup_request(sys.argv[1:]))
    root.mainloop()


if __name__ == "__main__":
    main()
