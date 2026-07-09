from __future__ import annotations

from dataclasses import dataclass

from .profiles import PowerTier


@dataclass(frozen=True)
class ControllerDecision:
    next_cpu_percent: int
    changed: bool
    reason: str


class AdaptiveBudgetController:
    def __init__(self, step_percent: int = 5, tolerance_watts: float = 1.0) -> None:
        self.step_percent = step_percent
        self.tolerance_watts = tolerance_watts

    def choose_cpu_limit(
        self,
        current_cpu_percent: int,
        measured_watts: float | None,
        tier: PowerTier,
    ) -> ControllerDecision:
        if measured_watts is None:
            return ControllerDecision(
                next_cpu_percent=current_cpu_percent,
                changed=False,
                reason="Waiting for live battery discharge telemetry.",
            )

        upper_bound = tier.target_watts + self.tolerance_watts
        lower_bound = tier.target_watts - self.tolerance_watts

        if measured_watts > upper_bound and current_cpu_percent > tier.min_cpu_percent:
            next_percent = max(tier.min_cpu_percent, current_cpu_percent - self.step_percent)
            return ControllerDecision(
                next_cpu_percent=next_percent,
                changed=next_percent != current_cpu_percent,
                reason=f"Measured {measured_watts:.1f} W, above {upper_bound:.1f} W budget.",
            )

        if measured_watts < lower_bound and current_cpu_percent < tier.max_cpu_percent:
            next_percent = min(tier.max_cpu_percent, current_cpu_percent + self.step_percent)
            return ControllerDecision(
                next_cpu_percent=next_percent,
                changed=next_percent != current_cpu_percent,
                reason=f"Measured {measured_watts:.1f} W, below {lower_bound:.1f} W budget.",
            )

        return ControllerDecision(
            next_cpu_percent=current_cpu_percent,
            changed=False,
            reason=f"Measured {measured_watts:.1f} W, inside the target band.",
        )

