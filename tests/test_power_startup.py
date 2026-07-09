import unittest

from autoresearch.power_tuner.app import parse_startup_request


class StartupRequestTests(unittest.TestCase):
    def test_parses_auto_source_and_quiet_fan_flags(self) -> None:
        request = parse_startup_request(
            [
                "--startup-auto-source",
                "--startup-ac-tier",
                "high",
                "--startup-battery-tier",
                "low",
                "--startup-quiet-fan",
            ]
        )

        self.assertTrue(request.auto_source_enabled)
        self.assertEqual(request.auto_source_ac_tier, "high")
        self.assertEqual(request.auto_source_battery_tier, "low")
        self.assertTrue(request.quiet_fan)


if __name__ == "__main__":
    unittest.main()
