"""Validation and C# parity tests for ai/agent/schemas/action_plan.schema.json."""

from __future__ import annotations

import json
import re
import unittest
from pathlib import Path

import jsonschema

REPO_ROOT = Path(__file__).resolve().parents[2]
SCHEMA_PATH = REPO_ROOT / "ai" / "agent" / "schemas" / "action_plan.schema.json"
VALIDATOR_CS_PATH = REPO_ROOT / "UnityRTS" / "Assets" / "Scripts" / "AI" / "GameActionValidator.cs"
UNIT_DATA_CS_PATH = REPO_ROOT / "UnityRTS" / "Assets" / "Scripts" / "Data" / "UnitData.cs"
BUILDING_DATA_CS_PATH = REPO_ROOT / "UnityRTS" / "Assets" / "Scripts" / "Data" / "BuildingData.cs"


def _extract_csharp_enum_names(path: Path, enum_name: str) -> list[str]:
    text = path.read_text(encoding="utf-8")
    match = re.search(rf"public\s+enum\s+{re.escape(enum_name)}\s*\{{([^}}]+)\}}", text)
    if not match:
        raise AssertionError(f"Enum {enum_name} not found in {path}")
    names: list[str] = []
    for raw_line in match.group(1).splitlines():
        cleaned = raw_line.split("//", 1)[0].strip().rstrip(",")
        if not cleaned:
            continue
        names.append(cleaned.split("=", 1)[0].strip())
    return names


