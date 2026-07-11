from __future__ import annotations

import csv
import ctypes
import json
import platform
import re
import subprocess
from dataclasses import dataclass
from io import StringIO
from ctypes import wintypes

from .hwinfo_shared import HWiNFOSharedMemory
from .profiles import PowerTier

SUB_PROCESSOR = "54533251-82be-4824-96c1-47b60b740d00"
PROCTHROTTLEMIN = "893dee8e-2bef-41e0-89c6-b55d0929964c"
PROCTHROTTLEMAX = "bc5038f7-23e0-4960-96da-33abaf5935ec"
SYSTEMCOOLINGPOLICY = "94d3a615-a899-4ac5-ae2b-e4d8f634367f"
PERFEPP = "36687f9e-e3a5-4dbf-b1dc-15eb381c6863"
PERFBOOSTMODE = "be337238-0d82-4146-a960-4f3749d470c7"
SHORTSCHEDPOLICY = "SHORTSCHEDPOLICY"
SCHEDPOLICY = "SCHEDPOLICY"
HETEROPOLICY = "HETEROPOLICY"
CPMINCORES = "CPMINCORES"
IDLEDISABLE = "IDLEDISABLE"
SHORTTHREADARCHCLASSLOWERTHRESHOLD = "SHORTTHREADARCHCLASSLOWERTHRESHOLD"
SHORTTHREADARCHCLASSUPPERTHRESHOLD = "SHORTTHREADARCHCLASSUPPERTHRESHOLD"
LONGTHREADARCHCLASSLOWERTHRESHOLD = "LONGTHREADARCHCLASSLOWERTHRESHOLD"
LONGTHREADARCHCLASSUPPERTHRESHOLD = "LONGTHREADARCHCLASSUPPERTHRESHOLD"
SETTING_PATH_SEPARATOR = "|"

GUID_PATTERN = re.compile(r"([0-9a-fA-F-]{36})")

PROCESS_SET_INFORMATION = 0x0200
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
IDLE_PRIORITY_CLASS = 0x00000040
NORMAL_PRIORITY_CLASS = 0x00000020
PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1
PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1
PROCESS_POWER_THROTTLING_CLASS = 4

kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
powrprof = ctypes.WinDLL("powrprof", use_last_error=True)
kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
kernel32.OpenProcess.restype = wintypes.HANDLE
kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
kernel32.CloseHandle.restype = wintypes.BOOL
kernel32.SetPriorityClass.argtypes = [wintypes.HANDLE, wintypes.DWORD]
kernel32.SetPriorityClass.restype = wintypes.BOOL
kernel32.SetProcessInformation.argtypes = [
    wintypes.HANDLE,
    ctypes.c_int,
    wintypes.LPVOID,
    wintypes.DWORD,
]
kernel32.SetProcessInformation.restype = wintypes.BOOL
powrprof.CallNtPowerInformation.argtypes = [
    ctypes.c_int,
    wintypes.LPVOID,
    wintypes.ULONG,
    wintypes.LPVOID,
    wintypes.ULONG,
]
powrprof.CallNtPowerInformation.restype = wintypes.ULONG


class PROCESS_POWER_THROTTLING_STATE(ctypes.Structure):
    _fields_ = [
        ("Version", wintypes.ULONG),
        ("ControlMask", wintypes.ULONG),
        ("StateMask", wintypes.ULONG),
    ]


class SYSTEM_BATTERY_STATE(ctypes.Structure):
    _fields_ = [
        ("AcOnLine", ctypes.c_ubyte),
        ("BatteryPresent", ctypes.c_ubyte),
        ("Charging", ctypes.c_ubyte),
        ("Discharging", ctypes.c_ubyte),
        ("Spare1", ctypes.c_ubyte * 3),
        ("Tag", ctypes.c_ubyte),
        ("MaxCapacity", wintypes.DWORD),
        ("RemainingCapacity", wintypes.DWORD),
        ("Rate", ctypes.c_long),
        ("EstimatedTime", wintypes.DWORD),
        ("DefaultAlert1", wintypes.DWORD),
        ("DefaultAlert2", wintypes.DWORD),
    ]


