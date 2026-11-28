"""HTTP & mock-fixture client for UnityAiBridgeServer (Phase 2 -> Phase 3).

Supports two execution modes:
1. Live mode: connects to Unity's localhost-only ``UnityAiBridgeServer`` using
   ``UNITY_BRIDGE_URL`` and ``UNITY_BRIDGE_TOKEN`` (or auto-discovered
   ``unity_bridge_session.json``) with server-side ``PLAYER_ID`` / ``MATCH_ID``
   session binding.
2. Mock fixture mode: loads a JSON snapshot file (``--mock-snapshot <path>`` or
   ``UNITY_MOCK_SNAPSHOT``) and performs deterministic local cost/prerequisite
   estimation grounded in ``ai/rag/knowledge/{units,technologies}.json``.
"""

from __future__ import annotations

import json
import os
import tempfile
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import urlparse

import httpx
import jsonschema

REPO_ROOT = Path(__file__).resolve().parents[2]
SCHEMA_PATH = REPO_ROOT / "ai" / "agent" / "schemas" / "action_plan.schema.json"
KNOWLEDGE_DIR = REPO_ROOT / "ai" / "rag" / "knowledge"
DEFAULT_BRIDGE_URL = "http://127.0.0.1:8765"
_LOOPBACK_HOSTS = frozenset({"127.0.0.1", "localhost", "::1"})


class BridgeClientError(RuntimeError):
    """Raised when the Unity bridge client fails or violates session/security invariants."""


class IdentityBindingError(BridgeClientError):
    """Raised when a snapshot violates server-side player_id or match_id binding."""


@dataclass(frozen=True)
class SessionConfig:
    """Server-side bound session scope (never accepted as MCP tool arguments)."""

    player_id: int | None = None
    match_id: str | None = None
    bridge_url: str = DEFAULT_BRIDGE_URL
    bridge_token: str | None = None
    mock_snapshot_path: Path | None = None
    timeout_seconds: float = 5.0


def _default_session_file_candidates() -> list[Path]:
    candidates: list[Path] = []
    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        candidates.append(Path(local_app_data) / "CSE377-RTS" / "unity_bridge_session.json")
    candidates.append(Path(tempfile.gettempdir()) / "CSE377-RTS" / "unity_bridge_session.json")
    return candidates


def load_session_file(session_file: str | Path | None = None) -> dict[str, Any] | None:
    """Attempt to load ``unity_bridge_session.json`` written by UnityAiBridgeServer."""
    paths = [Path(session_file)] if session_file else _default_session_file_candidates()
    for path in paths:
        if path.is_file():
            try:
                data = json.loads(path.read_text(encoding="utf-8-sig"))
                if isinstance(data, dict):
                    return data
            except (OSError, json.JSONDecodeError):
                continue
    return None


def find_session_file_for_port(port: int) -> Path | None:
    """Find a local UnityAiBridgeServer session file matching a loopback TCP port (MPPM multi-instance)."""
    if not isinstance(port, int) or port < 1024 or port > 65535:
        return None
    dirs: list[Path] = []
    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        dirs.append(Path(local_app_data) / "CSE377-RTS")
    dirs.append(Path(tempfile.gettempdir()) / "CSE377-RTS")

    for base in dirs:
        for fname in (f"unity_bridge_session_{port}.json", "unity_bridge_session.json"):
            candidate = base / fname
            if not candidate.is_file():
                continue
            try:
                data = json.loads(candidate.read_text(encoding="utf-8-sig"))
            except (OSError, json.JSONDecodeError):
                continue
            if isinstance(data, dict) and int(data.get("port", 0)) == port and data.get("token"):
                return candidate
    return None


def validate_loopback_url(url: str) -> str:
    """Ensure the Unity bridge URL targets loopback only so bearer tokens never leave localhost."""
    if not isinstance(url, str) or not url.strip():
        raise BridgeClientError("UNITY_BRIDGE_URL must be a non-empty loopback URL.")

    parsed = urlparse(url.strip())
    if parsed.scheme not in ("http", "https"):
        raise BridgeClientError(f"Unsupported UNITY_BRIDGE_URL scheme '{parsed.scheme}'.")
    host = (parsed.hostname or "").lower()
    if host not in _LOOPBACK_HOSTS:
        raise BridgeClientError(
            f"Refusing non-loopback UNITY_BRIDGE_URL host '{host}'. "
            "Unity bridge connections are restricted to 127.0.0.1 / localhost."
        )
    return url.strip().rstrip("/")