class ActionPlanSchemaTestCase(unittest.TestCase):
    """Strict Draft 2020-12 schema and C# enum parity tests."""

    @classmethod
    def setUpClass(cls) -> None:
        cls.schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
        jsonschema.Draft202012Validator.check_schema(cls.schema)
        cls.validator = jsonschema.Draft202012Validator(cls.schema)

    def _assert_valid(self, payload: dict) -> None:
        errors = list(self.validator.iter_errors(payload))
        self.assertEqual(errors, [], msg=f"Expected valid ActionPlan, got: {[e.message for e in errors]}")

    def _assert_invalid(self, payload: dict, msg: str = "") -> None:
        errors = list(self.validator.iter_errors(payload))
        self.assertGreater(len(errors), 0, msg=msg or f"Expected invalid ActionPlan: {payload}")

    def test_valid_plan_covering_all_eight_action_types(self) -> None:
        plan = {
            "PlanId": "plan-001",
            "Summary": "Defend against cavalry push and stabilize economy",
            "Rationale": "Enemy cavalry spotted near gold vein; train Spearmen and assign idle workers.",
            "Posture": "counter",
            "Confidence": 0.91,
            "Actions": [
                {"Type": "TrainUnit", "UnitType": "Spearman"},
                {
                    "Type": "PlaceBuilding",
                    "BuildingType": "House",
                    "TargetPosition": {"x": -70.5, "y": 0.0, "z": -74.0},
                },
                {"Type": "UpgradeBuilding", "BuildingType": "Barracks"},
                {
                    "Type": "MoveUnits",
                    "UnitInstanceIds": [101, 102],
                    "TargetPosition": {"x": -40.0, "y": 0.0, "z": -40.0},
                },
                {
                    "Type": "AttackTarget",
                    "UnitInstanceIds": [101, 102],
                    "TargetEntityInstanceId": 9001,
                },
                {
                    "Type": "AssignWorkersToResource",
                    "UnitInstanceIds": [201, 202],
                    "ResourceType": "Gold",
                },
                {
                    "Type": "AssignWorkersToFarm",
                    "UnitInstanceIds": [203],
                },
                {
                    "Type": "StopUnits",
                    "UnitInstanceIds": [101],
                },
            ],
        }
        self._assert_valid(plan)

    def test_player_id_is_forbidden_at_root_and_action_level(self) -> None:
        root_spoof = {
            "PlanId": "plan-spoof-1",
            "PlayerId": 1,
            "Summary": "Spoofed player id",
            "Actions": [{"Type": "TrainUnit", "UnitType": "Worker"}],
        }
        self._assert_invalid(root_spoof, "Root PlayerId must be rejected")

        action_spoof = {
            "PlanId": "plan-spoof-2",
            "Summary": "Spoofed action player id",
            "Actions": [{"Type": "TrainUnit", "UnitType": "Worker", "PlayerId": 1}],
        }
        self._assert_invalid(action_spoof, "Action PlayerId must be rejected")

    def test_root_required_and_metadata_constraints(self) -> None:
        # Whitespace-only PlanId / Summary
        self._assert_invalid(
            {"PlanId": "   ", "Summary": "Valid", "Actions": [{"Type": "TrainUnit", "UnitType": "Worker"}]}
        )
        self._assert_invalid(
            {"PlanId": "p1", "Summary": "\t\n", "Actions": [{"Type": "TrainUnit", "UnitType": "Worker"}]}
        )
        # Empty Actions
        self._assert_invalid({"PlanId": "p1", "Summary": "No actions", "Actions": []})
        # Out-of-bounds Confidence
        self._assert_invalid(
            {
                "PlanId": "p1",
                "Summary": "Bad confidence",
                "Confidence": 1.2,
                "Actions": [{"Type": "TrainUnit", "UnitType": "Worker"}],
            }
        )
        self._assert_invalid(
            {
                "PlanId": "p1",
                "Summary": "Negative confidence",
                "Confidence": -0.1,
                "Actions": [{"Type": "TrainUnit", "UnitType": "Worker"}],
            }
        )
        # Invalid Posture
        self._assert_invalid(
            {
                "PlanId": "p1",
                "Summary": "Bad posture",
                "Posture": "rush_all_in",
                "Actions": [{"Type": "TrainUnit", "UnitType": "Worker"}],
            }
        )

    def test_per_action_conditional_requirements(self) -> None:
        invalid_actions = [
            {"Type": "TrainUnit"},
            {"Type": "TrainUnit", "UnitType": 0},
            {"Type": "PlaceBuilding", "BuildingType": "House"},
            {"Type": "PlaceBuilding", "TargetPosition": {"x": 0, "y": 0, "z": 0}},
            {
                "Type": "PlaceBuilding",
                "BuildingType": "House",
                "TargetPosition": {"x": 0, "y": 0},  # missing z
            },
            {"Type": "UpgradeBuilding"},
            {"Type": "MoveUnits", "UnitInstanceIds": [], "TargetPosition": {"x": 1, "y": 0, "z": 1}},
            {"Type": "MoveUnits", "UnitInstanceIds": [10]},
            {"Type": "AttackTarget", "UnitInstanceIds": [10], "TargetEntityInstanceId": 0},
            {"Type": "AttackTarget", "UnitInstanceIds": [], "TargetEntityInstanceId": 99},
            {"Type": "AssignWorkersToResource", "UnitInstanceIds": [10]},
            {"Type": "AssignWorkersToResource", "UnitInstanceIds": [], "ResourceType": "Wood"},
            {"Type": "AssignWorkersToFarm", "UnitInstanceIds": []},
            {"Type": "StopUnits", "UnitInstanceIds": []},
        ]
        for idx, action in enumerate(invalid_actions):
            self._assert_invalid(
                {"PlanId": f"bad-{idx}", "Summary": "Invalid action", "Actions": [action]},
                msg=f"Action case {idx} should fail schema validation: {action}",
            )

    def test_schema_enums_match_csharp_definitions(self) -> None:
        action_props = self.schema["$defs"]["AiAction"]["properties"]
        self.assertEqual(
            action_props["Type"]["enum"],
            _extract_csharp_enum_names(VALIDATOR_CS_PATH, "AiActionType"),
        )
        self.assertEqual(
            action_props["UnitType"]["enum"],
            _extract_csharp_enum_names(UNIT_DATA_CS_PATH, "UnitType"),
        )
        self.assertEqual(
            action_props["BuildingType"]["enum"],
            _extract_csharp_enum_names(BUILDING_DATA_CS_PATH, "BuildingType"),
        )


if __name__ == "__main__":
    unittest.main()
