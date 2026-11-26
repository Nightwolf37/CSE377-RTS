"""Offline deterministic RAG knowledge base and retriever test suite."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))

from ai.rag.build_index import DEFAULT_KNOWLEDGE_DIR, build_index  # noqa: E402
from ai.rag.retriever import search_knowledge  # noqa: E402


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


class RagKnowledgeBaseTestCase(unittest.TestCase):
    """Behavior and determinism tests for Phase 1 RAG stack."""

    @classmethod
    def setUpClass(cls) -> None:
        cls._temp_dir = tempfile.TemporaryDirectory()
        cls.index_dir = Path(cls._temp_dir.name) / "rag_index"
        cls.build_summary = build_index(
            knowledge_dir=DEFAULT_KNOWLEDGE_DIR,
            index_dir=cls.index_dir,
        )

    @classmethod
    def tearDownClass(cls) -> None:
        cls._temp_dir.cleanup()

    def test_index_determinism_across_rebuilds(self) -> None:
        with tempfile.TemporaryDirectory() as dir_a, tempfile.TemporaryDirectory() as dir_b:
            path_a = Path(dir_a)
            path_b = Path(dir_b)

            # Seed stale/dirty artifacts in path_b before building to verify clean overwrite.
            (path_b / "knowledge.db").write_bytes(b"stale-corrupt-db-bytes")
            (path_b / "chunks.json").write_text("stale", encoding="utf-8")
            (path_b / "manifest.json").write_text("stale", encoding="utf-8")

            summary_a = build_index(DEFAULT_KNOWLEDGE_DIR, path_a)
            summary_b = build_index(DEFAULT_KNOWLEDGE_DIR, path_b)

            self.assertEqual(summary_a["chunk_count"], summary_b["chunk_count"])
            self.assertEqual(summary_a["chunks_sha256"], summary_b["chunks_sha256"])
            self.assertEqual(summary_a["db_sha256"], summary_b["db_sha256"])
            self.assertEqual(summary_a["manifest_sha256"], summary_b["manifest_sha256"])

            for artifact in ("knowledge.db", "chunks.json", "manifest.json"):
                self.assertEqual(
                    _sha256(path_a / artifact),
                    _sha256(path_b / artifact),
                    msg=f"Byte-level mismatch for {artifact}",
                )

    def test_return_schema_and_types(self) -> None:
        results = search_knowledge("Trebuchet siege cost", top_k=5, index_dir=self.index_dir)
        self.assertGreater(len(results), 0)
        expected_keys = {
            "doc_id",
            "category",
            "entity_name",
            "tier",
            "content",
            "metadata",
            "score",
        }
        prev_score = 1.1
        for item in results:
            self.assertEqual(set(item.keys()), expected_keys)
            self.assertIsInstance(item["doc_id"], str)
            self.assertIsInstance(item["category"], str)
            self.assertIsInstance(item["entity_name"], str)
            self.assertIsInstance(item["tier"], int)
            self.assertIsInstance(item["content"], str)
            self.assertIsInstance(item["metadata"], dict)
            self.assertIsInstance(item["score"], float)
            self.assertGreater(item["score"], 0.0)
            self.assertLessEqual(item["score"], 1.0)
            self.assertLessEqual(item["score"], prev_score)
            prev_score = item["score"]

    def test_recall_counter_queries(self) -> None:
        for cat in (None, "units"):
            results = search_knowledge(
                "what counters cavalry?",
                category=cat,
                top_k=3,
                index_dir=self.index_dir,
            )
            names = [r["entity_name"] for r in results]
            self.assertIn("Spearman", names, msg=f"Spearman missing in top-3 for category={cat}")
            spearman = next(r for r in results if r["entity_name"] == "Spearman")
            self.assertIn("3.0", spearman["content"])
            self.assertIn("Cavalry", spearman["content"])
            self.assertEqual(
                spearman["metadata"]["counter_modifiers"][0]["damage_multiplier"],
                3.0,
            )

    def test_recall_tc_t2_upgrade_cost(self) -> None:
        queries = ("TC T2 upgrade cost", "Town Center tier 2 cost")
        for query in queries:
            for cat in (None, "technologies", "buildings"):
                results = search_knowledge(
                    query,
                    category=cat,
                    top_k=3,
                    index_dir=self.index_dir,
                )
                entities = [r["entity_name"] for r in results]
                self.assertTrue(
                    any(name in ("TownCenter_T2", "TownCenter_T2 Upgrade") for name in entities),
                    msg=f"TownCenter_T2 missing for query={query!r}, category={cat!r}: {entities}",
                )
                tc_t2 = next(
                    r for r in results if r["entity_name"] in ("TownCenter_T2", "TownCenter_T2 Upgrade")
                )
                self.assertEqual(
                    tc_t2["metadata"]["cost"],
                    {"wood": 400, "iron": 200, "food": 0, "gold": 150},
                )

    def test_recall_siege_units_and_trebuchet_cost(self) -> None:
        for cat in (None, "units"):
            results = search_knowledge(
                "siege units",
                category=cat,
                top_k=3,
                index_dir=self.index_dir,
            )
            names = [r["entity_name"] for r in results]
            self.assertIn("Catapult", names, msg=f"Catapult missing for category={cat}")
            self.assertIn("Trebuchet", names, msg=f"Trebuchet missing for category={cat}")

        treb_results = search_knowledge(
            "trebuchet cost",
            category="units",
            top_k=3,
            index_dir=self.index_dir,
        )
        self.assertGreater(len(treb_results), 0)
        top = treb_results[0]
        self.assertEqual(top["entity_name"], "Trebuchet")
        self.assertEqual(
            top["metadata"]["cost"],
            {"wood": 0, "iron": 100, "food": 150, "gold": 100},
        )
        self.assertEqual(top["metadata"]["worker_cost"], 4)
        self.assertEqual(top["metadata"]["population_cost"], 4)
        self.assertEqual(top["metadata"]["stats"]["building_damage_multiplier"], 2.0)

    def test_recall_worker_conscription(self) -> None:
        for query in ("worker conscription", "military unit despawns worker"):
            results = search_knowledge(query, top_k=3, index_dir=self.index_dir)
            doc_ids = [r["doc_id"] for r in results]
            self.assertIn(
                "rule_worker_conscription_military_training",
                doc_ids,
                msg=f"Worker conscription rule missing for query={query!r}: {doc_ids}",
            )
            rule = next(
                r for r in results if r["doc_id"] == "rule_worker_conscription_military_training"
            )
            self.assertIn("WorkerCost", rule["content"])
            self.assertIn("refund", rule["content"].lower())

    def test_category_filtering_and_edge_cases(self) -> None:
        unit_results = search_knowledge("cavalry", category="units", top_k=5, index_dir=self.index_dir)
        self.assertGreater(len(unit_results), 0)
        self.assertTrue(all(r["category"] == "units" for r in unit_results))

        self.assertEqual(
            search_knowledge("cavalry", category="unknown_category", top_k=5, index_dir=self.index_dir),
            [],
        )
        for empty_q in ("", "   ", "???---***"):
            self.assertEqual(
                search_knowledge(empty_q, top_k=5, index_dir=self.index_dir),
                [],
            )

        self.assertEqual(
            search_knowledge("trebuchet", top_k=0, index_dir=self.index_dir),
            [],
        )
        self.assertLessEqual(
            len(search_knowledge("trebuchet", top_k=1, index_dir=self.index_dir)),
            1,
        )

        # FTS5 special characters must not raise OperationalError.
        special_results = search_knowledge(
            "Trebuchet (Iron=100)? AND OR *",
            top_k=3,
            index_dir=self.index_dir,
        )
        self.assertGreater(len(special_results), 0)
        self.assertEqual(special_results[0]["entity_name"], "Trebuchet")

        with tempfile.TemporaryDirectory() as missing_dir:
            with self.assertRaises(FileNotFoundError):
                search_knowledge("trebuchet", index_dir=Path(missing_dir) / "missing")

        # Paths containing spaces and URI-reserved characters (#) must still open read-only.
        with tempfile.TemporaryDirectory() as base_dir:
            special_dir = Path(base_dir) / "rag index #1"
            build_index(DEFAULT_KNOWLEDGE_DIR, special_dir)
            uri_results = search_knowledge("Trebuchet", top_k=1, index_dir=special_dir)
            self.assertEqual(len(uri_results), 1)
            self.assertEqual(uri_results[0]["entity_name"], "Trebuchet")

    def test_recall_core_economy_upgrades_and_rules(self) -> None:
        barracks_t2 = search_knowledge(
            "Barracks T2 upgrade cost",
            top_k=3,
            index_dir=self.index_dir,
        )
        self.assertGreater(len(barracks_t2), 0)
        self.assertEqual(barracks_t2[0]["doc_id"], "tech_upgrade_barracks_t2")
        self.assertEqual(
            barracks_t2[0]["metadata"]["cost"],
            {"wood": 100, "iron": 100, "food": 0, "gold": 50},
        )

        # Ensure TownCenter_T2 Upgrade aliases do not falsely include barracks tokens.
        chunks = json.loads((self.index_dir / "chunks.json").read_text(encoding="utf-8"))
        tc_upgrade = next(c for c in chunks if c["doc_id"] == "tech_upgrade_towncenter_t2")
        self.assertNotIn("barracks", tc_upgrade["aliases"].lower())

        core_checks = [
            ("House population bonus", "building_house"),
            ("Farm worker slots", "econ_node_farm"),
            ("how do I win the game?", "rule_victory_defeat_conditions"),
            ("Fog of War vision range", "rule_fog_of_war_vision_ranges"),
        ]
        for query, expected_doc_id in core_checks:
            results = search_knowledge(query, top_k=3, index_dir=self.index_dir)
            doc_ids = [r["doc_id"] for r in results]
            self.assertIn(
                expected_doc_id,
                doc_ids,
                msg=f"{expected_doc_id} missing from top-3 for query={query!r}: {doc_ids}",
            )

    def test_ground_truth_knowledge_files(self) -> None:
        units = json.loads((DEFAULT_KNOWLEDGE_DIR / "units.json").read_text(encoding="utf-8"))["units"]
        tech = json.loads((DEFAULT_KNOWLEDGE_DIR / "technologies.json").read_text(encoding="utf-8"))

        self.assertEqual(len(units), 7)
        units_by_name = {u["name"]: u for u in units}
        self.assertEqual(
            units_by_name["Trebuchet"]["cost"],
            {"wood": 0, "iron": 100, "food": 150, "gold": 100},
        )
        self.assertEqual(units_by_name["Trebuchet"]["worker_cost"], 4)
        self.assertEqual(units_by_name["Catapult"]["stats"]["splash_radius"], 3.2)
        self.assertTrue(all(u["required_tier"] == 1 for u in units))

        buildings_by_name = {b["name"]: b for b in tech["buildings"]}
        self.assertEqual(len(buildings_by_name), 8)
        self.assertEqual(buildings_by_name["Barracks_T2"]["required_tier"], 2)
        self.assertEqual(buildings_by_name["Stables"]["required_tier"], 2)
        self.assertEqual(buildings_by_name["Engineer"]["required_tier"], 2)
        self.assertEqual(
            buildings_by_name["TownCenter_T2"]["cost"],
            {"wood": 400, "iron": 200, "food": 0, "gold": 150},
        )
        self.assertEqual(tech["starting_economy"]["starting_workers"], 0)
        self.assertEqual(tech["starting_economy"]["max_population"], 5)


if __name__ == "__main__":
    unittest.main()
