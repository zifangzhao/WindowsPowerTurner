import unittest

from autoresearch.power_tuner.profiles import DEFAULT_TIERS


class PowerTierProfileTests(unittest.TestCase):
    def test_quiet_fan_bias_softens_mid_profile(self) -> None:
        quiet_mid = DEFAULT_TIERS["mid"].with_quiet_fan_bias()

        self.assertEqual(quiet_mid, DEFAULT_TIERS["mid"])

    def test_power_budget_scales_settings(self) -> None:
        mid = DEFAULT_TIERS["mid"].with_power_budget(15.0)

        self.assertEqual(mid.target_watts, 15.0)
        self.assertLess(mid.max_cpu_percent, DEFAULT_TIERS["mid"].max_cpu_percent)
        self.assertLess(mid.start_cpu_percent, DEFAULT_TIERS["mid"].start_cpu_percent)
        self.assertLess(mid.additional_processor_settings["CPMAXCORES"], DEFAULT_TIERS["mid"].additional_processor_settings["CPMAXCORES"])
        self.assertGreaterEqual(mid.additional_processor_settings["PERFBOOSTPOL"], DEFAULT_TIERS["mid"].additional_processor_settings["PERFBOOSTPOL"])
        self.assertGreaterEqual(mid.additional_processor_settings["PERFEPP1"], DEFAULT_TIERS["mid"].additional_processor_settings["PERFEPP1"])

    def test_tiers_express_expected_core_bias(self) -> None:
        self.assertEqual(DEFAULT_TIERS["high"].short_sched_policy, 2)
        self.assertEqual(DEFAULT_TIERS["high"].long_sched_policy, 2)
        self.assertEqual(DEFAULT_TIERS["high"].hetero_policy, 0)
        self.assertEqual(DEFAULT_TIERS["mid"].short_sched_policy, 4)
        self.assertEqual(DEFAULT_TIERS["mid"].long_sched_policy, 3)
        self.assertEqual(DEFAULT_TIERS["mid"].hetero_policy, 4)
        self.assertEqual(DEFAULT_TIERS["low"].short_sched_policy, 4)
        self.assertEqual(DEFAULT_TIERS["low"].long_sched_policy, 3)
        self.assertEqual(DEFAULT_TIERS["low"].hetero_policy, 4)

    def test_high_tier_keeps_full_headroom_without_full_idle_parking_floor(self) -> None:
        high = DEFAULT_TIERS["high"]

        self.assertEqual(high.target_watts, 100.0)
        self.assertEqual(high.min_cpu_percent, 5)
        self.assertEqual(high.max_cpu_percent, 100)
        self.assertEqual(high.epp, 15)
        self.assertEqual(high.min_cores_percent, 15)
        self.assertIsNotNone(high.additional_processor_settings)
        assert high.additional_processor_settings is not None
        self.assertEqual(high.additional_processor_settings["CPMINCORES1"], 15)
        self.assertEqual(high.additional_processor_settings["CPINCREASETIME"], 1)
        self.assertEqual(high.additional_processor_settings["CPDECREASETIME"], 1)
        self.assertEqual(high.additional_processor_settings["CPHEADROOM"], 60)
        self.assertEqual(high.additional_processor_settings["CPOVERUTIL"], 80)
        self.assertEqual(high.additional_processor_settings["PERFEPP1"], 15)
        self.assertEqual(high.additional_processor_settings["PROCTHROTTLEMIN1"], 5)
        self.assertEqual(high.additional_processor_settings["CPMAXCORES"], 100)
        self.assertEqual(high.additional_processor_settings["501a4d13-42af-4429-9fd1-a8218c268e20|ee12f906-d277-404b-b6da-e5fa1a576df5"], 0)

    def test_mid_tier_prefers_efficiency_but_keeps_turbo(self) -> None:
        mid = DEFAULT_TIERS["mid"]

        self.assertEqual(mid.min_cpu_percent, 5)
        self.assertEqual(mid.max_cpu_percent, 100)
        self.assertEqual(mid.epp, 100)
        self.assertEqual(mid.min_cores_percent, 10)
        self.assertIsNotNone(mid.additional_processor_settings)
        assert mid.additional_processor_settings is not None
        self.assertEqual(mid.additional_processor_settings["CPMINCORES1"], 10)
        self.assertEqual(mid.additional_processor_settings["PERFEPP1"], 100)
        self.assertEqual(mid.additional_processor_settings["PROCTHROTTLEMIN1"], 5)
        self.assertEqual(mid.additional_processor_settings["LATENCYHINTPERF"], 0)
        self.assertEqual(mid.additional_processor_settings["CPMAXCORES"], 45)
        self.assertEqual(mid.additional_processor_settings["CPMAXCORES1"], 35)
        self.assertEqual(mid.additional_processor_settings["CPINCREASETIME"], 1)
        self.assertEqual(mid.additional_processor_settings["CPDECREASETIME"], 1)
        self.assertEqual(mid.additional_processor_settings["CPHEADROOM"], 75)
        self.assertEqual(mid.additional_processor_settings["CPOVERUTIL"], 80)

    def test_low_tier_is_aggressively_power_saving(self) -> None:
        low = DEFAULT_TIERS["low"]

        self.assertEqual(low.min_cpu_percent, 0)
        self.assertEqual(low.max_cpu_percent, 75)
        self.assertEqual(low.epp, 95)
        self.assertEqual(low.min_cores_percent, 5)
        self.assertEqual(low.idle_disable, 0)
        self.assertEqual(low.short_thread_arch_class_lower_threshold, 0)
        self.assertEqual(low.short_thread_arch_class_upper_threshold, 0)
        self.assertEqual(low.long_thread_arch_class_lower_threshold, 0)
        self.assertEqual(low.long_thread_arch_class_upper_threshold, 0)
        self.assertIsNotNone(low.additional_processor_settings)
        assert low.additional_processor_settings is not None
        self.assertEqual(low.additional_processor_settings["CPMINCORES1"], 10)
        self.assertEqual(low.additional_processor_settings["PERFEPP1"], 95)
        self.assertEqual(low.additional_processor_settings["PERFEPP2"], 100)
        self.assertEqual(low.additional_processor_settings["PROCTHROTTLEMAX1"], 75)
        self.assertEqual(low.additional_processor_settings["PROCFREQMAX1"], 0)
        self.assertEqual(low.additional_processor_settings["CPMAXCORES"], 40)
        self.assertEqual(low.additional_processor_settings["CPMAXCORES1"], 40)
        self.assertEqual(low.additional_processor_settings["CPINCREASETIME"], 1)
        self.assertEqual(low.additional_processor_settings["CPDECREASETIME"], 1)
        self.assertEqual(low.additional_processor_settings["CPHEADROOM"], 80)
        self.assertEqual(low.additional_processor_settings["CPOVERUTIL"], 85)
        self.assertEqual(low.additional_processor_settings["19cbb8fa-5279-450e-9fac-8a3d5fedd0c1|12bbebe6-58d6-4636-95bb-3217ef867c1a"], 2)
        self.assertEqual(low.additional_processor_settings["2a737441-1930-4402-8d77-b2bebba308a3|48e6b7a6-50f5-4782-a5d4-53bb8f07e226"], 1)
        self.assertEqual(low.additional_processor_settings["44f3beca-a7c0-460e-9df2-bb8b99e0cba6|3619c3f2-afb2-4afc-b0e9-e7fef372de36"], 0)


if __name__ == "__main__":
    unittest.main()
