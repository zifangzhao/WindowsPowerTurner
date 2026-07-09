from __future__ import annotations

from dataclasses import dataclass, replace


BOOST_DISABLED = 0
BOOST_EFFICIENT_ENABLED = 3
BOOST_EFFICIENT_AGGRESSIVE = 4

COOLING_PASSIVE = 0
COOLING_ACTIVE = 1


@dataclass(frozen=True)
class PowerTier:
    key: str
    label: str
    target_watts: float
    min_cpu_percent: int
    max_cpu_percent: int
    start_cpu_percent: int
    epp: int
    boost_mode: int
    cooling_policy: int
    hetero_policy: int | None
    short_sched_policy: int
    long_sched_policy: int
    min_cores_percent: int | None
    idle_disable: int | None
    short_thread_arch_class_lower_threshold: int | None
    short_thread_arch_class_upper_threshold: int | None
    long_thread_arch_class_lower_threshold: int | None
    long_thread_arch_class_upper_threshold: int | None
    additional_processor_settings: dict[str, int] | None
    description: str

    def with_target(self, target_watts: float) -> "PowerTier":
        return replace(self, target_watts=target_watts)

    def with_power_budget(self, target_watts: float) -> "PowerTier":
        reference_target_watts = self.target_watts if self.target_watts > 0 else target_watts
        ratio = target_watts / reference_target_watts if reference_target_watts > 0 else 1.0
        ratio = max(0.5, min(1.5, ratio))

        additional = None if self.additional_processor_settings is None else dict(self.additional_processor_settings)
        if additional is None:
            additional = {}

        adjusted_min_cpu_percent = max(0, min(100, round(self.min_cpu_percent * ratio)))
        adjusted_max_cpu_percent = max(adjusted_min_cpu_percent, min(100, round(self.max_cpu_percent * ratio)))
        adjusted_start_cpu_percent = max(
            adjusted_min_cpu_percent,
            min(adjusted_max_cpu_percent, round(self.start_cpu_percent * ratio)),
        )
        adjusted_min_cores_percent = (
            None
            if self.min_cores_percent is None
            else max(0, min(100, round(self.min_cores_percent * ratio)))
        )
        inverse_ratio = reference_target_watts / target_watts
        adjusted_epp = 0 if self.epp == 0 else max(0, min(100, round(self.epp * reference_target_watts / target_watts)))
        _scale_percent_if_present(additional, "CPMINCORES", ratio)
        _scale_percent_if_present(additional, "CPMINCORES1", ratio)
        _scale_percent_if_present(additional, "CPMAXCORES", ratio)
        _scale_percent_if_present(additional, "CPMAXCORES1", ratio)
        _scale_frequency_cap_if_present(additional, "PROCFREQMAX", ratio)
        _scale_frequency_cap_if_present(additional, "PROCFREQMAX1", ratio)
        _scale_frequency_cap_if_present(additional, "PROCFREQMAX2", ratio)
        _scale_percent_if_present(additional, "PERFBOOSTPOL", inverse_ratio)
        _scale_percent_if_present(additional, "PERFBOOSTPOL1", inverse_ratio)
        _scale_percent_if_present(additional, "PERFBOOSTPOL2", inverse_ratio)
        _scale_percent_if_present(additional, "PERFEPP", inverse_ratio)
        _scale_percent_if_present(additional, "PERFEPP1", inverse_ratio)
        _scale_percent_if_present(additional, "PERFEPP2", inverse_ratio)
        _scale_percent_if_present(additional, "LATENCYHINTEPP", inverse_ratio)
        _scale_percent_if_present(additional, "LATENCYHINTEPP1", inverse_ratio)
        _scale_percent_if_present(additional, "LATENCYHINTEPP2", inverse_ratio)
        _set_if_present(additional, "PROCTHROTTLEMIN", adjusted_min_cpu_percent)
        _set_if_present(additional, "PROCTHROTTLEMIN1", adjusted_min_cpu_percent)
        _set_if_present(additional, "PROCTHROTTLEMIN2", adjusted_min_cpu_percent)
        _set_if_present(additional, "PROCTHROTTLEMAX", adjusted_max_cpu_percent)
        _set_if_present(additional, "PROCTHROTTLEMAX1", adjusted_max_cpu_percent)
        _set_if_present(additional, "PROCTHROTTLEMAX2", adjusted_max_cpu_percent)

        return replace(
            self,
            target_watts=target_watts,
            min_cpu_percent=adjusted_min_cpu_percent,
            max_cpu_percent=adjusted_max_cpu_percent,
            start_cpu_percent=adjusted_start_cpu_percent,
            epp=adjusted_epp,
            min_cores_percent=adjusted_min_cores_percent,
            additional_processor_settings=additional,
        )

    def with_quiet_fan_bias(self) -> "PowerTier":
        return self


