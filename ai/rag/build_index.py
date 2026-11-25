"""Deterministic offline index builder for CSE377-RTS static knowledge base.

Builds a local SQLite FTS5 + metadata store (`knowledge.db`), normalized chunk
dump (`chunks.json`), and cryptographic manifest (`manifest.json`) inside
`ai/rag/.index/` using only Python standard library modules.

Works identically via:
    python ai/rag/build_index.py
    python -m ai.rag.build_index
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import sqlite3
from pathlib import Path
from typing import Any

SCHEMA_VERSION = "1.0"
DEFAULT_KNOWLEDGE_DIR = Path(__file__).resolve().parent / "knowledge"
DEFAULT_INDEX_DIR = Path(__file__).resolve().parent / ".index"

_RULES_TIER2_SLUGS = {
    "combat_siege_unit_counters",
    "construction_building_upgrades",
}


def _slugify(text: str) -> str:
    tokens = re.findall(r"[a-z0-9]+", text.lower())
    return "_".join(tokens)


def _format_cost(cost: dict[str, Any]) -> str:
    return (
        f"Wood {cost.get('wood', 0)}, "
        f"Iron {cost.get('iron', 0)}, "
        f"Food {cost.get('food', 0)}, "
        f"Gold {cost.get('gold', 0)}"
    )


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha256_file(path: Path) -> str:
    return _sha256_bytes(path.read_bytes())


def _compute_sources_sha256(knowledge_dir: Path) -> str:
    hasher = hashlib.sha256()
    for filename in ("rules.md", "technologies.json", "units.json"):
        file_path = knowledge_dir / filename
        normalized = file_path.read_text(encoding="utf-8").replace("\r\n", "\n")
        hasher.update(filename.encode("utf-8"))
        hasher.update(b"\0")
        hasher.update(normalized.encode("utf-8"))
        hasher.update(b"\0")
    return hasher.hexdigest()


def _build_unit_chunks(units_data: dict[str, Any]) -> list[dict[str, Any]]:
    chunks: list[dict[str, Any]] = []
    for unit in units_data.get("units", []):
        unit_id = unit["id"]
        name = unit["name"]
        stats = unit["stats"]
        cost = unit["cost"]
        eff_tier = int(unit["effective_tech_tier"])
        raw_tier = int(unit["required_tier"])
        trained_at = ", ".join(unit.get("trained_at", []))
        counters = ", ".join(unit.get("counters", [])) or "None"
        weak_against = ", ".join(unit.get("weak_against", [])) or "None"

        counter_parts: list[str] = []
        for mod in unit.get("counter_modifiers", []):
            counter_parts.append(
                f"{mod['damage_multiplier']}x damage vs {mod['target_unit']} "
                f"({mod['effective_damage']} effective damage)"
            )
        counter_mod_text = "; ".join(counter_parts) if counter_parts else "None"

        projectile_text = "Melee"
        if stats.get("is_ranged"):
            homing_label = (
                "homing (tracks moving targets)"
                if stats.get("projectile_homing")
                else "non-homing (fires at launch position)"
            )
            projectile_text = (
                f"Ranged projectile (speed {stats['projectile_speed']}, "
                f"arcHeight {stats['projectile_arc_height']}, {homing_label})"
            )

        content = (
            f"Unit: {name} (Type {unit['enum_type']}, Role: {unit['role']}). "
            f"Cost: {_format_cost(cost)}. "
            f"TrainTime: {unit['train_time']}s. "
            f"PopulationCost: {unit['population_cost']}, WorkerCost (conscription): {unit['worker_cost']}. "
            f"Trained at: {trained_at}. "
            f"Effective Tech Tier: {eff_tier} (raw asset RequiredTier: {raw_tier}). "
            f"Combat Stats: MaxHealth {stats['max_health']}, Damage {stats['damage']}, "
            f"Speed {stats['speed']}, AttackRange {stats['attack_range']}, "
            f"AttackCooldown {stats['attack_cooldown']}s, AggroRange {stats['aggro_range']}, "
            f"VisionRange {stats['vision_range']}, SplashRadius {stats['splash_radius']}, "
            f"BuildingDamageMultiplier {stats['building_damage_multiplier']}x. "
            f"Attack Mode: {projectile_text}. "
            f"Counter Modifiers: {counter_mod_text}. "
            f"Counters: {counters}. Weak against: {weak_against}. "
            f"{unit.get('notes', '')}"
        ).strip()

        aliases_list = list(unit.get("aliases", []))
        if unit.get("is_siege"):
            aliases_list.extend(["siege", "siege unit", "siege units"])
        aliases_list.extend([name.lower(), f"tier {eff_tier}", f"t{eff_tier}"])
        aliases = " ".join(dict.fromkeys(aliases_list))

        metadata = {
            "source_file": "units.json",
            "enum_type": unit["enum_type"],
            "role": unit["role"],
            "is_military": bool(unit["is_military"]),
            "is_siege": bool(unit["is_siege"]),
            "cost": cost,
            "stats": stats,
            "train_time": unit["train_time"],
            "population_cost": unit["population_cost"],
            "worker_cost": unit["worker_cost"],
            "required_tier": raw_tier,
            "effective_tech_tier": eff_tier,
            "trained_at": unit.get("trained_at", []),
            "counter_modifiers": unit.get("counter_modifiers", []),
            "counters": unit.get("counters", []),
            "weak_against": unit.get("weak_against", []),
            "asset_path": unit["asset_path"],
            "prefab_guid": unit["prefab_guid"],
        }

        chunks.append(
            {
                "doc_id": f"unit_{unit_id}",
                "category": "units",
                "entity_name": name,
                "tier": eff_tier,
                "aliases": aliases,
                "content": content,
                "metadata": metadata,
            }
        )
    return chunks


def _build_technology_chunks(tech_data: dict[str, Any]) -> list[dict[str, Any]]:
    chunks: list[dict[str, Any]] = []

    for bldg in tech_data.get("buildings", []):
        bldg_id = bldg["id"]
        name = bldg["name"]
        tier = max(int(bldg["tier"]), int(bldg["required_tier"]))
        cost = bldg["cost"]
        trainable = ", ".join(bldg.get("trainable_units", [])) or "None"
        upgrade_target = bldg.get("upgrade_target") or "None"

        content = (
            f"Building: {name} ({bldg['display_name']}, Type {bldg['enum_type']}, Tier {bldg['tier']}). "
            f"Cost: {_format_cost(cost)}. "
            f"MaxHealth: {bldg['max_health']}, BuildTime: {bldg['build_time']}s, "
            f"RequiredTier: {bldg['required_tier']}. "
            f"UpgradeTarget: {upgrade_target}. "
            f"PopulationBonus: +{bldg['population_bonus']}, MaxWorkerSlots: {bldg['max_worker_slots']}, "
            f"MaxProductionQueue: {bldg['max_production_queue']}, "
            f"RequiresWorkerToTrain: {bldg['requires_worker_to_train']}. "
            f"TrainableUnits: {trainable}. "
            f"VisionRange: {bldg['vision_range']} (unconstructed {bldg['unconstructed_vision_range']}). "
            f"{bldg.get('notes', '')}"
        ).strip()

        aliases_list = list(bldg.get("aliases", []))
        aliases_list.extend([name.lower(), bldg["display_name"].lower()])
        aliases = " ".join(dict.fromkeys(aliases_list))

        metadata = {
            "source_file": "technologies.json",
            "enum_type": bldg["enum_type"],
            "building_tier": bldg["tier"],
            "required_tier": bldg["required_tier"],
            "max_health": bldg["max_health"],
            "cost": cost,
            "build_time": bldg["build_time"],
            "upgrade_target": bldg.get("upgrade_target"),
            "population_bonus": bldg["population_bonus"],
            "max_worker_slots": bldg["max_worker_slots"],
            "max_production_queue": bldg["max_production_queue"],
            "requires_worker_to_train": bldg["requires_worker_to_train"],
            "trainable_units": bldg.get("trainable_units", []),
            "vision_range": bldg["vision_range"],
            "unconstructed_vision_range": bldg["unconstructed_vision_range"],
            "asset_path": bldg["asset_path"],
            "prefab_guid": bldg["prefab_guid"],
        }

        chunks.append(
            {
                "doc_id": f"building_{bldg_id}",
                "category": "buildings",
                "entity_name": name,
                "tier": tier,
                "aliases": aliases,
                "content": content,
                "metadata": metadata,
            }
        )

    for up in tech_data.get("upgrade_paths", []):
        to_bldg = up["to_building"]
        from_bldg = up["from_building"]
        cost = up["cost"]
        effects = "; ".join(up.get("effects", []))
        short_slug = to_bldg.lower()
        doc_id = f"tech_upgrade_{short_slug}"

        content = (
            f"Technology Upgrade: {from_bldg} -> {to_bldg} ({to_bldg} Upgrade). "
            f"Upgrade Cost: {_format_cost(cost)}. "
            f"BuildTime: {up['build_time']}s (nominal with 4 builders). "
            f"RequiredTier: {up['required_tier']}, UnlocksTier: {up['unlocks_tier']}. "
            f"Effects: {effects}. {up.get('notes', '')}"
        ).strip()

        aliases = (
            f"{from_bldg.lower()} {to_bldg.lower()} upgrade cost "
            f"tc t2 town center tier 2 barracks t2"
            if "TownCenter" in to_bldg
            else f"{from_bldg.lower()} {to_bldg.lower()} upgrade cost barracks t2 tier 2"
        )

        chunks.append(
            {
                "doc_id": doc_id,
                "category": "technologies",
                "entity_name": f"{to_bldg} Upgrade",
                "tier": int(up["unlocks_tier"]),
                "aliases": aliases,
                "content": content,
                "metadata": {
                    "source_file": "technologies.json",
                    "from_building": from_bldg,
                    "to_building": to_bldg,
                    "required_tier": up["required_tier"],
                    "unlocks_tier": up["unlocks_tier"],
                    "cost": cost,
                    "build_time": up["build_time"],
                    "effects": up.get("effects", []),
                },
            }
        )

    tier_unlocks = tech_data.get("tier_unlocks", {})
    t1 = tier_unlocks.get("tier_1", {})
    t2 = tier_unlocks.get("tier_2", {})
    unlock_content = (
        "Tech Tier Unlocks & Progression: "
        f"Tier 1 Buildings: {', '.join(t1.get('buildings', []))}; "
        f"Tier 1 Units: {', '.join(t1.get('units', []))}. "
        f"Tier 2 Requirement: {t2.get('required_upgrade', '')}. "
        f"Tier 2 Buildings: {', '.join(t2.get('buildings', []))}; "
        f"Tier 2 Units: {', '.join(t2.get('units', []))}."
    )
    chunks.append(
        {
            "doc_id": "tech_tier_unlocks",
            "category": "technologies",
            "entity_name": "Tech Tier Unlocks",
            "tier": 2,
            "aliases": "tech tree tier 1 tier 2 unlocks t2 progression upgrade",
            "content": unlock_content,
            "metadata": {
                "source_file": "technologies.json",
                "tier_unlocks": tier_unlocks,
            },
        }
    )

    for node in tech_data.get("resource_nodes", []):
        total_str = "Infinite" if node.get("infinite") else str(node.get("total_resources"))
        content = (
            f"Resource Node: {node['name']} (Resource: {node['resource_type']}, "
            f"Enum: {node['resource_type_enum']}). "
            f"MaxWorkerSlots: {node['max_worker_slots']}, "
            f"GatherRatePerWorker: {node['gather_rate_per_worker']}/s, "
            f"TotalResources: {total_str}, Infinite: {node['infinite']}, "
            f"RequiresDropoff: {node['requires_dropoff']}. {node.get('notes', '')}"
        ).strip()
        chunks.append(
            {
                "doc_id": f"econ_node_{node['id']}",
                "category": "economy",
                "entity_name": node["name"],
                "tier": 1,
                "aliases": f"{node['name'].lower()} {node['resource_type'].lower()} gather resource node",
                "content": content,
                "metadata": {
                    "source_file": "technologies.json",
                    **node,
                },
            }
        )

    se = tech_data.get("starting_economy", {})
    se_content = (
        f"Starting Economy: Wood {se.get('wood', 0)}, Iron {se.get('iron', 0)}, "
        f"Food {se.get('food', 0)}, Gold {se.get('gold', 0)}. "
        f"Population: {se.get('current_population', 0)}/{se.get('max_population', 5)}, "
        f"TechTier: {se.get('tech_tier', 1)}. "
        f"Starting Buildings: {', '.join(se.get('starting_buildings', []))}. "
        f"Starting Workers: {se.get('starting_workers', 0)}. {se.get('notes', '')}"
    ).strip()
    chunks.append(
        {
            "doc_id": "econ_starting_economy",
            "category": "economy",
            "entity_name": "Starting Economy",
            "tier": 1,
            "aliases": "starting economy resources population workers initial setup",
            "content": se_content,
            "metadata": {
                "source_file": "technologies.json",
                "starting_economy": se,
            },
        }
    )

    return chunks


def _build_rules_chunks(rules_text: str) -> list[dict[str, Any]]:
    chunks: list[dict[str, Any]] = []
    lines = rules_text.replace("\r\n", "\n").splitlines()
    current_heading: str | None = None
    current_lines: list[str] = []

    def _flush() -> None:
        if current_heading is None:
            return
        slug = _slugify(current_heading)
        tier = 2 if slug in _RULES_TIER2_SLUGS else 1
        body = "\n".join(current_lines).strip()
        content = f"{current_heading}\n{body}" if body else current_heading
        chunks.append(
            {
                "doc_id": f"rule_{slug}",
                "category": "rules",
                "entity_name": current_heading,
                "tier": tier,
                "aliases": f"rules mechanics {current_heading.lower()}",
                "content": content,
                "metadata": {
                    "source_file": "rules.md",
                    "section": current_heading,
                    "slug": slug,
                },
            }
        )

    for line in lines:
        if line.startswith("## "):
            _flush()
            current_heading = line[3:].strip()
            current_lines = []
        elif current_heading is not None:
            current_lines.append(line)

    _flush()
    return chunks


def load_chunks(knowledge_dir: Path | str | None = None) -> list[dict[str, Any]]:
    """Load and deterministically chunk all knowledge base sources."""
    k_dir = Path(knowledge_dir) if knowledge_dir is not None else DEFAULT_KNOWLEDGE_DIR

    units_data = json.loads((k_dir / "units.json").read_text(encoding="utf-8"))
    tech_data = json.loads((k_dir / "technologies.json").read_text(encoding="utf-8"))
    rules_text = (k_dir / "rules.md").read_text(encoding="utf-8")

    chunks: list[dict[str, Any]] = []
    chunks.extend(_build_unit_chunks(units_data))
    chunks.extend(_build_technology_chunks(tech_data))
    chunks.extend(_build_rules_chunks(rules_text))

    chunks.sort(key=lambda item: item["doc_id"])
    return chunks


def build_index(
    knowledge_dir: Path | str | None = None,
    index_dir: Path | str | None = None,
) -> dict[str, Any]:
    """Build deterministic SQLite FTS5 store, chunks.json, and manifest.json."""
    k_dir = Path(knowledge_dir) if knowledge_dir is not None else DEFAULT_KNOWLEDGE_DIR
    idx_dir = Path(index_dir) if index_dir is not None else DEFAULT_INDEX_DIR
    idx_dir.mkdir(parents=True, exist_ok=True)

    chunks = load_chunks(k_dir)
    chunks_json_text = json.dumps(chunks, indent=2, sort_keys=True, ensure_ascii=False) + "\n"
    chunks_sha256 = _sha256_bytes(chunks_json_text.encode("utf-8"))
    sources_sha256 = _compute_sources_sha256(k_dir)

    chunks_path = idx_dir / "chunks.json"
    chunks_tmp = idx_dir / "chunks.json.tmp"
    chunks_tmp.write_text(chunks_json_text, encoding="utf-8", newline="\n")
    os.replace(chunks_tmp, chunks_path)

    db_path = idx_dir / "knowledge.db"
    db_tmp = idx_dir / "knowledge.db.tmp"
    for candidate in (db_tmp, db_path):
        if candidate.exists():
            candidate.unlink()

    conn = sqlite3.connect(str(db_tmp))
    try:
        conn.execute("PRAGMA journal_mode=DELETE;")
        conn.execute("PRAGMA synchronous=OFF;")
        conn.execute("PRAGMA page_size=4096;")

        conn.execute(
            """
            CREATE TABLE chunks (
                id INTEGER PRIMARY KEY,
                doc_id TEXT UNIQUE NOT NULL,
                category TEXT NOT NULL,
                entity_name TEXT NOT NULL,
                tier INTEGER NOT NULL,
                aliases TEXT NOT NULL,
                content TEXT NOT NULL,
                metadata_json TEXT NOT NULL
            )
            """
        )
        conn.execute(
            """
            CREATE VIRTUAL TABLE chunks_fts USING fts5(
                doc_id UNINDEXED,
                category,
                entity_name,
                aliases,
                content,
                tokenize='porter unicode61'
            )
            """
        )
        conn.execute(
            """
            CREATE TABLE meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            )
            """
        )

        for idx, chunk in enumerate(chunks, start=1):
            metadata_json = json.dumps(chunk["metadata"], sort_keys=True, ensure_ascii=False)
            conn.execute(
                """
                INSERT INTO chunks (
                    id, doc_id, category, entity_name, tier, aliases, content, metadata_json
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    idx,
                    chunk["doc_id"],
                    chunk["category"],
                    chunk["entity_name"],
                    int(chunk["tier"]),
                    chunk["aliases"],
                    chunk["content"],
                    metadata_json,
                ),
            )
            conn.execute(
                """
                INSERT INTO chunks_fts (doc_id, category, entity_name, aliases, content)
                VALUES (?, ?, ?, ?, ?)
                """,
                (
                    chunk["doc_id"],
                    chunk["category"],
                    chunk["entity_name"],
                    chunk["aliases"],
                    chunk["content"],
                ),
            )

        meta_rows = sorted(
            [
                ("chunk_count", str(len(chunks))),
                ("chunks_sha256", chunks_sha256),
                ("schema_version", SCHEMA_VERSION),
                ("sources_sha256", sources_sha256),
            ],
            key=lambda row: row[0],
        )
        conn.executemany("INSERT INTO meta (key, value) VALUES (?, ?)", meta_rows)

        conn.commit()
        conn.execute("VACUUM")
    finally:
        conn.close()

    os.replace(db_tmp, db_path)
    db_sha256 = _sha256_file(db_path)

    manifest = {
        "chunk_count": len(chunks),
        "chunks_sha256": chunks_sha256,
        "db_sha256": db_sha256,
        "schema_version": SCHEMA_VERSION,
        "sources_sha256": sources_sha256,
    }
    manifest_text = json.dumps(manifest, indent=2, sort_keys=True, ensure_ascii=False) + "\n"
    manifest_path = idx_dir / "manifest.json"
    manifest_tmp = idx_dir / "manifest.json.tmp"
    manifest_tmp.write_text(manifest_text, encoding="utf-8", newline="\n")
    os.replace(manifest_tmp, manifest_path)
    manifest_sha256 = _sha256_file(manifest_path)

    return {
        "chunk_count": len(chunks),
        "chunks_sha256": chunks_sha256,
        "db_sha256": db_sha256,
        "manifest_sha256": manifest_sha256,
        "index_dir": str(idx_dir),
    }


if __name__ == "__main__":
    summary = build_index()
    print(json.dumps(summary, indent=2, sort_keys=True))
