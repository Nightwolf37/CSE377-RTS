"""Pluggable System Two tool-calling LLM providers (OpenAI, Gemini, Anthropic, Ollama, Mock).

Uses lightweight `httpx` JSON HTTP clients so all providers work cleanly on
Python 3.10–3.15 without extra SDK dependencies, and provides a deterministic
multi-turn tool-calling `MockLlmClient` for offline CI and CSE-377 evaluation.
"""

from __future__ import annotations

import json
import os
import uuid
from dataclasses import dataclass, field
from typing import Any, Literal, Protocol, Sequence

import httpx

LlmProviderName = Literal["openai", "gemini", "anthropic", "ollama", "mock"]


class LlmProviderError(RuntimeError):
    """Raised on LLM transport or protocol failures (never leaks API keys)."""


@dataclass(frozen=True)
class ToolDefinition:
    name: str
    description: str
    input_schema: dict[str, Any]


@dataclass(frozen=True)
class ToolCall:
    id: str
    name: str
    arguments: dict[str, Any]


@dataclass(frozen=True)
class LlmTurnOutput:
    text: str
    tool_calls: list[ToolCall] = field(default_factory=list)
    provider: str = "mock"
    model: str = "mock-commander-v1"


class LlmClient(Protocol):
    provider: str
    model: str

    def generate(
        self,
        messages: Sequence[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> LlmTurnOutput: ...


def _safe_json_loads(raw: Any) -> dict[str, Any]:
    if isinstance(raw, dict):
        return raw
    if isinstance(raw, str) and raw.strip():
        try:
            parsed = json.loads(raw)
            return parsed if isinstance(parsed, dict) else {}
        except json.JSONDecodeError:
            return {}
    return {}


class OpenAiLlmClient:
    """OpenAI Chat Completions tool-calling client."""

    provider = "openai"

    def __init__(
        self,
        *,
        api_key: str,
        model: str = "gpt-4o-mini",
        base_url: str = "https://api.openai.com/v1",
        timeout_seconds: float = 30.0,
    ) -> None:
        if not api_key or not api_key.strip():
            raise LlmProviderError("OPENAI_API_KEY / LLM_API_KEY is required for openai provider.")
        self._api_key = api_key.strip()
        self.model = model
        self._url = f"{base_url.rstrip('/')}/chat/completions"
        self._timeout = timeout_seconds

    def generate(
        self,
        messages: Sequence[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> LlmTurnOutput:
        oai_messages: list[dict[str, Any]] = []
        for msg in messages:
            role = msg["role"]
            if role == "tool":
                oai_messages.append(
                    {
                        "role": "tool",
                        "tool_call_id": msg["tool_call_id"],
                        "content": msg["content"],
                    }
                )
            elif role == "assistant" and msg.get("tool_calls"):
                oai_messages.append(
                    {
                        "role": "assistant",
                        "content": msg.get("content") or "",
                        "tool_calls": [
                            {
                                "id": tc["id"],
                                "type": "function",
                                "function": {
                                    "name": tc["name"],
                                    "arguments": json.dumps(tc["arguments"]),
                                },
                            }
                            for tc in msg["tool_calls"]
                        ],
                    }
                )
            else:
                oai_messages.append({"role": role, "content": msg.get("content", "")})

        payload: dict[str, Any] = {
            "model": self.model,
            "messages": oai_messages,
            "temperature": 0.2,
        }
        if tools:
            payload["tools"] = [
                {
                    "type": "function",
                    "function": {
                        "name": t.name,
                        "description": t.description,
                        "parameters": t.input_schema,
                    },
                }
                for t in tools
            ]
            payload["tool_choice"] = "auto"

        headers = {
            "Authorization": f"Bearer {self._api_key}",
            "Content-Type": "application/json",
        }
        try:
            with httpx.Client(timeout=self._timeout) as client:
                resp = client.post(self._url, headers=headers, json=payload)
        except httpx.HTTPError as exc:
            raise LlmProviderError(f"OpenAI request failed: {type(exc).__name__}") from exc

        if resp.status_code >= 400:
            raise LlmProviderError(f"OpenAI API returned HTTP {resp.status_code}.")

        data = resp.json()
        choice_msg = data["choices"][0]["message"]
        text = choice_msg.get("content") or ""
        calls: list[ToolCall] = []
        for raw_tc in choice_msg.get("tool_calls") or []:
            fn = raw_tc.get("function") or {}
            calls.append(
                ToolCall(
                    id=str(raw_tc.get("id") or f"call_{uuid.uuid4().hex[:8]}"),
                    name=str(fn.get("name") or ""),
                    arguments=_safe_json_loads(fn.get("arguments")),
                )
            )
        return LlmTurnOutput(text=text, tool_calls=calls, provider=self.provider, model=self.model)


class GeminiLlmClient:
    """Google Gemini generateContent tool-calling client."""

    provider = "gemini"

    def __init__(
        self,
        *,
        api_key: str,
        model: str = "gemini-2.5-flash",
        base_url: str = "https://generativelanguage.googleapis.com/v1beta",
        timeout_seconds: float = 30.0,
    ) -> None:
        if not api_key or not api_key.strip():
            raise LlmProviderError("GEMINI_API_KEY / LLM_API_KEY is required for gemini provider.")
        self._api_key = api_key.strip()
        self.model = model
        self._url = f"{base_url.rstrip('/')}/models/{model}:generateContent"
        self._timeout = timeout_seconds

    def generate(
        self,
        messages: Sequence[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> LlmTurnOutput:
        system_texts: list[str] = []
        contents: list[dict[str, Any]] = []
        for msg in messages:
            role = msg["role"]
            if role == "system":
                system_texts.append(str(msg.get("content", "")))
            elif role == "user":
                contents.append({"role": "user", "parts": [{"text": str(msg.get("content", ""))}]})
            elif role == "assistant":
                parts: list[dict[str, Any]] = []
                if msg.get("content"):
                    parts.append({"text": str(msg["content"])})
                for tc in msg.get("tool_calls") or []:
                    parts.append({"functionCall": {"name": tc["name"], "args": tc["arguments"]}})
                if parts:
                    contents.append({"role": "model", "parts": parts})
            elif role == "tool":
                contents.append(
                    {
                        "role": "user",
                        "parts": [
                            {
                                "functionResponse": {
                                    "name": msg.get("name", "tool"),
                                    "response": {"result": _safe_json_loads(msg.get("content"))},
                                }
                            }
                        ],
                    }
                )

        payload: dict[str, Any] = {
            "contents": contents,
            "generationConfig": {"temperature": 0.2},
        }
        if system_texts:
            payload["systemInstruction"] = {"parts": [{"text": "\n\n".join(system_texts)}]}
        if tools:
            payload["tools"] = [
                {
                    "functionDeclarations": [
                        {
                            "name": t.name,
                            "description": t.description,
                            "parameters": t.input_schema,
                        }
                        for t in tools
                    ]
                }
            ]

        headers = {
            "x-goog-api-key": self._api_key,
            "Content-Type": "application/json",
        }
        try:
            with httpx.Client(timeout=self._timeout) as client:
                resp = client.post(self._url, headers=headers, json=payload)
        except httpx.HTTPError as exc:
            raise LlmProviderError(f"Gemini request failed: {type(exc).__name__}") from exc

        if resp.status_code >= 400:
            raise LlmProviderError(f"Gemini API returned HTTP {resp.status_code}.")

        data = resp.json()
        parts = data.get("candidates", [{}])[0].get("content", {}).get("parts", [])
        text_chunks: list[str] = []
        calls: list[ToolCall] = []
        for part in parts:
            if "text" in part and isinstance(part["text"], str):
                text_chunks.append(part["text"])
            if "functionCall" in part and isinstance(part["functionCall"], dict):
                fc = part["functionCall"]
                calls.append(
                    ToolCall(
                        id=f"call_{uuid.uuid4().hex[:8]}",
                        name=str(fc.get("name") or ""),
                        arguments=_safe_json_loads(fc.get("args")),
                    )
                )
        return LlmTurnOutput(
            text="\n".join(text_chunks).strip(),
            tool_calls=calls,
            provider=self.provider,
            model=self.model,
        )


class AnthropicLlmClient:
    """Anthropic Messages API tool-calling client."""

    provider = "anthropic"

    def __init__(
        self,
        *,
        api_key: str,
        model: str = "claude-3-5-sonnet-latest",
        base_url: str = "https://api.anthropic.com/v1",
        timeout_seconds: float = 30.0,
    ) -> None:
        if not api_key or not api_key.strip():
            raise LlmProviderError("ANTHROPIC_API_KEY / LLM_API_KEY is required for anthropic provider.")
        self._api_key = api_key.strip()
        self.model = model
        self._url = f"{base_url.rstrip('/')}/messages"
        self._timeout = timeout_seconds

    def generate(
        self,
        messages: Sequence[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> LlmTurnOutput:
        system_texts: list[str] = []
        anth_messages: list[dict[str, Any]] = []
        for msg in messages:
            role = msg["role"]
            if role == "system":
                system_texts.append(str(msg.get("content", "")))
            elif role == "user":
                anth_messages.append({"role": "user", "content": str(msg.get("content", ""))})
            elif role == "assistant":
                blocks: list[dict[str, Any]] = []
                if msg.get("content"):
                    blocks.append({"type": "text", "text": str(msg["content"])})
                for tc in msg.get("tool_calls") or []:
                    blocks.append(
                        {
                            "type": "tool_use",
                            "id": tc["id"],
                            "name": tc["name"],
                            "input": tc["arguments"],
                        }
                    )
                anth_messages.append({"role": "assistant", "content": blocks or ""})
            elif role == "tool":
                anth_messages.append(
                    {
                        "role": "user",
                        "content": [
                            {
                                "type": "tool_result",
                                "tool_use_id": msg["tool_call_id"],
                                "content": str(msg.get("content", "")),
                            }
                        ],
                    }
                )

        payload: dict[str, Any] = {
            "model": self.model,
            "max_tokens": 1024,
            "messages": anth_messages,
        }
        if system_texts:
            payload["system"] = "\n\n".join(system_texts)
        if tools:
            payload["tools"] = [
                {
                    "name": t.name,
                    "description": t.description,
                    "input_schema": t.input_schema,
                }
                for t in tools
            ]

        headers = {
            "x-api-key": self._api_key,
            "anthropic-version": "2023-06-01",
            "Content-Type": "application/json",
        }
        try:
            with httpx.Client(timeout=self._timeout) as client:
                resp = client.post(self._url, headers=headers, json=payload)
        except httpx.HTTPError as exc:
            raise LlmProviderError(f"Anthropic request failed: {type(exc).__name__}") from exc

        if resp.status_code >= 400:
            raise LlmProviderError(f"Anthropic API returned HTTP {resp.status_code}.")

        data = resp.json()
        text_chunks: list[str] = []
        calls: list[ToolCall] = []
        for block in data.get("content") or []:
            if block.get("type") == "text":
                text_chunks.append(str(block.get("text", "")))
            elif block.get("type") == "tool_use":
                calls.append(
                    ToolCall(
                        id=str(block.get("id") or f"call_{uuid.uuid4().hex[:8]}"),
                        name=str(block.get("name") or ""),
                        arguments=_safe_json_loads(block.get("input")),
                    )
                )
        return LlmTurnOutput(
            text="\n".join(text_chunks).strip(),
            tool_calls=calls,
            provider=self.provider,
            model=self.model,
        )


class OllamaLlmClient:
    """Local Ollama `/api/chat` tool-calling client (default loopback 127.0.0.1:11434)."""

    provider = "ollama"

    def __init__(
        self,
        *,
        model: str = "qwen2.5:7b",
        host: str = "http://127.0.0.1:11434",
        timeout_seconds: float = 120.0,
    ) -> None:
        self.model = model
        self._url = f"{host.rstrip('/')}/api/chat"
        self._timeout = timeout_seconds

    def generate(
        self,
        messages: Sequence[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> LlmTurnOutput:
        ollama_msgs: list[dict[str, Any]] = []
        for msg in messages:
            role = msg["role"]
            entry: dict[str, Any] = {"role": role, "content": str(msg.get("content", ""))}
            if role == "tool" and msg.get("name"):
                entry["tool_name"] = str(msg["name"])
            if role == "assistant" and msg.get("tool_calls"):
                entry["tool_calls"] = [
                    {"function": {"name": tc["name"], "arguments": tc["arguments"]}}
                    for tc in msg["tool_calls"]
                ]
            ollama_msgs.append(entry)

        payload: dict[str, Any] = {
            "model": self.model,
            "messages": ollama_msgs,
            "stream": False,
            "options": {"temperature": 0.1},
        }
        if tools:
            payload["tools"] = [
                {
                    "type": "function",
                    "function": {
                        "name": t.name,
                        "description": t.description,
                        "parameters": t.input_schema,
                    },
                }
                for t in tools
            ]

        try:
            with httpx.Client(timeout=self._timeout) as client:
                resp = client.post(self._url, json=payload)
        except httpx.HTTPError as exc:
            raise LlmProviderError(f"Ollama request failed: {type(exc).__name__}") from exc

        if resp.status_code >= 400:
            raise LlmProviderError(f"Ollama API returned HTTP {resp.status_code}.")

        data = resp.json()
        msg_obj = data.get("message") or {}
        text = str(msg_obj.get("content") or "")
        calls: list[ToolCall] = []
        for raw_tc in msg_obj.get("tool_calls") or []:
            fn = raw_tc.get("function") or {}
            calls.append(
                ToolCall(
                    id=f"call_{uuid.uuid4().hex[:8]}",
                    name=str(fn.get("name") or ""),
                    arguments=_safe_json_loads(fn.get("arguments")),
                )
            )
        if not calls and tools and text:
            # Llama 3.1 via Ollama occasionally emits raw {"name": ..., "parameters": ...} in content.
            allowed_names = {t.name for t in tools}
            decoder = json.JSONDecoder()
            idx = 0
            while idx < len(text):
                brace = text.find("{", idx)
                if brace < 0:
                    break
                try:
                    obj, end = decoder.raw_decode(text, brace)
                except json.JSONDecodeError:
                    idx = brace + 1
                    continue
                idx = end
                if (
                    isinstance(obj, dict)
                    and isinstance(obj.get("name"), str)
                    and obj["name"] in allowed_names
                    and ("parameters" in obj or "arguments" in obj)
                ):
                    raw_args = obj.get("parameters") if "parameters" in obj else obj.get("arguments")
                    calls.append(
                        ToolCall(
                            id=f"call_{uuid.uuid4().hex[:8]}",
                            name=obj["name"],
                            arguments=_safe_json_loads(raw_args),
                        )
                    )
            if calls:
                text = ""
        return LlmTurnOutput(text=text, tool_calls=calls, provider=self.provider, model=self.model)


class MockToolCallingLlmClient:
    """Deterministic multi-turn tool-calling LLM for offline CI & CSE-377 evaluation.

    Exercises the full MCP tool-calling contract:
    - Round 1: calls the minimal router-allowed MCP inspection/RAG tools.
    - Round 2: constructs candidate RTS actions from real MCP tool observations and
      calls `estimate_plan_cost(actions)` before finalizing.
    - Round 3: emits concise strategic reasoning + schema-valid `ActionPlan` JSON
      (or advisory-only synthesis for knowledge-only / infeasible plans).
    """

    provider = "mock"

    def __init__(self, model: str = "mock-commander-v1") -> None:
        self.model = model

    def generate(
        self,
        messages: Sequence[dict[str, Any]],
        tools: Sequence[ToolDefinition],
    ) -> LlmTurnOutput:
        allowed_tool_names = [t.name for t in tools]
        allowed_set = set(allowed_tool_names)

        user_prompt = ""
        for msg in messages:
            if msg["role"] == "user":
                user_prompt = str(msg.get("content", ""))
                break

        tool_results: dict[str, dict[str, Any]] = {}
        for msg in messages:
            if msg["role"] == "tool":
                tool_results[str(msg.get("name", ""))] = _safe_json_loads(msg.get("content"))

        # Round 1: call inspection / knowledge tools that haven't been called yet.
        initial_calls: list[ToolCall] = []
        if allowed_set == {"search_game_knowledge"} and "search_game_knowledge" not in tool_results:
            initial_calls.append(
                ToolCall(
                    id="call_rag_1",
                    name="search_game_knowledge",
                    arguments={"query": user_prompt, "top_k": 3},
                )
            )
            return LlmTurnOutput(text="", tool_calls=initial_calls, provider=self.provider, model=self.model)

        inspect_order = (
            "get_player_resources",
            "get_army_status",
            "get_visible_enemies",
            "get_technology_status",
            "search_game_knowledge",
        )
        for idx, t_name in enumerate(inspect_order, start=1):
            if t_name in allowed_set and t_name not in tool_results:
                args = {"query": user_prompt, "top_k": 3} if t_name == "search_game_knowledge" else {}
                initial_calls.append(ToolCall(id=f"call_obs_{idx}", name=t_name, arguments=args))

        if initial_calls:
            return LlmTurnOutput(text="", tool_calls=initial_calls, provider=self.provider, model=self.model)

        # Knowledge-only synthesis (no ActionPlan needed).
        if allowed_set == {"search_game_knowledge"}:
            rag = tool_results.get("search_game_knowledge", {})
            chunks = rag.get("results") or []
            if not chunks:
                return LlmTurnOutput(
                    text="No matching static game knowledge records were found for that query.",
                    provider=self.provider,
                    model=self.model,
                )
            top = chunks[0]
            return LlmTurnOutput(
                text=(
                    f"Based on the RTS knowledge base ({top.get('entity_name', 'Rule')}): "
                    f"{top.get('content', '')}"
                ),
                provider=self.provider,
                model=self.model,
            )

        # Build candidate actions grounded in real MCP observations.
        actions, summary, posture, rationale = self._propose_candidate_actions(
            user_prompt, tool_results
        )

        # Round 2: always call estimate_plan_cost(actions) before finalizing an ActionPlan.
        if actions and "estimate_plan_cost" in allowed_set and "estimate_plan_cost" not in tool_results:
            return LlmTurnOutput(
                text="",
                tool_calls=[
                    ToolCall(
                        id="call_est_1",
                        name="estimate_plan_cost",
                        arguments={"actions": actions},
                    )
                ],
                provider=self.provider,
                model=self.model,
            )

        # Round 3: emit concise explanation + schema-valid ActionPlan JSON if valid.
        est = tool_results.get("estimate_plan_cost")
        if actions and est and est.get("is_valid"):
            plan = {
                "PlanId": f"plan-{uuid.uuid4().hex[:8]}",
                "Summary": summary,
                "Rationale": rationale,
                "Posture": posture,
                "Confidence": 0.88,
                "Actions": actions,
            }
            cost = est.get("total_cost") or {}
            explanation = (
                f"{summary}. {rationale} "
                f"Estimated cost: {cost.get('wood', 0)} Wood, {cost.get('iron', 0)} Iron, "
                f"{cost.get('food', 0)} Food, {cost.get('gold', 0)} Gold. "
                "Please review and click APPROVE or REJECT."
            )
            return LlmTurnOutput(
                text=f"{explanation}\n\n```json\n{json.dumps(plan, indent=2)}\n```",
                provider=self.provider,
                model=self.model,
            )

        # Advisory-only reply when no valid/affordable actions apply.
        reason = est.get("failure_reason") if isinstance(est, dict) else "No immediate actions required."
        enemies = tool_results.get("get_visible_enemies") or {}
        fow_clause = (
            "No enemy forces are currently visible within Fog of War; scout before committing."
            if int(enemies.get("visible_enemy_count", 0)) == 0
            else f"{enemies.get('visible_enemy_count')} visible enemy entit(y/ies) spotted."
        )
        return LlmTurnOutput(
            text=f"Strategic advisory: {fow_clause} {reason}",
            provider=self.provider,
            model=self.model,
        )

    @staticmethod
    def _propose_candidate_actions(
        prompt: str,
        obs: dict[str, dict[str, Any]],
    ) -> tuple[list[dict[str, Any]], str, str, str]:
        res = obs.get("get_player_resources") or {}
        army = obs.get("get_army_status") or {}
        enemies = obs.get("get_visible_enemies") or {}
        tech = obs.get("get_technology_status") or {}

        actions: list[dict[str, Any]] = []
        prompt_lower = prompt.lower()
        enemy_units = enemies.get("enemy_units") or []
        enemy_by_type = enemies.get("enemy_units_by_type") or {}
        friendly_by_type = army.get("by_type") or {}
        tech_tier = int(tech.get("tech_tier", 1))
        total_workers = int(res.get("total_workers", 0))
        food = int(res.get("food", 0))
        iron = int(res.get("iron", 0))
        wood = int(res.get("wood", 0))
        gold = int(res.get("gold", 0))
        pop = res.get("population") or {}
        pop_avail = int(pop.get("available", 0))

        # 1. Combat counter / defense against visible enemies
        if enemy_units:
            target = enemy_units[0]
            target_id = int(target["instance_id"])
            has_cavalry = int(enemy_by_type.get("Cavalry", 0)) > 0

            if has_cavalry and tech_tier >= 2 and food >= 60 and iron >= 40 and total_workers >= 1:
                actions.append({"Type": "TrainUnit", "UnitType": "Spearman"})
            elif food >= 60 and iron >= 20 and total_workers >= 1:
                actions.append({"Type": "TrainUnit", "UnitType": "Swordsman"})

            attackers: list[int] = []
            for unit_type in ("Spearman", "Swordsman", "Archer", "Cavalry"):
                info = friendly_by_type.get(unit_type) or {}
                attackers.extend(info.get("sample_unit_ids") or [])
            if attackers:
                actions.append(
                    {
                        "Type": "AttackTarget",
                        "UnitInstanceIds": attackers[:4],
                        "TargetEntityInstanceId": target_id,
                    }
                )
            if actions:
                posture = "counter" if has_cavalry else "defend"
                return (
                    actions,
                    "Counter visible enemy threat and reinforce frontline",
                    posture,
                    "Visible enemy forces detected inside Fog of War; focus fire and train counter units.",
                )

        # 2. Tech upgrade if requested or clearly affordable
        upgrades = tech.get("available_upgrades") or []
        for up in upgrades:
            if up.get("can_start_now") and (
                "upgrade" in prompt_lower or "tier" in prompt_lower or "t2" in prompt_lower or "tech" in prompt_lower
            ):
                bldg_type = str(up["from_building"]).split("_", 1)[0]
                actions.append({"Type": "UpgradeBuilding", "BuildingType": bldg_type})
                return (
                    actions,
                    f"Start {up['to_building']} technology upgrade",
                    "tech_up",
                    f"Resources and prerequisites are ready for {up['from_building']} -> {up['to_building']}.",
                )

        # 3. Economy optimization (assign idle workers / train Worker / build House)
        worker_info = friendly_by_type.get("Worker") or {}
        worker_ids = list(worker_info.get("sample_unit_ids") or [])
        idle_workers = int(res.get("idle_workers", 0))

        if idle_workers > 0 and worker_ids:
            # Prefer Farm if a constructed farm has open slots, otherwise Wood.
            constructed = tech.get("constructed_buildings") or []
            has_open_farm = any(
                b.get("type") == "Farm"
                and int(b.get("occupied_worker_slots", 0)) < int(b.get("max_worker_slots", 4))
                for b in constructed
            )
            if has_open_farm:
                actions.append(
                    {"Type": "AssignWorkersToFarm", "UnitInstanceIds": worker_ids[:1]}
                )
            else:
                actions.append(
                    {
                        "Type": "AssignWorkersToResource",
                        "UnitInstanceIds": worker_ids[:1],
                        "ResourceType": "Wood",
                    }
                )

        if food >= 50 and pop_avail >= 1:
            actions.append({"Type": "TrainUnit", "UnitType": "Worker"})
        elif wood >= 50 and iron >= 20 and pop_avail <= 1:
            actions.append(
                {
                    "Type": "PlaceBuilding",
                    "BuildingType": "House",
                    "TargetPosition": {"x": -68.0, "y": 0.0, "z": -68.0},
                }
            )

        if actions:
            return (
                actions,
                "Optimize economy and worker production",
                "economy",
                "No enemies are currently visible in Fog of War; keep workers active and grow economy safely.",
            )

        return [], "Advisory assessment", "expand", "Hold position and continue gathering resources."


def create_llm_client_from_env(
    *,
    provider: str | None = None,
    model: str | None = None,
    api_key: str | None = None,
) -> LlmClient:
    """Create a configured LLM provider from explicit args or environment variables."""
    raw_provider = (provider or os.environ.get("LLM_PROVIDER") or "mock").strip().lower()
    if raw_provider == "mock":
        return MockToolCallingLlmClient(model=model or os.environ.get("LLM_MODEL") or "mock-commander-v1")

    if raw_provider == "openai":
        key = api_key or os.environ.get("OPENAI_API_KEY") or os.environ.get("LLM_API_KEY") or ""
        return OpenAiLlmClient(
            api_key=key,
            model=model or os.environ.get("LLM_MODEL") or "gpt-4o-mini",
            base_url=os.environ.get("OPENAI_BASE_URL") or "https://api.openai.com/v1",
        )

    if raw_provider == "gemini":
        key = api_key or os.environ.get("GEMINI_API_KEY") or os.environ.get("LLM_API_KEY") or ""
        return GeminiLlmClient(
            api_key=key,
            model=model or os.environ.get("LLM_MODEL") or "gemini-2.5-flash",
        )

    if raw_provider == "anthropic":
        key = api_key or os.environ.get("ANTHROPIC_API_KEY") or os.environ.get("LLM_API_KEY") or ""
        return AnthropicLlmClient(
            api_key=key,
            model=model or os.environ.get("LLM_MODEL") or "claude-3-5-sonnet-latest",
        )

    if raw_provider == "ollama":
        return OllamaLlmClient(
            model=model or os.environ.get("LLM_MODEL") or "qwen2.5:7b",
            host=os.environ.get("OLLAMA_HOST") or "http://127.0.0.1:11434",
        )

    raise LlmProviderError(
        f"Unsupported LLM_PROVIDER={raw_provider!r}. Choose openai, gemini, anthropic, ollama, or mock."
    )