class PowerCommandError(RuntimeError):
    """Raised when Windows power tooling reports a failure."""


@dataclass(frozen=True)
class PowerScheme:
    guid: str
    name: str
    active: bool


@dataclass(frozen=True)
class HardwareTelemetry:
    system_watts: float | None
    cpu_package_watts: float | None
    cpu_package_temp_c: float | None
    source: str
    status: str
    on_ac_power: bool | None


def select_sensor_value(
    sensors: list[dict[str, object]],
    sensor_type: str,
    preferred_patterns: tuple[str, ...],
    fallback_patterns: tuple[str, ...] = (),
) -> float | None:
    candidates = []
    for sensor in sensors:
        if str(sensor.get("SensorType", "")).lower() != sensor_type.lower():
            continue
        name = str(sensor.get("Name", ""))
        value = sensor.get("Value")
        try:
            numeric = float(value)
        except (TypeError, ValueError):
            continue
        candidates.append((name, numeric))

    for patterns in (preferred_patterns, fallback_patterns):
        if not patterns:
            continue
        for pattern in patterns:
            regex = re.compile(pattern, re.IGNORECASE)
            for name, numeric in candidates:
                if regex.search(name):
                    return numeric

    return candidates[0][1] if candidates else None


class WindowsPowerBackend:
    def __init__(self, managed_scheme_name: str = "AutoResearch Power Tuner") -> None:
        self.managed_scheme_name = managed_scheme_name

    def ensure_supported(self) -> None:
        if platform.system() != "Windows":
            raise PowerCommandError("This app only supports Windows.")

    def list_schemes(self) -> list[PowerScheme]:
        output = self._run(["powercfg", "/l"])
        schemes: list[PowerScheme] = []
        for line in output.splitlines():
            match = GUID_PATTERN.search(line)
            if not match:
                continue
            guid = match.group(1)
            name_match = re.search(r"\((.*?)\)", line)
            name = name_match.group(1) if name_match else guid
            schemes.append(PowerScheme(guid=guid, name=name, active="*" in line))
        return schemes

    def get_active_scheme(self) -> PowerScheme:
        for scheme in self.list_schemes():
            if scheme.active:
                return scheme
        raise PowerCommandError("Could not determine the active power scheme.")

    def ensure_managed_scheme(self) -> PowerScheme:
        for scheme in self.list_schemes():
            if scheme.name == self.managed_scheme_name:
                return scheme

        base = self.get_active_scheme()
        duplicate_output = self._run(["powercfg", "/duplicatescheme", base.guid])
        match = GUID_PATTERN.search(duplicate_output)
        if not match:
            raise PowerCommandError("Windows duplicated a scheme but did not return the new GUID.")
        guid = match.group(1)
        self._run(["powercfg", "/changename", guid, self.managed_scheme_name])
        return PowerScheme(guid=guid, name=self.managed_scheme_name, active=False)

    def activate_scheme(self, guid: str) -> None:
        self._run(["powercfg", "/setactive", guid])

    def apply_tier(self, tier: PowerTier, cpu_max_percent: int) -> PowerScheme:
        scheme = self.ensure_managed_scheme()
        self._set_value(scheme.guid, "ac", PROCTHROTTLEMIN, tier.min_cpu_percent)
        self._set_value(scheme.guid, "dc", PROCTHROTTLEMIN, tier.min_cpu_percent)
        self._set_value(scheme.guid, "ac", PROCTHROTTLEMAX, cpu_max_percent)
        self._set_value(scheme.guid, "dc", PROCTHROTTLEMAX, cpu_max_percent)
        self._set_value(scheme.guid, "ac", PERFEPP, tier.epp)
        self._set_value(scheme.guid, "dc", PERFEPP, tier.epp)
        self._set_value(scheme.guid, "ac", PERFBOOSTMODE, tier.boost_mode)
        self._set_value(scheme.guid, "dc", PERFBOOSTMODE, tier.boost_mode)
        self._set_value(scheme.guid, "ac", SYSTEMCOOLINGPOLICY, tier.cooling_policy)
        self._set_value(scheme.guid, "dc", SYSTEMCOOLINGPOLICY, tier.cooling_policy)
        if tier.hetero_policy is not None:
            self._try_set_optional_value(scheme.guid, "ac", HETEROPOLICY, tier.hetero_policy)
            self._try_set_optional_value(scheme.guid, "dc", HETEROPOLICY, tier.hetero_policy)
        self._try_set_optional_value(scheme.guid, "ac", SHORTSCHEDPOLICY, tier.short_sched_policy)
        self._try_set_optional_value(scheme.guid, "dc", SHORTSCHEDPOLICY, tier.short_sched_policy)
        self._try_set_optional_value(scheme.guid, "ac", SCHEDPOLICY, tier.long_sched_policy)
        self._try_set_optional_value(scheme.guid, "dc", SCHEDPOLICY, tier.long_sched_policy)
        if tier.min_cores_percent is not None:
            self._try_set_optional_value(scheme.guid, "ac", CPMINCORES, tier.min_cores_percent)
            self._try_set_optional_value(scheme.guid, "dc", CPMINCORES, tier.min_cores_percent)
        if tier.idle_disable is not None:
            self._try_set_optional_value(scheme.guid, "ac", IDLEDISABLE, tier.idle_disable)
            self._try_set_optional_value(scheme.guid, "dc", IDLEDISABLE, tier.idle_disable)
        if tier.short_thread_arch_class_lower_threshold is not None:
            self._try_set_optional_value(
                scheme.guid,
                "ac",
                SHORTTHREADARCHCLASSLOWERTHRESHOLD,
                tier.short_thread_arch_class_lower_threshold,
            )
            self._try_set_optional_value(
                scheme.guid,
                "dc",
                SHORTTHREADARCHCLASSLOWERTHRESHOLD,
                tier.short_thread_arch_class_lower_threshold,
            )
        if tier.short_thread_arch_class_upper_threshold is not None:
            self._try_set_optional_value(
                scheme.guid,
                "ac",
                SHORTTHREADARCHCLASSUPPERTHRESHOLD,
                tier.short_thread_arch_class_upper_threshold,
            )
            self._try_set_optional_value(
                scheme.guid,
                "dc",
                SHORTTHREADARCHCLASSUPPERTHRESHOLD,
                tier.short_thread_arch_class_upper_threshold,
            )
        if tier.long_thread_arch_class_lower_threshold is not None:
            self._try_set_optional_value(
                scheme.guid,
                "ac",
                LONGTHREADARCHCLASSLOWERTHRESHOLD,
                tier.long_thread_arch_class_lower_threshold,
            )
            self._try_set_optional_value(
                scheme.guid,
                "dc",
                LONGTHREADARCHCLASSLOWERTHRESHOLD,
                tier.long_thread_arch_class_lower_threshold,
            )
        if tier.long_thread_arch_class_upper_threshold is not None:
            self._try_set_optional_value(
                scheme.guid,
                "ac",
                LONGTHREADARCHCLASSUPPERTHRESHOLD,
                tier.long_thread_arch_class_upper_threshold,
            )
            self._try_set_optional_value(
                scheme.guid,
                "dc",
                LONGTHREADARCHCLASSUPPERTHRESHOLD,
                tier.long_thread_arch_class_upper_threshold,
            )
        if tier.additional_processor_settings:
            for setting_alias, value in tier.additional_processor_settings.items():
                self._try_set_optional_value(scheme.guid, "ac", setting_alias, value)
                self._try_set_optional_value(scheme.guid, "dc", setting_alias, value)
        self.activate_scheme(scheme.guid)
        return PowerScheme(guid=scheme.guid, name=scheme.name, active=True)

    def read_discharge_rate_watts(self) -> float | None:
        command = [
            "powershell",
            "-NoProfile",
            "-Command",
            (
                "$c = Get-Counter '\\Battery Status(*)\\Discharge Rate' -ErrorAction SilentlyContinue; "
                "if (-not $c) { return }; "
                "$samples = $c.CounterSamples | Select-Object -ExpandProperty CookedValue; "
                "$positive = @($samples | Where-Object { $_ -gt 0 }); "
                "if ($positive.Count -eq 0) { return }; "
                "($positive | Measure-Object -Average).Average | ConvertTo-Json -Compress"
            ),
        ]
        completed = subprocess.run(command, capture_output=True, text=True, check=False)
        if completed.returncode != 0:
            return None
        raw = completed.stdout.strip()
        if not raw:
            return None
        try:
            milliwatts = float(json.loads(raw))
        except (ValueError, json.JSONDecodeError):
            return None
        return milliwatts / 1000.0

    def read_hardware_telemetry(self) -> HardwareTelemetry:
        system_watts = self.read_system_watts()
        cpu_package_watts = None
        cpu_package_temp_c = None
        source_parts: list[str] = []
        status_parts: list[str] = []
        if system_watts is not None:
            source_parts.append("Windows battery API")
        else:
            battery_state_status = self.describe_battery_state()
            if battery_state_status:
                status_parts.append(battery_state_status)

        sensor_sources = (
            ("root/LibreHardwareMonitor", "LibreHardwareMonitor"),
            ("root/OpenHardwareMonitor", "OpenHardwareMonitor"),
        )
        sensor_backend_found = False
        for namespace, label in sensor_sources:
            sensors = self._read_sensor_namespace(namespace)
            if not sensors:
                continue

            sensor_backend_found = True
            cpu_package_watts = select_sensor_value(
                sensors,
                "Power",
                preferred_patterns=(r"^CPU Package$", r"CPU.*Package", r"Package"),
                fallback_patterns=(r"CPU", r"Core", r"P-Core", r"E-Core"),
            )
            cpu_package_temp_c = select_sensor_value(
                sensors,
                "Temperature",
                preferred_patterns=(r"^CPU Package$", r"CPU.*Package", r"Package"),
                fallback_patterns=(r"CPU", r"Core Max", r"Core"),
            )

            if system_watts is None:
                system_watts = select_sensor_value(
                    sensors,
                    "Power",
                    preferred_patterns=(r"Total.*System", r"System", r"Platform"),
                )

            source_parts.append(label)
            break

        hwinfo_status = ""
        if cpu_package_watts is None or cpu_package_temp_c is None or system_watts is None:
            hwinfo_sensors, hwinfo_version, hwinfo_status = self._read_hwinfo_sensors()
            if hwinfo_sensors:
                sensor_backend_found = True
                cpu_package_watts = cpu_package_watts or select_sensor_value(
                    hwinfo_sensors,
                    "POWER",
                    preferred_patterns=(
                        r"^CPU Package$",
                        r"CPU.*Package",
                        r"CPU Package Power",
                        r"Package Power",
                    ),
                    fallback_patterns=(r"CPU", r"SoC", r"Platform"),
                )
                cpu_package_temp_c = cpu_package_temp_c or select_sensor_value(
                    hwinfo_sensors,
                    "TEMP",
                    preferred_patterns=(r"^CPU Package$", r"CPU.*Package", r"Package"),
                    fallback_patterns=(r"CPU", r"Core Max", r"Core"),
                )
                if system_watts is None:
                    system_watts = select_sensor_value(
                        hwinfo_sensors,
                        "POWER",
                        preferred_patterns=(
                            r"Total.*System",
                            r"System",
                            r"Platform Power",
                            r"SoC Package Power",
                        ),
                    )
                source_parts.append(f"HWiNFO {hwinfo_version or 'shared memory'}")

        source = " + ".join(source_parts) if source_parts else "Windows counters only"
        if cpu_package_watts is None or cpu_package_temp_c is None:
            if self.is_process_running("HWiNFO64.exe"):
                if hwinfo_status:
                    status_parts.append(hwinfo_status)
                elif not sensor_backend_found:
                    status_parts.append(
                        "HWiNFO64 is running, but shared memory support may be disabled"
                    )
            elif not sensor_backend_found:
                status_parts.append("run LibreHardwareMonitor for CPU package power and temperature")
        elif hwinfo_status and hwinfo_status != "ok":
            status_parts.append(hwinfo_status)
        return HardwareTelemetry(
            system_watts=system_watts,
            cpu_package_watts=cpu_package_watts,
            cpu_package_temp_c=cpu_package_temp_c,
            source=source,
            status="; ".join(dict.fromkeys(status_parts)) if status_parts else "ok",
            on_ac_power=self.is_on_ac_power(),
        )

    def read_system_watts(self) -> float | None:
        battery_state = self._read_system_battery_state()
        if battery_state and battery_state.BatteryPresent and battery_state.Discharging and battery_state.Rate < 0:
            return abs(float(battery_state.Rate)) / 1000.0

        counter_watts = self.read_discharge_rate_watts()
        if counter_watts is not None:
            return counter_watts

        return None

    def describe_battery_state(self) -> str:
        battery_state = self._read_system_battery_state()
        if battery_state is None:
            return "system battery API unavailable"
        if not battery_state.BatteryPresent:
            return "no battery detected"
        if battery_state.AcOnLine:
            return "on AC power, discharge watts unavailable"
        if battery_state.Charging:
            return "battery is charging, discharge watts unavailable"
        if not battery_state.Discharging:
            return "battery not actively discharging"
        if battery_state.Rate == 0:
            return "battery discharge rate reported as 0"
        return ""

    def is_on_ac_power(self) -> bool | None:
        battery_state = self._read_system_battery_state()
        if battery_state is None or not battery_state.BatteryPresent:
            return None
        return bool(battery_state.AcOnLine)

    def list_processes(self) -> list[tuple[int, str]]:
        self.ensure_supported()
        completed = subprocess.run(
            ["tasklist", "/fo", "csv", "/nh"],
            capture_output=True,
            text=True,
            check=False,
        )
        if completed.returncode != 0:
            message = completed.stderr.strip() or completed.stdout.strip() or "Could not list processes."
            raise PowerCommandError(message)

        processes: list[tuple[int, str]] = []
        reader = csv.reader(StringIO(completed.stdout))
        for row in reader:
            if len(row) < 2:
                continue
            name = row[0].strip()
            try:
                pid = int(row[1])
            except ValueError:
                continue
            processes.append((pid, name))
        return processes

    def is_process_running(self, process_name: str) -> bool:
        try:
            processes = self.list_processes()
        except PowerCommandError:
            return False
        target = process_name.lower()
        return any(name.lower() == target for _pid, name in processes)

    def _read_hwinfo_sensors(self) -> tuple[list[dict[str, object]], str | None, str]:
        try:
            with HWiNFOSharedMemory() as hwinfo:
                sensors = hwinfo.iter_sensors()
                return (
                    [
                        {
                            "Name": sensor.label,
                            "SensorType": sensor.sensor_type,
                            "Value": sensor.value,
                            "Unit": sensor.unit,
                        }
                        for sensor in sensors
                    ],
                    hwinfo.version,
                    "",
                )
        except RuntimeError as exc:
            return [], None, str(exc)

    def enable_efficiency_mode(self, pid: int) -> None:
        self.ensure_supported()
        access = PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION
        handle = kernel32.OpenProcess(access, False, pid)
        if not handle:
            raise PowerCommandError(f"Could not open PID {pid}. Windows error {ctypes.get_last_error()}.")

        try:
            if not kernel32.SetPriorityClass(handle, IDLE_PRIORITY_CLASS):
                raise PowerCommandError(
                    f"Could not lower priority for PID {pid}. Windows error {ctypes.get_last_error()}."
                )

            state = PROCESS_POWER_THROTTLING_STATE(
                Version=PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask=PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask=PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            )
            if not kernel32.SetProcessInformation(
                handle,
                PROCESS_POWER_THROTTLING_CLASS,
                ctypes.byref(state),
                ctypes.sizeof(state),
            ):
                raise PowerCommandError(
                    f"Could not enable efficiency mode for PID {pid}. "
                    f"Windows error {ctypes.get_last_error()}."
                )
        finally:
            kernel32.CloseHandle(handle)

    def disable_efficiency_mode(self, pid: int) -> None:
        self.ensure_supported()
        access = PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION
        handle = kernel32.OpenProcess(access, False, pid)
        if not handle:
            raise PowerCommandError(f"Could not open PID {pid}. Windows error {ctypes.get_last_error()}.")

        try:
            if not kernel32.SetPriorityClass(handle, NORMAL_PRIORITY_CLASS):
                raise PowerCommandError(
                    f"Could not restore priority for PID {pid}. Windows error {ctypes.get_last_error()}."
                )

            state = PROCESS_POWER_THROTTLING_STATE(
                Version=PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask=PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask=0,
            )
            if not kernel32.SetProcessInformation(
                handle,
                PROCESS_POWER_THROTTLING_CLASS,
                ctypes.byref(state),
                ctypes.sizeof(state),
            ):
                raise PowerCommandError(
                    f"Could not disable efficiency mode for PID {pid}. "
                    f"Windows error {ctypes.get_last_error()}."
                )
        finally:
            kernel32.CloseHandle(handle)

    def _read_sensor_namespace(self, namespace: str) -> list[dict[str, object]]:
        command = [
            "powershell",
            "-NoProfile",
            "-Command",
            (
                f"$items = Get-CimInstance -Namespace '{namespace}' -ClassName Sensor -ErrorAction SilentlyContinue | "
                "Where-Object { $_.SensorType -in @('Temperature', 'Power') } | "
                "Select-Object Name, SensorType, Value; "
                "if (-not $items) { return }; "
                "$items | ConvertTo-Json -Compress"
            ),
        ]
        completed = subprocess.run(command, capture_output=True, text=True, check=False)
        if completed.returncode != 0:
            return []

        raw = completed.stdout.strip()
        if not raw:
            return []

        try:
            payload = json.loads(raw)
        except json.JSONDecodeError:
            return []

        if isinstance(payload, dict):
            return [payload]
        if isinstance(payload, list):
            return [item for item in payload if isinstance(item, dict)]
        return []

    def _read_system_battery_state(self) -> SYSTEM_BATTERY_STATE | None:
        self.ensure_supported()
        state = SYSTEM_BATTERY_STATE()
        status = powrprof.CallNtPowerInformation(
            5,
            None,
            0,
            ctypes.byref(state),
            ctypes.sizeof(state),
        )
        if status != 0:
            return None
        return state

    def _set_value(self, scheme_guid: str, mode: str, setting_guid: str, value: int) -> None:
        subgroup_guid = SUB_PROCESSOR
        resolved_setting_guid = setting_guid
        if SETTING_PATH_SEPARATOR in setting_guid:
            subgroup_guid, resolved_setting_guid = setting_guid.split(SETTING_PATH_SEPARATOR, 1)
        if mode == "ac":
            args = ["powercfg", "/setacvalueindex", scheme_guid, subgroup_guid, resolved_setting_guid, str(value)]
        else:
            args = ["powercfg", "/setdcvalueindex", scheme_guid, subgroup_guid, resolved_setting_guid, str(value)]
        self._run(args)

    def _try_set_optional_value(self, scheme_guid: str, mode: str, setting_guid: str, value: int) -> None:
        try:
            self._set_value(scheme_guid, mode, setting_guid, value)
        except PowerCommandError:
            return

    def _run(self, args: list[str]) -> str:
        self.ensure_supported()
        completed = subprocess.run(args, capture_output=True, text=True, check=False)
        if completed.returncode != 0:
            message = completed.stderr.strip() or completed.stdout.strip() or "Unknown powercfg failure"
            raise PowerCommandError(message)
        return completed.stdout.strip()
