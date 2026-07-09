from __future__ import annotations

import ctypes
from ctypes import wintypes
from dataclasses import dataclass
from enum import IntEnum

HWINFO_SHARED_MEM_PATH = "Global\\HWiNFO_SENS_SM2"
HWINFO_HEADER_MAGIC = 0x53695748
FILE_MAP_READ = 0x0004

kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
kernel32.OpenFileMappingW.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR]
kernel32.OpenFileMappingW.restype = wintypes.HANDLE
kernel32.MapViewOfFile.argtypes = [
    wintypes.HANDLE,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.DWORD,
    ctypes.c_size_t,
]
kernel32.MapViewOfFile.restype = ctypes.c_void_p
kernel32.UnmapViewOfFile.argtypes = [ctypes.c_void_p]
kernel32.UnmapViewOfFile.restype = wintypes.BOOL
kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
kernel32.CloseHandle.restype = wintypes.BOOL


class SensorType(IntEnum):
    NONE = 0
    TEMP = 1
    VOLT = 2
    FAN = 3
    CURRENT = 4
    POWER = 5
    CLOCK = 6
    USAGE = 7
    OTHER = 8


class HWiNFOHeader(ctypes.Structure):
    _pack_ = 1
    _fields_ = [
        ("magic", ctypes.c_uint32),
        ("version", ctypes.c_uint32),
        ("version2", ctypes.c_uint32),
        ("last_update", ctypes.c_int64),
        ("sensor_section_offset", ctypes.c_uint32),
        ("sensor_element_size", ctypes.c_uint32),
        ("sensor_element_count", ctypes.c_uint32),
        ("entry_section_offset", ctypes.c_uint32),
        ("entry_element_size", ctypes.c_uint32),
        ("entry_element_count", ctypes.c_uint32),
    ]


class HWiNFOEntry(ctypes.Structure):
    _pack_ = 1
    _fields_ = [
        ("type", ctypes.c_uint32),
        ("sensor_index", ctypes.c_uint32),
        ("id", ctypes.c_uint32),
        ("name_original", ctypes.c_char * 128),
        ("name_user", ctypes.c_char * 128),
        ("unit", ctypes.c_char * 16),
        ("value", ctypes.c_double),
        ("value_min", ctypes.c_double),
        ("value_max", ctypes.c_double),
        ("value_avg", ctypes.c_double),
    ]


@dataclass(frozen=True)
class HWiNFOSensor:
    sensor_type: str
    label: str
    unit: str
    value: float
    value_min: float
    value_max: float
    value_avg: float


class HWiNFOSharedMemory:
    def __init__(self) -> None:
        self._handle: int | None = None
        self._ptr: int | None = None
        self.header: HWiNFOHeader | None = None
        self.version: str | None = None

    def open(self) -> None:
        handle = kernel32.OpenFileMappingW(FILE_MAP_READ, False, HWINFO_SHARED_MEM_PATH)
        if not handle:
            raise RuntimeError(
                f"Could not open HWiNFO shared memory. Windows error {ctypes.get_last_error()}."
            )

        ptr = kernel32.MapViewOfFile(handle, FILE_MAP_READ, 0, 0, 0)
        if not ptr:
            error = ctypes.get_last_error()
            kernel32.CloseHandle(handle)
            raise RuntimeError(f"Could not map HWiNFO shared memory. Windows error {error}.")

        header = HWiNFOHeader.from_address(ptr)
        if header.magic != HWINFO_HEADER_MAGIC:
            kernel32.UnmapViewOfFile(ctypes.c_void_p(ptr))
            kernel32.CloseHandle(handle)
            raise RuntimeError(
                f"Invalid HWiNFO shared memory header 0x{header.magic:08X}."
            )

        self._handle = handle
        self._ptr = ptr
        self.header = header
        self.version = f"{header.version}.{header.version2}"

    def iter_sensors(self) -> list[HWiNFOSensor]:
        if self._ptr is None or self.header is None:
            self.open()

        assert self._ptr is not None
        assert self.header is not None
        entry_base = self._ptr + self.header.entry_section_offset
        sensors: list[HWiNFOSensor] = []
        for index in range(self.header.entry_element_count):
            entry_addr = entry_base + (index * self.header.entry_element_size)
            entry = HWiNFOEntry.from_address(entry_addr)
            if entry.type == SensorType.NONE:
                continue
            try:
                sensor_type = SensorType(entry.type).name
            except ValueError:
                sensor_type = "OTHER"
            label_user = entry.name_user.decode("utf-8", errors="ignore").strip("\x00").strip()
            label_original = (
                entry.name_original.decode("utf-8", errors="ignore").strip("\x00").strip()
            )
            sensors.append(
                HWiNFOSensor(
                    sensor_type=sensor_type,
                    label=label_user or label_original,
                    unit=entry.unit.decode("utf-8", errors="ignore").strip("\x00").strip(),
                    value=float(entry.value),
                    value_min=float(entry.value_min),
                    value_max=float(entry.value_max),
                    value_avg=float(entry.value_avg),
                )
            )
        return sensors

    def close(self) -> None:
        if self._ptr:
            kernel32.UnmapViewOfFile(ctypes.c_void_p(self._ptr))
            self._ptr = None
        if self._handle:
            kernel32.CloseHandle(self._handle)
            self._handle = None
        self.header = None
        self.version = None

    def __enter__(self) -> "HWiNFOSharedMemory":
        self.open()
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()
