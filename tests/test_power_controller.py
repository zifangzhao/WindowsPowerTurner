import unittest

from autoresearch.power_tuner.controller import AdaptiveBudgetController
from autoresearch.power_tuner.profiles import DEFAULT_TIERS


class AdaptiveBudgetControllerTests(unittest.TestCase):
    def test_controller_steps_down_when_above_budget(self) -> None:
        controller = AdaptiveBudgetController(step_percent=5, tolerance_watts=1.0)
        tier = DEFAULT_TIERS["mid"]

        decision = controller.choose_cpu_limit(current_cpu_percent=80, measured_watts=22.0, tier=tier)

        self.assertTrue(decision.changed)
        self.assertEqual(decision.next_cpu_percent, 75)

    def test_controller_steps_up_when_below_budget(self) -> None:
        controller = AdaptiveBudgetController(step_percent=5, tolerance_watts=1.0)
        tier = DEFAULT_TIERS["low"]

        decision = controller.choose_cpu_limit(current_cpu_percent=25, measured_watts=7.5, tier=tier)

        self.assertTrue(decision.changed)
        self.assertEqual(decision.next_cpu_percent, 30)

    def test_controller_holds_when_inside_budget_band(self) -> None:
        controller = AdaptiveBudgetController(step_percent=5, tolerance_watts=1.0)
        tier = DEFAULT_TIERS["high"]

        decision = controller.choose_cpu_limit(current_cpu_percent=95, measured_watts=100.4, tier=tier)

        self.assertFalse(decision.changed)
        self.assertEqual(decision.next_cpu_percent, 95)


if __name__ == "__main__":
    unittest.main()