def _parse_optional_int(raw: str | None, env_name: str) -> int | None:
    if raw is None or not str(raw).strip():
        return None
    try:
        return int(str(raw).strip())
    except ValueError as exc:
        raise BridgeClientError(f"{env_name} must be an integer, got {raw!r}.") from exc


def _load_json(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8-sig"))


class UnityBridgeClient:
    """Client for UnityAiBridgeServer with deterministic offline mock-snapshot support."""

    def __init__(
        self,
        config: SessionConfig,
        *,
        knowledge_dir: Path | str | None = None,
        schema_path: Path | str | None = None,
        session_file: str | Path | None = None,
        allow_session_reload: bool = False,
    ) -> None:
        self.config = config
        self._knowledge_dir = Path(knowledge_dir) if knowledge_dir is not None else KNOWLEDGE_DIR
        self._schema_path = Path(schema_path) if schema_path is not None else SCHEMA_PATH
        self._session_file = session_file
        self._allow_session_reload = allow_session_reload
        self._active_token: str | None = config.bridge_token
        self._bridge_url: str | None = None

        if self.config.mock_snapshot_path is None:
            self._bridge_url = validate_loopback_url(self.config.bridge_url)

        self._schema = _load_json(self._schema_path)
        self._plan_validator = jsonschema.Draft202012Validator(self._schema)
        self._units_kb = _load_json(self._knowledge_dir / "units.json")
        self._tech_kb = _load_json(self._knowledge_dir / "technologies.json")

        self._units_by_name: dict[str, dict[str, Any]] = {
            u["name"]: u for u in self._units_kb.get("units", [])
        }
        self._buildings_by_type_and_tier: dict[tuple[str, int], dict[str, Any]] = {}
        self._buildings_by_name: dict[str, dict[str, Any]] = {}
        for bldg in self._tech_kb.get("buildings", []):
            self._buildings_by_name[bldg["name"]] = bldg
            base_type = bldg["name"].split("_", 1)[0]
            self._buildings_by_type_and_tier[(base_type, int(bldg["tier"]))] = bldg

    @classmethod
    def from_env(
        cls,
        *,
        mock_snapshot: str | Path | None = None,
        player_id: int | None = None,
        match_id: str | None = None,
        bridge_url: str | None = None,
        bridge_token: str | None = None,
        session_file: str | Path | None = None,
        timeout_seconds: float = 5.0,
        knowledge_dir: Path | str | None = None,
        schema_path: Path | str | None = None,
    ) -> UnityBridgeClient:
        """Construct a client from explicit arguments, environment variables, or session file."""
        resolved_mock = mock_snapshot or os.environ.get("UNITY_MOCK_SNAPSHOT")
        mock_path = Path(resolved_mock) if resolved_mock else None

        env_player = (
            player_id
            if player_id is not None
            else _parse_optional_int(os.environ.get("PLAYER_ID"), "PLAYER_ID")
        )
        env_match = match_id if match_id is not None else (os.environ.get("MATCH_ID") or "").strip() or None

        resolved_url = (bridge_url or os.environ.get("UNITY_BRIDGE_URL") or "").strip()
        resolved_token = (bridge_token or os.environ.get("UNITY_BRIDGE_TOKEN") or "").strip() or None
        explicit_token = resolved_token is not None
        resolved_session_file = session_file or os.environ.get("UNITY_BRIDGE_SESSION_FILE")

        if mock_path is None and (not resolved_url or not resolved_token):
            session_data = load_session_file(resolved_session_file)
            if session_data:
                if not resolved_url and isinstance(session_data.get("url"), str):
                    resolved_url = session_data["url"].strip()
                if not resolved_token and isinstance(session_data.get("token"), str):
                    resolved_token = session_data["token"].strip()

        if not resolved_url:
            resolved_url = DEFAULT_BRIDGE_URL

        cfg = SessionConfig(
            player_id=env_player,
            match_id=env_match,
            bridge_url=resolved_url,
            bridge_token=resolved_token,
            mock_snapshot_path=mock_path,
            timeout_seconds=timeout_seconds,
        )
        return cls(
            cfg,
            knowledge_dir=knowledge_dir,
            schema_path=schema_path,
            session_file=resolved_session_file,
            allow_session_reload=(mock_path is None and not explicit_token),
        )

    @property
    def is_mock_mode(self) -> bool:
        return self.config.mock_snapshot_path is not None

    @property
    def units_knowledge(self) -> dict[str, Any]:
        return self._units_kb

    @property
    def technologies_knowledge(self) -> dict[str, Any]:
        return self._tech_kb

    def _reload_session_file(self) -> bool:
        """Reload unity_bridge_session.json written by Unity Play Mode (supports restarts)."""
        if not self._allow_session_reload:
            return False
        session_data = load_session_file(self._session_file)
        if not session_data:
            return False
        new_token = str(session_data.get("token") or "").strip() or None
        new_url = str(session_data.get("url") or "").strip()
        changed = False
        if new_url:
            validated = validate_loopback_url(new_url)
            if validated != self._bridge_url:
                self._bridge_url = validated
                changed = True
        if new_token and new_token != self._active_token:
            self._active_token = new_token
            changed = True
        return changed

    def _auth_headers(self) -> dict[str, str]:
        if not self._active_token and self._allow_session_reload:
            self._reload_session_file()
        if not self._active_token:
            raise BridgeClientError(
                "UNITY_BRIDGE_TOKEN is not configured and no unity_bridge_session.json was found. "
                "Start Unity Play Mode with UnityAiBridgeServer active first."
            )
        return {
            "Authorization": f"Bearer {self._active_token}",
            "Accept": "application/json",
        }

    def _request_json(
        self,
        method: str,
        path: str,
        payload: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        if self._bridge_url is None:
            raise BridgeClientError("HTTP request attempted while in mock-snapshot mode.")

        response: httpx.Response | None = None
        for attempt in range(2):
            headers = self._auth_headers()
            url = f"{self._bridge_url}{path}"
            try:
                with httpx.Client(timeout=self.config.timeout_seconds) as client:
                    response = client.request(method, url, headers=headers, json=payload)
            except httpx.HTTPError as exc:
                if attempt == 0 and self._reload_session_file():
                    continue
                # Never echo auth headers or token values in error messages.
                raise BridgeClientError(f"Failed to contact Unity bridge at {url}: {exc}") from exc

            if response.status_code == 401 and attempt == 0 and self._reload_session_file():
                continue
            break

        assert response is not None
        try:
            body = response.json()
        except ValueError as exc:
            raise BridgeClientError(
                f"Unity bridge returned non-JSON response (HTTP {response.status_code})."
            ) from exc

        if response.status_code >= 400:
            err_msg = body.get("error") if isinstance(body, dict) else None
            raise BridgeClientError(
                f"Unity bridge rejected {method} {path} with HTTP {response.status_code}"
                + (f": {err_msg}" if err_msg else "")
            )

        if not isinstance(body, dict):
            raise BridgeClientError(f"Expected JSON object from {method} {path}.")
        return body

    def get_health(self) -> dict[str, Any]:
        """Return Unity bridge health (or synthetic mock health)."""
        if self.is_mock_mode:
            snap = self.get_snapshot()
            return {
                "status": "ok",
                "ready": True,
                "mode": "mock",
                "localPlayerId": snap.get("PlayerId", 0),
                "matchId": snap.get("MatchId"),
                "gameplayControlEnabled": True,
            }
        return self._request_json("GET", "/health")

    def get_snapshot(self) -> dict[str, Any]:
        """Fetch and verify a Fog-of-War-safe snapshot bound to this server session."""
        if self.is_mock_mode:
            assert self.config.mock_snapshot_path is not None
            if not self.config.mock_snapshot_path.is_file():
                raise BridgeClientError(
                    f"Mock snapshot file not found: {self.config.mock_snapshot_path}"
                )
            raw = _load_json(self.config.mock_snapshot_path)
            if not isinstance(raw, dict):
                raise BridgeClientError("Mock snapshot JSON root must be an object.")
        else:
            raw = self._request_json("GET", "/snapshot")

        return self._enforce_session_and_fow_safety(raw)

    def _enforce_session_and_fow_safety(self, raw: dict[str, Any]) -> dict[str, Any]:
        """Verify bound player_id / match_id and strip any forbidden/unseen enemy fields."""
        snap_player_id = raw.get("PlayerId")
        if self.config.player_id is not None and snap_player_id is not None:
            if int(snap_player_id) != self.config.player_id:
                raise IdentityBindingError(
                    f"Snapshot PlayerId ({snap_player_id}) does not match session-bound "
                    f"PLAYER_ID ({self.config.player_id})."
                )

        snap_match_id = raw.get("MatchId")
        if self.config.match_id is not None and snap_match_id:
            if str(snap_match_id) != self.config.match_id:
                raise IdentityBindingError(
                    f"Snapshot MatchId ({snap_match_id!r}) does not match session-bound "
                    f"MATCH_ID ({self.config.match_id!r})."
                )

        bound_player = (
            self.config.player_id
            if self.config.player_id is not None
            else int(snap_player_id if snap_player_id is not None else 0)
        )

        # Defense-in-depth: whitelist only safe snapshot keys; drop any Hidden* or non-visible enemies.
        visible_enemy_units = [
            u
            for u in raw.get("VisibleEnemyUnits", [])
            if isinstance(u, dict)
            and u.get("IsVisible", True) is not False
            and u.get("Visible", True) is not False
            and int(u.get("Health", 1)) > 0
            and int(u.get("OwnerPlayerId", -1)) != bound_player
        ]
        visible_enemy_buildings = [
            b
            for b in raw.get("VisibleEnemyBuildings", [])
            if isinstance(b, dict)
            and b.get("IsVisible", True) is not False
            and b.get("Visible", True) is not False
            and int(b.get("Health", 1)) > 0
            and int(b.get("OwnerPlayerId", -1)) != bound_player
        ]

        return {
            "MatchId": snap_match_id or self.config.match_id or "match-unknown",
            "SnapshotSequence": int(raw.get("SnapshotSequence", 0)),
            "PlayerId": bound_player,
            "MatchTime": float(raw.get("MatchTime", 0.0)),
            "Wood": int(raw.get("Wood", 0)),
            "Iron": int(raw.get("Iron", 0)),
            "Food": int(raw.get("Food", 0)),
            "Gold": int(raw.get("Gold", 0)),
            "CurrentPopulation": int(raw.get("CurrentPopulation", 0)),
            "MaxPopulation": int(raw.get("MaxPopulation", 5)),
            "TechTier": int(raw.get("TechTier", 1)),
            "IdleWorkerCount": int(raw.get("IdleWorkerCount", 0)),
            "BusyWorkerCount": int(raw.get("BusyWorkerCount", 0)),
            "FriendlyUnits": [u for u in raw.get("FriendlyUnits", []) if isinstance(u, dict)],
            "FriendlyBuildings": [b for b in raw.get("FriendlyBuildings", []) if isinstance(b, dict)],
            "VisibleEnemyUnits": visible_enemy_units,
            "VisibleEnemyBuildings": visible_enemy_buildings,
            "DiscoveredResources": [r for r in raw.get("DiscoveredResources", []) if isinstance(r, dict)],
        }

    def validate_actions_schema(self, actions: list[dict[str, Any]]) -> list[str]:
        """Validate actions list against ai/agent/schemas/action_plan.schema.json (no PlayerId)."""
        if not isinstance(actions, list) or len(actions) == 0:
            return ["actions must be a non-empty list of AiAction objects."]

        for idx, action in enumerate(actions):
            if not isinstance(action, dict):
                return [f"Action {idx} must be a JSON object."]
            for key in action:
                if key.lower() == "playerid":
                    return [f"Action {idx}: PlayerId is forbidden and bound server-side."]

        synthetic_plan = {
            "PlanId": "estimate-schema-check",
            "Summary": "Dry-run cost estimate",
            "Actions": actions,
        }
        errors = sorted(self._plan_validator.iter_errors(synthetic_plan), key=lambda e: list(e.path))
        return [
            f"{'.'.join(str(p) for p in err.path) or 'plan'}: {err.message}"
            for err in errors
        ]

    def estimate_plan_cost(self, actions: list[dict[str, Any]]) -> dict[str, Any]:
        """Estimate resource/population/worker costs and validate prerequisites (dry-run only)."""
        schema_errors = self.validate_actions_schema(actions)
        if schema_errors:
            return {
                "total_cost": {"wood": 0, "iron": 0, "food": 0, "gold": 0},
                "can_afford_resources": False,
                "population": {
                    "current": 0,
                    "max": 0,
                    "delta": 0,
                    "projected": 0,
                    "has_space": False,
                },
                "workers": {
                    "available": 0,
                    "required_conscripted": 0,
                    "has_enough": False,
                },
                "is_valid": False,
                "failure_reason": schema_errors[0],
                "missing_prerequisites": schema_errors,
                "warnings": [],
                "source": "schema_validation",
            }

        if not self.is_mock_mode:
            # Never include PlayerId in the payload sent to UnityAiBridgeServer.
            payload = {
                "PlanId": f"est-{uuid.uuid4().hex[:12]}",
                "Summary": "MCP dry-run cost estimate",
                "Actions": actions,
            }
            raw_est = self._request_json("POST", "/estimate-cost", payload=payload)
            return self._normalize_unity_estimate(raw_est)

        snap = self.get_snapshot()
        return self._estimate_plan_cost_locally(actions, snap)

    def propose_plan(self, plan: dict[str, Any]) -> dict[str, Any]:
        """Forward a schema-valid ActionPlan to Unity POST /propose-plan (HITL queue only)."""
        if not isinstance(plan, dict):
            raise BridgeClientError("ActionPlan must be a JSON object.")
        for key in plan:
            if str(key).lower() == "playerid":
                raise BridgeClientError("PlayerId must not be supplied in ActionPlan.")

        errors = sorted(self._plan_validator.iter_errors(plan), key=lambda e: list(e.path))
        if errors:
            raise BridgeClientError(f"ActionPlan schema validation failed: {errors[0].message}")

        if self.is_mock_mode:
            est = self.estimate_plan_cost(plan["Actions"])
            return {
                "accepted": bool(est.get("is_valid")),
                "valid": bool(est.get("is_valid")),
                "planId": plan.get("PlanId"),
                "mode": "mock",
                "estimate": est,
            }

        return self._request_json("POST", "/propose-plan", payload=plan)

    @staticmethod
    def _normalize_unity_estimate(raw: dict[str, Any]) -> dict[str, Any]:
        return {
            "total_cost": {
                "wood": int(raw.get("TotalWood", 0)),
                "iron": int(raw.get("TotalIron", 0)),
                "food": int(raw.get("TotalFood", 0)),
                "gold": int(raw.get("TotalGold", 0)),
            },
            "can_afford_resources": bool(raw.get("CanAffordResources", False)),
            "population": {
                "current": int(raw.get("CurrentPopulation", 0)),
                "max": int(raw.get("MaxPopulation", 0)),
                "delta": int(raw.get("PopulationDelta", 0)),
                "projected": int(raw.get("ProjectedPopulation", 0)),
                "has_space": bool(raw.get("HasPopulationSpace", False)),
            },
            "workers": {
                "available": int(raw.get("AvailableWorkers", 0)),
                "required_conscripted": int(raw.get("RequiredConscriptedWorkers", 0)),
                "has_enough": bool(raw.get("HasEnoughWorkers", False)),
            },
            "is_valid": bool(raw.get("IsValid", False)),
            "failure_reason": raw.get("FailureReason"),
            "missing_prerequisites": list(raw.get("MissingPrerequisites") or []),
            "warnings": list(raw.get("Warnings") or []),
            "source": "unity_bridge",
        }

    def _estimate_plan_cost_locally(
        self,
        actions: list[dict[str, Any]],
        snap: dict[str, Any],
    ) -> dict[str, Any]:
        """Deterministic offline estimator mirroring GameActionValidator.SimulatePlan."""
        total_wood = total_iron = total_food = total_gold = 0
        proj_wood = snap["Wood"]
        proj_iron = snap["Iron"]
        proj_food = snap["Food"]
        proj_gold = snap["Gold"]
        cur_pop = snap["CurrentPopulation"]
        proj_pop = cur_pop
        max_pop = snap["MaxPopulation"]
        pop_delta = 0
        tech_tier = snap["TechTier"]

        friendly_units = snap["FriendlyUnits"]
        friendly_buildings = snap["FriendlyBuildings"]
        visible_enemy_ids = {
            int(e["InstanceId"])
            for e in snap["VisibleEnemyUnits"] + snap["VisibleEnemyBuildings"]
            if "InstanceId" in e
        }
        friendly_units_by_id = {
            int(u["InstanceId"]): u
            for u in friendly_units
            if "InstanceId" in u and int(u.get("Health", 1)) > 0
        }

        living_workers = sum(
            1
            for u in friendly_units
            if u.get("Type") == "Worker" and int(u.get("Health", 1)) > 0
        )
        available_workers = max(
            living_workers,
            int(snap.get("IdleWorkerCount", 0)) + int(snap.get("BusyWorkerCount", 0)),
        )
        remaining_workers = available_workers
        required_conscripted = 0

        can_afford = True
        has_pop_space = True
        has_enough_workers = True
        missing: list[str] = []
        warnings: list[str] = []

        simulated_extra_queued: dict[int, int] = {}
        simulated_upgrading: set[int] = set()
        simulated_assigned_unit_ids: set[int] = set()
        map_half_extent = 120.0

        def _claim_unit_ids(matched_units: list[dict[str, Any]], idx: int, label: str) -> None:
            ids = [int(u["InstanceId"]) for u in matched_units if "InstanceId" in u]
            if any(uid in simulated_assigned_unit_ids for uid in ids):
                missing.append(
                    f"Action {idx}: {label} already assigned by an earlier action in this plan; "
                    "each unit/worker may only receive one order per plan"
                )
            else:
                simulated_assigned_unit_ids.update(ids)

        def _deduct(cost: dict[str, Any], label: str, idx: int) -> None:
            nonlocal total_wood, total_iron, total_food, total_gold
            nonlocal proj_wood, proj_iron, proj_food, proj_gold, can_afford
            w = int(cost.get("wood", 0))
            ir = int(cost.get("iron", 0))
            f = int(cost.get("food", 0))
            g = int(cost.get("gold", 0))
            total_wood += w
            total_iron += ir
            total_food += f
            total_gold += g
            if proj_wood < w or proj_iron < ir or proj_food < f or proj_gold < g:
                can_afford = False
                missing.append(f"Action {idx}: insufficient resources for {label}")
            proj_wood -= w
            proj_iron -= ir
            proj_food -= f
            proj_gold -= g

        def _find_trainer(unit_name: str) -> dict[str, Any] | None:
            for b in friendly_buildings:
                if not b.get("IsConstructed", False) or b.get("IsUpgrading", False):
                    continue
                b_id = int(b.get("InstanceId", 0))
                if b_id in simulated_upgrading:
                    continue
                b_type = str(b.get("Type", ""))
                b_tier = int(b.get("Tier", 1))
                b_info = self._buildings_by_type_and_tier.get((b_type, b_tier))
                if not b_info:
                    continue
                if unit_name not in b_info.get("trainable_units", []):
                    continue
                max_q = int(b_info.get("max_production_queue", 10))
                cur_q = int(b.get("ProductionQueueCount", 0)) + simulated_extra_queued.get(b_id, 0)
                if max_q > 0 and cur_q >= max_q:
                    continue
                return b
            return None

        def _find_upgradeable(bldg_type: str) -> tuple[dict[str, Any] | None, dict[str, Any] | None]:
            for b in friendly_buildings:
                if not b.get("IsConstructed", False) or b.get("IsUpgrading", False):
                    continue
                b_id = int(b.get("InstanceId", 0))
                if b_id in simulated_upgrading:
                    continue
                if str(b.get("Type", "")) != bldg_type:
                    continue
                b_tier = int(b.get("Tier", 1))
                b_info = self._buildings_by_type_and_tier.get((bldg_type, b_tier))
                target_name = b_info.get("upgrade_target") if b_info else None
                if target_name and target_name in self._buildings_by_name:
                    return b, self._buildings_by_name[target_name]
            return None, None

        for idx, action in enumerate(actions):
            a_type = action["Type"]

            if a_type == "TrainUnit":
                unit_name = action["UnitType"]
                u_info = self._units_by_name.get(unit_name)
                if not u_info:
                    missing.append(f"Action {idx}: unknown UnitType '{unit_name}'")
                    continue

                _deduct(u_info["cost"], unit_name, idx)

                trainer = _find_trainer(unit_name)
                if trainer is None:
                    missing.append(
                        f"Action {idx}: no operational building with queue space can train {unit_name}"
                    )
                else:
                    t_id = int(trainer.get("InstanceId", 0))
                    simulated_extra_queued[t_id] = simulated_extra_queued.get(t_id, 0) + 1

                if tech_tier < int(u_info.get("required_tier", 1)):
                    missing.append(
                        f"Action {idx}: {unit_name} requires Tech Tier {u_info['required_tier']}"
                    )

                worker_cost = int(u_info.get("worker_cost", 0))
                pop_cost = int(u_info.get("population_cost", 1))
                requires_worker = unit_name != "Worker"
                if requires_worker:
                    needed = max(1, worker_cost)
                    required_conscripted += needed
                    if remaining_workers < needed:
                        has_enough_workers = False
                        missing.append(
                            f"Action {idx}: {unit_name} requires {needed} worker(s), "
                            f"only {remaining_workers} available"
                        )
                    else:
                        remaining_workers -= needed

                    extra_pop = max(0, pop_cost - needed)
                    if extra_pop > 0 and proj_pop + extra_pop > max_pop:
                        has_pop_space = False
                        missing.append(
                            f"Action {idx}: population cap reached ({proj_pop + extra_pop}/{max_pop})"
                        )
                    proj_pop += extra_pop
                    pop_delta += extra_pop
                else:
                    if proj_pop + pop_cost > max_pop:
                        has_pop_space = False
                        missing.append(
                            f"Action {idx}: population cap reached ({proj_pop + pop_cost}/{max_pop})"
                        )
                    proj_pop += pop_cost
                    pop_delta += pop_cost

            elif a_type == "PlaceBuilding":
                b_type = action["BuildingType"]
                b_info = self._buildings_by_type_and_tier.get((b_type, 1))
                if not b_info:
                    missing.append(f"Action {idx}: Tier-1 BuildingData missing for {b_type}")
                    continue

                _deduct(b_info["cost"], b_info["display_name"], idx)

                req_tier = int(b_info.get("required_tier", 1))
                if tech_tier < req_tier:
                    missing.append(
                        f"Action {idx}: {b_info['display_name']} requires Tech Tier {req_tier}"
                    )

                pos = action["TargetPosition"]
                if abs(float(pos["x"])) > map_half_extent or abs(float(pos["z"])) > map_half_extent:
                    missing.append(f"Action {idx}: building placement is outside map bounds")

                warnings.append(
                    f"Action {idx}: mock mode cannot verify Unity Physics.OverlapBox footprint at "
                    f"({pos['x']}, {pos['z']}); Unity GameActionValidator will re-check on approval."
                )

            elif a_type == "UpgradeBuilding":
                b_type = action["BuildingType"]
                bldg, target_info = _find_upgradeable(b_type)
                if bldg is None or target_info is None:
                    missing.append(f"Action {idx}: no constructed upgradeable {b_type} found")
                    continue

                _deduct(target_info["cost"], target_info["display_name"], idx)
                req_tier = int(target_info.get("required_tier", 1))
                if tech_tier < req_tier:
                    missing.append(
                        f"Action {idx}: upgrade to {target_info['display_name']} requires Tech Tier {req_tier}"
                    )
                simulated_upgrading.add(int(bldg.get("InstanceId", 0)))

            elif a_type == "AttackTarget":
                matched = [
                    friendly_units_by_id[int(uid)]
                    for uid in action["UnitInstanceIds"]
                    if int(uid) in friendly_units_by_id
                ]
                if not matched:
                    missing.append(f"Action {idx}: no alive friendly units matched UnitInstanceIds")
                else:
                    _claim_unit_ids(matched, idx, "unit(s)")

                target_id = int(action["TargetEntityInstanceId"])
                if target_id not in visible_enemy_ids:
                    missing.append(
                        f"Action {idx}: target entity {target_id} is not a visible enemy in Fog of War"
                    )

            elif a_type == "MoveUnits":
                matched = [
                    friendly_units_by_id[int(uid)]
                    for uid in action["UnitInstanceIds"]
                    if int(uid) in friendly_units_by_id
                ]
                if not matched:
                    missing.append(f"Action {idx}: no alive friendly units matched UnitInstanceIds")
                else:
                    _claim_unit_ids(matched, idx, "unit(s)")
                pos = action["TargetPosition"]
                if abs(float(pos["x"])) > map_half_extent or abs(float(pos["z"])) > map_half_extent:
                    missing.append(f"Action {idx}: TargetPosition is outside map bounds")

            elif a_type == "StopUnits":
                matched = [
                    friendly_units_by_id[int(uid)]
                    for uid in action["UnitInstanceIds"]
                    if int(uid) in friendly_units_by_id
                ]
                if not matched:
                    missing.append(f"Action {idx}: no alive friendly units matched UnitInstanceIds")
                else:
                    _claim_unit_ids(matched, idx, "unit(s)")

            elif a_type == "AssignWorkersToResource":
                res_type = action["ResourceType"]
                matched_workers = [
                    friendly_units_by_id[int(uid)]
                    for uid in action["UnitInstanceIds"]
                    if int(uid) in friendly_units_by_id
                    and friendly_units_by_id[int(uid)].get("Type") == "Worker"
                ]
                if not matched_workers or remaining_workers <= 0:
                    missing.append(f"Action {idx}: no available worker in UnitInstanceIds")
                else:
                    _claim_unit_ids(matched_workers, idx, "worker(s)")
                has_node = any(
                    r.get("ResourceType") == res_type and int(r.get("Remaining", 0)) > 0
                    for r in snap["DiscoveredResources"]
                )
                if not has_node:
                    missing.append(
                        f"Action {idx}: no explored {res_type} resource node available"
                    )

            elif a_type == "AssignWorkersToFarm":
                matched_workers = [
                    friendly_units_by_id[int(uid)]
                    for uid in action["UnitInstanceIds"]
                    if int(uid) in friendly_units_by_id
                    and friendly_units_by_id[int(uid)].get("Type") == "Worker"
                ]
                if not matched_workers or remaining_workers <= 0:
                    missing.append(f"Action {idx}: no available worker in UnitInstanceIds")
                else:
                    _claim_unit_ids(matched_workers, idx, "worker(s)")
                has_farm = any(
                    b.get("Type") == "Farm"
                    and b.get("IsConstructed", False)
                    and int(b.get("OccupiedWorkerSlots", 0)) < int(b.get("MaxWorkerSlots", 4))
                    for b in friendly_buildings
                )
                if not has_farm:
                    missing.append(f"Action {idx}: no operational farm with available slots")

        is_valid = len(missing) == 0
        return {
            "total_cost": {
                "wood": total_wood,
                "iron": total_iron,
                "food": total_food,
                "gold": total_gold,
            },
            "can_afford_resources": can_afford,
            "population": {
                "current": cur_pop,
                "max": max_pop,
                "delta": pop_delta,
                "projected": proj_pop,
                "has_space": has_pop_space,
            },
            "workers": {
                "available": available_workers,
                "required_conscripted": required_conscripted,
                "has_enough": has_enough_workers,
            },
            "is_valid": is_valid,
            "failure_reason": None if is_valid else missing[0],
            "missing_prerequisites": missing,
            "warnings": warnings,
            "source": "mock_estimator",
        }
