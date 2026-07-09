import unittest

from autoresearch.power_tuner.windows_power import select_sensor_value


class SensorSelectionTests(unittest.TestCase):
    def test_prefers_cpu_package_power_sensor(self) -> None:
        sensors = [
            {"Name": "IA Cores", "SensorType": "Power", "Value": 7.2},
            {"Name": "CPU Package", "SensorType": "Power", "Value": 11.4},
        ]

        value = select_sensor_value(
            sensors,
            "Power",
            preferred_patterns=(r"^CPU Package$",),
            fallback_patterns=(r"CPU",),
        )

        self.assertEqual(value, 11.4)

    def test_prefers_cpu_package_temperature_sensor(self) -> None:
        sensors = [
            {"Name": "Core Max", "SensorType": "Temperature", "Value": 63.0},
            {"Name": "CPU Package", "SensorType": "Temperature", "Value": 68.5},
        ]

        value = select_sensor_value(
            sensors,
            "Temperature",
            preferred_patterns=(r"^CPU Package$",),
            fallback_patterns=(r"Core Max",),
        )

        self.assertEqual(value, 68.5)

    def test_returns_none_when_sensor_type_missing(self) -> None:
        sensors = [{"Name": "Battery", "SensorType": "Voltage", "Value": 15.0}]

        value = select_sensor_value(
            sensors,
            "Power",
            preferred_patterns=(r"Battery",),
        )

        self.assertIsNone(value)


if __name__ == "__main__":
    unittest.main()