def _set_if_present(settings: dict[str, int], key: str, value: int | None) -> None:
    if value is not None and key in settings:
        settings[key] = value


def _scale_percent_if_present(settings: dict[str, int], key: str, ratio: float) -> None:
    if key in settings:
        settings[key] = max(0, min(100, round(settings[key] * ratio)))


def _scale_frequency_cap_if_present(settings: dict[str, int], key: str, ratio: float) -> None:
    if key not in settings:
        return

    value = settings[key]
    settings[key] = 0 if value == 0 else max(400, min(5000, round(value * ratio)))


DEFAULT_TIERS: dict[str, PowerTier] = {
    "high": PowerTier(
        key="high",
        label="High Performance",
        target_watts=100.0,
        min_cpu_percent=5,
        max_cpu_percent=100,
        start_cpu_percent=100,
        epp=15,
        boost_mode=BOOST_EFFICIENT_AGGRESSIVE,
        cooling_policy=COOLING_ACTIVE,
        hetero_policy=0,
        short_sched_policy=2,
        long_sched_policy=2,
        min_cores_percent=15,
        idle_disable=None,
        short_thread_arch_class_lower_threshold=None,
        short_thread_arch_class_upper_threshold=None,
        long_thread_arch_class_lower_threshold=None,
        long_thread_arch_class_upper_threshold=None,
        additional_processor_settings={
            "CPMINCORES1": 15,
            "CPMAXCORES": 100,
            "CPMAXCORES1": 100,
            "CPDECREASETIME": 1,
            "CPINCREASETIME": 1,
            "CPHEADROOM": 60,
            "CPOVERUTIL": 80,
            "PERFINCPOL": 1,
            "PERFINCPOL1": 1,
            "PERFINCPOL2": 1,
            "PERFDECPOL": 2,
            "PERFDECPOL1": 2,
            "PERFDECPOL2": 2,
            "PERFBOOSTPOL": 0,
            "PERFBOOSTPOL1": 0,
            "PERFBOOSTPOL2": 0,
            "PERFBOOSTMODE1": 4,
            "PERFBOOSTMODE2": 4,
            "PERFEPP1": 15,
            "PERFEPP2": 15,
            "PROCTHROTTLEMIN1": 5,
            "PROCTHROTTLEMIN2": 5,
            "PROCTHROTTLEMAX1": 100,
            "PROCTHROTTLEMAX2": 100,
            "LATENCYHINTEPP": 15,
            "LATENCYHINTEPP1": 15,
            "LATENCYHINTEPP2": 15,
            "LATENCYHINTPERF": 100,
            "LATENCYHINTPERF1": 100,
            "LATENCYHINTPERF2": 100,
            "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1|12bbebe6-58d6-4636-95bb-3217ef867c1a": 0,
            "02f815b5-a5cf-4c84-bf20-649d1f75d3d8|4c793e7d-a264-42e1-87d3-7a0d2f523ccd": 1,
            "44f3beca-a7c0-460e-9df2-bb8b99e0cba6|3619c3f2-afb2-4afc-b0e9-e7fef372de36": 2,
            "501a4d13-42af-4429-9fd1-a8218c268e20|ee12f906-d277-404b-b6da-e5fa1a576df5": 0,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|03680956-93bc-4294-bba6-4e0f09bb717f": 1,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|10778347-1370-4ee0-8bbd-33bdacaade49": 1,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|34c7b99f-9a6d-4b3c-8dc7-b6693b78cef4": 0,
            "238c9fa8-0aad-41ed-83f4-97be242c8f20|bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d": 1,
            "2a737441-1930-4402-8d77-b2bebba308a3|48e6b7a6-50f5-4782-a5d4-53bb8f07e226": 1,
            "0d7dbae2-4294-402a-ba8e-26777e8488cd|309dce9b-bef4-4119-9921-a851fb12f0f4": 0,
        },
        description="High-performance mode keeps full CPU and boost headroom available while allowing idle cores to park quickly instead of holding every core awake.",
    ),
    "mid": PowerTier(
        key="mid",
        label="Balanced",
        target_watts=18.0,
        min_cpu_percent=5,
        max_cpu_percent=100,
        start_cpu_percent=100,
        epp=100,
        boost_mode=BOOST_EFFICIENT_ENABLED,
        cooling_policy=COOLING_ACTIVE,
        hetero_policy=4,
        short_sched_policy=4,
        long_sched_policy=3,
        min_cores_percent=10,
        idle_disable=0,
        short_thread_arch_class_lower_threshold=None,
        short_thread_arch_class_upper_threshold=None,
        long_thread_arch_class_lower_threshold=None,
        long_thread_arch_class_upper_threshold=None,
        additional_processor_settings={
            "CPMINCORES1": 10,
            "CPMAXCORES": 45,
            "CPMAXCORES1": 35,
            "CPDECREASETIME": 1,
            "CPINCREASETIME": 1,
            "CPHEADROOM": 75,
            "CPOVERUTIL": 80,
            "PERFINCPOL": 1,
            "PERFINCPOL1": 1,
            "PERFINCPOL2": 1,
            "PERFDECPOL": 2,
            "PERFDECPOL1": 2,
            "PERFDECPOL2": 2,
            "PERFBOOSTPOL": 75,
            "PERFBOOSTPOL1": 75,
            "PERFBOOSTPOL2": 75,
            "PERFBOOSTMODE1": 3,
            "PERFBOOSTMODE2": 3,
            "PERFEPP1": 100,
            "PERFEPP2": 100,
            "PROCTHROTTLEMIN1": 5,
            "PROCTHROTTLEMIN2": 5,
            "PROCTHROTTLEMAX1": 100,
            "PROCTHROTTLEMAX2": 100,
            "LATENCYHINTEPP": 100,
            "LATENCYHINTEPP1": 100,
            "LATENCYHINTEPP2": 100,
            "LATENCYHINTPERF": 0,
            "LATENCYHINTPERF1": 0,
            "LATENCYHINTPERF2": 0,
            "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1|12bbebe6-58d6-4636-95bb-3217ef867c1a": 2,
            "02f815b5-a5cf-4c84-bf20-649d1f75d3d8|4c793e7d-a264-42e1-87d3-7a0d2f523ccd": 0,
            "44f3beca-a7c0-460e-9df2-bb8b99e0cba6|3619c3f2-afb2-4afc-b0e9-e7fef372de36": 1,
            "501a4d13-42af-4429-9fd1-a8218c268e20|ee12f906-d277-404b-b6da-e5fa1a576df5": 1,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|03680956-93bc-4294-bba6-4e0f09bb717f": 0,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|10778347-1370-4ee0-8bbd-33bdacaade49": 0,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|34c7b99f-9a6d-4b3c-8dc7-b6693b78cef4": 1,
            "238c9fa8-0aad-41ed-83f4-97be242c8f20|bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d": 2,
            "2a737441-1930-4402-8d77-b2bebba308a3|48e6b7a6-50f5-4782-a5d4-53bb8f07e226": 1,
            "0d7dbae2-4294-402a-ba8e-26777e8488cd|309dce9b-bef4-4119-9921-a851fb12f0f4": 1,
        },
        description="Balanced mode favors efficient interactive bursts: efficient-enabled boost, a small ready-core floor, capped fan-out, and fastest valid park/unpark timing.",
    ),
    "low": PowerTier(
        key="low",
        label="Power Saving",
        target_watts=10.0,
        min_cpu_percent=0,
        max_cpu_percent=75,
        start_cpu_percent=75,
        epp=95,
        boost_mode=BOOST_DISABLED,
        cooling_policy=COOLING_PASSIVE,
        hetero_policy=4,
        short_sched_policy=4,
        long_sched_policy=3,
        min_cores_percent=5,
        idle_disable=0,
        short_thread_arch_class_lower_threshold=0,
        short_thread_arch_class_upper_threshold=0,
        long_thread_arch_class_lower_threshold=0,
        long_thread_arch_class_upper_threshold=0,
        additional_processor_settings={
            "CPMINCORES1": 10,
            "CPMAXCORES": 40,
            "CPMAXCORES1": 40,
            "CPDECREASETIME": 1,
            "CPINCREASETIME": 1,
            "CPHEADROOM": 80,
            "CPOVERUTIL": 85,
            "PERFINCPOL": 1,
            "PERFINCPOL1": 1,
            "PERFINCPOL2": 1,
            "PERFDECPOL": 2,
            "PERFDECPOL1": 2,
            "PERFDECPOL2": 2,
            "PERFBOOSTPOL": 100,
            "PERFBOOSTPOL1": 100,
            "PERFBOOSTPOL2": 100,
            "PERFEPP1": 95,
            "PERFEPP2": 100,
            "PROCTHROTTLEMIN1": 0,
            "PROCTHROTTLEMIN2": 0,
            "PROCTHROTTLEMAX1": 75,
            "PROCTHROTTLEMAX2": 75,
            "PROCFREQMAX": 0,
            "PROCFREQMAX1": 0,
            "PROCFREQMAX2": 0,
            "HETEROCLASS0FLOORPERF": 0,
            "HETEROCLASS1INITIALPERF": 0,
            "LATENCYHINTUNPARK": 0,
            "LATENCYHINTUNPARK1": 0,
            "LATENCYHINTEPP": 95,
            "LATENCYHINTEPP1": 95,
            "LATENCYHINTEPP2": 100,
            "LATENCYHINTPERF": 0,
            "LATENCYHINTPERF1": 0,
            "LATENCYHINTPERF2": 0,
            "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1|12bbebe6-58d6-4636-95bb-3217ef867c1a": 2,
            "02f815b5-a5cf-4c84-bf20-649d1f75d3d8|4c793e7d-a264-42e1-87d3-7a0d2f523ccd": 0,
            "44f3beca-a7c0-460e-9df2-bb8b99e0cba6|3619c3f2-afb2-4afc-b0e9-e7fef372de36": 0,
            "501a4d13-42af-4429-9fd1-a8218c268e20|ee12f906-d277-404b-b6da-e5fa1a576df5": 2,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|03680956-93bc-4294-bba6-4e0f09bb717f": 0,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|10778347-1370-4ee0-8bbd-33bdacaade49": 0,
            "9596fb26-9850-41fd-ac3e-f7c3c00afd4b|34c7b99f-9a6d-4b3c-8dc7-b6693b78cef4": 2,
            "238c9fa8-0aad-41ed-83f4-97be242c8f20|bd3b718a-0680-4d9d-8ab2-e1d2b4ac806d": 0,
            "2a737441-1930-4402-8d77-b2bebba308a3|48e6b7a6-50f5-4782-a5d4-53bb8f07e226": 1,
            "0d7dbae2-4294-402a-ba8e-26777e8488cd|309dce9b-bef4-4119-9921-a851fb12f0f4": 1,
        },
        description=(
            "Battery-saver mode keeps boost disabled and an efficiency-first scheduler, but avoids a hard "
            "frequency clamp so useful work can finish and park promptly."
        ),
    ),
}
