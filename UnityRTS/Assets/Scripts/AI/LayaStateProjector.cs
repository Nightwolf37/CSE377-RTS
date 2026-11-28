using System;
using System.Collections.Generic;
using UnityEngine;

namespace RTS.AI
{
    public enum LayaValidationStatus
    {
        Pass,
        Revalidated,
        RejectedStale,
        RejectedIllegal
    }

    [Serializable]
    public sealed class LayaStateDto
    {
        public long stateVersion;
        public float matchTime;
        public int wood;
        public int iron;
        public int food;
        public int gold;
        public int currentPopulation;
        public int maxPopulation;
        public int freePop;
        public int techTier;
        public int tcTier;
        public int workerCount;
        public int idleWorkers;
        public int friendlyMilitaryCount;
        public float friendlyPower;
        public int enemyMilitaryCount;
        public int enemyVillagersVisible;
        public int enemyBuildingsVisible;
        public float enemyPower;
        public float armyRatio;
        public bool enemyNearBase;
        public bool enemyHasCavalry;
        public bool enemyHasArchers;
        public bool enemyHasInfantry;
        public bool enemyHasSiege;
        public bool hasTcReady;
        public bool canUpgradeTc;
        public bool hasBarracks;
        public bool hasBarracksReady;
        public bool hasBarracksT2;
        public bool hasBarracksT2Ready;
        public bool canUpgradeBarracks;
        public bool hasStables;
        public bool hasStablesReady;
        public bool hasEngineer;
        public bool hasEngineerReady;
        public int farmCount;
        public int availableFarmSlots;
        public bool hasUnfinishedBuilding;
        public bool woodDiscovered;
        public bool ironDiscovered;
        public bool goldDiscovered;
        public string lowestResource;
        public bool needsHouse;
        public bool needsFarm;
        public List<string> recentEvents = new List<string>();
        public string phase;
    }

    [Serializable]
    public sealed class LayaLegalMaskDto
    {
        public List<string> production = new List<string>();
        public List<string> workers = new List<string>();
        public List<string> army = new List<string>();
    }

    [Serializable]
    public sealed class LayaThreeHeadChoice
    {
        public string production;
        public string workers;
        public string army;
        public string reason;
    }

    /// <summary>
    /// Authoritative Unity-side projection from Fog-of-War-safe <see cref="AiSafeSnapshot"/>
    /// to Laya's compact semantic state, rule-based game phase, 3-head hard/soft legal action masks,
    /// staleness validation (PASS / REVALIDATED / REJECTED_STALE / REJECTED_ILLEGAL), and
    /// deterministic offline fallback. Mirrors `ai/laya/rts_state.py` 1:1.
    /// </summary>
    public static class LayaStateProjector
    {
        private static readonly Dictionary<string, float> UnitPower = new Dictionary<string, float>
        {
            { "Worker", 0.25f },
            { "Swordsman", 1.0f },
            { "Archer", 1.0f },
            { "Spearman", 1.2f },
            { "Cavalry", 2.0f },
            { "Catapult", 2.5f },
            { "Trebuchet", 3.0f }
        };

        public static LayaStateDto Project(AiSafeSnapshot snap, LayaStateDto prev = null)
        {
            var s = new LayaStateDto();
            if (snap == null)
            {
                s.maxPopulation = 5;
                s.freePop = 5;
                s.techTier = 1;
                s.tcTier = 1;
                s.armyRatio = 1f;
                s.lowestResource = "Wood";
                s.phase = "EARLY_ECONOMY";
                return s;
            }

            s.stateVersion = snap.SnapshotSequence;
            s.matchTime = snap.MatchTime;
            s.wood = snap.Wood;
            s.iron = snap.Iron;
            s.food = snap.Food;
            s.gold = snap.Gold;
            s.currentPopulation = snap.CurrentPopulation;
            s.maxPopulation = Mathf.Max(1, snap.MaxPopulation);
            s.freePop = Mathf.Max(0, s.maxPopulation - s.currentPopulation);
            s.techTier = Mathf.Max(1, snap.TechTier);
            s.tcTier = 1;

            if (snap.FriendlyUnits != null)
            {
                for (int i = 0; i < snap.FriendlyUnits.Count; i++)
                {
                    var u = snap.FriendlyUnits[i];
                    if (u.Type == "Worker")
                    {
                        s.workerCount++;
                        if (string.Equals(u.State, "Idle", StringComparison.OrdinalIgnoreCase))
                            s.idleWorkers++;
                    }
                    else if (UnitPower.TryGetValue(u.Type ?? "", out float p))
                    {
                        s.friendlyMilitaryCount++;
                        s.friendlyPower += p;
                    }
                }
            }
            if (s.workerCount > 0)
            {
                s.idleWorkers = Mathf.Min(s.workerCount, Mathf.Max(s.idleWorkers, snap.IdleWorkerCount));
            }

            bool hasTcPos = false;
            Vector3 tcPos = Vector3.zero;
            if (snap.FriendlyBuildings != null)
            {
                for (int i = 0; i < snap.FriendlyBuildings.Count; i++)
                {
                    var b = snap.FriendlyBuildings[i];
                    if (!b.IsConstructed || b.IsUpgrading) s.hasUnfinishedBuilding = true;

                    switch (b.Type)
                    {
                        case "TownCenter":
                            hasTcPos = true;
                            tcPos = b.Position;
                            s.tcTier = Mathf.Max(s.tcTier, b.Tier);
                            if (b.IsConstructed && !b.IsUpgrading)
                            {
                                s.hasTcReady = true;
                                if (b.Tier < 2) s.canUpgradeTc = true;
                            }
                            break;
                        case "Barracks":
                            s.hasBarracks = true;
                            if (b.Tier >= 2) s.hasBarracksT2 = true;
                            if (b.IsConstructed && !b.IsUpgrading)
                            {
                                s.hasBarracksReady = true;
                                if (b.Tier >= 2) s.hasBarracksT2Ready = true;
                                else if (s.techTier >= 2) s.canUpgradeBarracks = true;
                            }
                            break;
                        case "Stables":
                            s.hasStables = true;
                            if (b.IsConstructed && !b.IsUpgrading) s.hasStablesReady = true;
                            break;
                        case "Engineer":
                            s.hasEngineer = true;
                            if (b.IsConstructed && !b.IsUpgrading) s.hasEngineerReady = true;
                            break;
                        case "Farm":
                            s.farmCount++;
                            if (b.IsConstructed)
                            {
                                int maxSlots = b.MaxWorkerSlots > 0 ? b.MaxWorkerSlots : 4;
                                s.availableFarmSlots += Mathf.Max(0, maxSlots - b.OccupiedWorkerSlots);
                            }
                            break;
                    }
                }
            }

            if (snap.VisibleEnemyUnits != null)
            {
                for (int i = 0; i < snap.VisibleEnemyUnits.Count; i++)
                {
                    var eu = snap.VisibleEnemyUnits[i];
                    if (eu.Type == "Worker")
                    {
                        s.enemyVillagersVisible++;
                        s.enemyPower += 0.25f;
                    }
                    else if (UnitPower.TryGetValue(eu.Type ?? "", out float ep))
                    {
                        s.enemyMilitaryCount++;
                        s.enemyPower += ep;
                        if (eu.Type == "Cavalry") s.enemyHasCavalry = true;
                        else if (eu.Type == "Archer") s.enemyHasArchers = true;
                        else if (eu.Type == "Swordsman" || eu.Type == "Spearman") s.enemyHasInfantry = true;
                        else if (eu.Type == "Catapult" || eu.Type == "Trebuchet") s.enemyHasSiege = true;
                    }

                    if (hasTcPos && Dist2D(tcPos, eu.Position) <= 40f)
                    {
                        s.enemyNearBase = true;
                    }
                }
            }

            s.enemyBuildingsVisible = snap.VisibleEnemyBuildings != null ? snap.VisibleEnemyBuildings.Count : 0;

            if (snap.DiscoveredResources != null)
            {
                for (int i = 0; i < snap.DiscoveredResources.Count; i++)
                {
                    var r = snap.DiscoveredResources[i];
                    if (r.Remaining <= 0) continue;
                    if (r.ResourceType == "Wood") s.woodDiscovered = true;
                    else if (r.ResourceType == "Iron") s.ironDiscovered = true;
                    else if (r.ResourceType == "Gold") s.goldDiscovered = true;
                }
            }

            s.armyRatio = s.enemyPower <= 0f
                ? (s.friendlyPower > 0f ? 2.0f : 1.0f)
                : Mathf.Min(4.0f, s.friendlyPower / Mathf.Max(0.25f, s.enemyPower));

            if (prev != null)
            {
                if (prev.enemyMilitaryCount >= 2 && s.enemyMilitaryCount == 0)
                    s.recentEvents.Add("enemy_army_destroyed");
                if (!prev.goldDiscovered && s.goldDiscovered)
                    s.recentEvents.Add("gold_discovered");
                if (prev.techTier < s.techTier)
                    s.recentEvents.Add("tc_upgraded");
            }
            if (s.enemyNearBase && s.enemyMilitaryCount > 0)
            {
                s.recentEvents.Add("under_attack");
            }

            s.lowestResource = ComputeLowestResource(s.wood, s.iron, s.food, s.gold, s.goldDiscovered);
            s.needsHouse = s.freePop <= 2;
            s.needsFarm = s.food < 150 && s.availableFarmSlots == 0;
            s.phase = ClassifyPhase(s);
            return s;
        }

        public static string ClassifyPhase(LayaStateDto s)
        {
            if (s.recentEvents.Contains("enemy_army_destroyed") && s.enemyMilitaryCount == 0)
                return "ENEMY_ARMY_DESTROYED";
            if (s.enemyMilitaryCount > 0 && (s.armyRatio < 1.15f || s.enemyNearBase || s.recentEvents.Contains("under_attack")))
                return "UNDER_ATTACK";
            if (s.enemyMilitaryCount == 0 && s.enemyBuildingsVisible > 0 && s.friendlyMilitaryCount >= 2)
                return "ENEMY_ARMY_DESTROYED";
            if ((s.enemyPower > 0f || s.enemyBuildingsVisible > 0 || s.enemyVillagersVisible > 0)
                && s.armyRatio >= 1.25f && s.friendlyMilitaryCount >= 2)
                return "ARMY_ADVANTAGE";
            if (s.workerCount < 6 && s.friendlyMilitaryCount < 2 && s.enemyMilitaryCount == 0 && s.enemyBuildingsVisible == 0)
                return "EARLY_ECONOMY";
            return "EXPAND";
        }

        public static LayaLegalMaskDto BuildHardLegalMask(LayaStateDto s)
        {
            var mask = new LayaLegalMaskDto();

            // Production head
            if (s.hasTcReady && s.food >= 50 && s.freePop >= 1)
                mask.production.Add("TRAIN_WORKER");
            if (s.hasBarracksReady && s.iron >= 20 && s.food >= 60 && s.workerCount >= 1)
                mask.production.Add("TRAIN_SWORDSMAN");
            if (s.hasBarracksReady && s.iron >= 30 && s.food >= 50 && s.workerCount >= 1)
                mask.production.Add("TRAIN_ARCHER");
            if (s.techTier >= 2 && s.hasBarracksT2Ready && s.iron >= 40 && s.food >= 60 && s.workerCount >= 1)
                mask.production.Add("TRAIN_SPEARMAN");
            if (s.techTier >= 2 && s.hasStablesReady && s.iron >= 40 && s.food >= 80 && s.gold >= 20 && s.workerCount >= 1)
                mask.production.Add("TRAIN_CAVALRY");
            if (s.techTier >= 2 && s.hasEngineerReady && s.iron >= 100 && s.food >= 100 && s.gold >= 50 && s.workerCount >= 2)
                mask.production.Add("TRAIN_CATAPULT");
            if (s.techTier >= 2 && s.hasEngineerReady && s.iron >= 100 && s.food >= 150 && s.gold >= 100 && s.workerCount >= 4)
                mask.production.Add("TRAIN_TREBUCHET");

            if (s.wood >= 50 && s.iron >= 20) mask.production.Add("BUILD_HOUSE");
            if (s.wood >= 100 && s.iron >= 50) mask.production.Add("BUILD_FARM");
            if (s.wood >= 200 && s.iron >= 100) mask.production.Add("BUILD_BARRACKS");
            if (s.techTier >= 2 && s.wood >= 250 && s.iron >= 150 && s.gold >= 50) mask.production.Add("BUILD_STABLES");
            if (s.techTier >= 2 && s.wood >= 300 && s.iron >= 200 && s.gold >= 100) mask.production.Add("BUILD_ENGINEER");

            if (s.canUpgradeTc && s.wood >= 400 && s.iron >= 200 && s.gold >= 150)
                mask.production.Add("UPGRADE_TC_T2");
            if (s.techTier >= 2 && s.canUpgradeBarracks && s.wood >= 100 && s.iron >= 100 && s.gold >= 50)
                mask.production.Add("UPGRADE_BARRACKS_T2");
            mask.production.Add("NONE");

            // Workers head
            if (s.workerCount > 0)
            {
                if (s.woodDiscovered) mask.workers.Add("GATHER_WOOD");
                if (s.ironDiscovered) mask.workers.Add("GATHER_IRON");
                if (s.goldDiscovered) mask.workers.Add("GATHER_GOLD");
                if (s.availableFarmSlots > 0) mask.workers.Add("GATHER_FOOD_FARM");
                if (s.hasUnfinishedBuilding) mask.workers.Add("BUILD");
                if (s.enemyMilitaryCount > 0 && s.enemyNearBase) mask.workers.Add("FLEE_TO_BASE");
            }
            if (mask.workers.Count == 0)
                mask.workers.Add(s.enemyMilitaryCount > 0 ? "FLEE_TO_BASE" : "GATHER_WOOD");

            // Army head
            if (s.friendlyMilitaryCount > 0)
            {
                if (s.enemyMilitaryCount > 0)
                {
                    mask.army.Add("ATTACK_ARMY");
                    mask.army.Add("DEFEND_BASE");
                    mask.army.Add("RETREAT");
                }
                if (s.enemyVillagersVisible > 0) mask.army.Add("RAID_ECONOMY");
                if (s.enemyBuildingsVisible > 0) mask.army.Add("ATTACK_BUILDINGS");
                mask.army.Add("SCOUT");
            }
            else if (s.workerCount > 0 && s.enemyMilitaryCount == 0 && s.enemyBuildingsVisible == 0)
            {
                mask.army.Add("SCOUT");
            }
            mask.army.Add("HOLD");

            return mask;
        }

        public static LayaLegalMaskDto BuildSoftLegalMask(LayaStateDto s, LayaLegalMaskDto hard = null)
        {
            hard = hard ?? BuildHardLegalMask(s);
            var soft = new LayaLegalMaskDto
            {
                production = new List<string>(hard.production),
                workers = new List<string>(hard.workers),
                army = new List<string>(hard.army)
            };

            if (s.freePop > 2 && soft.production.Count > 1) soft.production.Remove("BUILD_HOUSE");
            if (s.availableFarmSlots >= 3 && s.food >= 180 && soft.production.Count > 1) soft.production.Remove("BUILD_FARM");
            if (s.hasBarracks && soft.production.Count > 1) soft.production.Remove("BUILD_BARRACKS");
            if (s.hasStables && soft.production.Count > 1) soft.production.Remove("BUILD_STABLES");
            if (s.hasEngineer && soft.production.Count > 1) soft.production.Remove("BUILD_ENGINEER");

            if (s.phase == "UNDER_ATTACK")
            {
                if (s.armyRatio < 0.8f && soft.production.Count > 1) soft.production.Remove("UPGRADE_TC_T2");
                if (soft.army.Count > 1) soft.army.Remove("SCOUT");
            }
            else if (s.phase == "EARLY_ECONOMY")
            {
                if (soft.army.Count > 1) soft.army.Remove("RETREAT");
                if (soft.army.Count > 1) soft.army.Remove("DEFEND_BASE");
            }
            else if (s.phase == "ARMY_ADVANTAGE" || s.phase == "ENEMY_ARMY_DESTROYED")
            {
                if (soft.army.Count > 1) soft.army.Remove("RETREAT");
            }

            return soft;
        }

        /// <summary>
        /// Stage 4 validation from the Laya Unity architecture: re-checks legality against fresh state.
        /// </summary>
        public static LayaValidationStatus ValidateDecision(
            LayaThreeHeadChoice choice,
            long responseStateVersion,
            LayaStateDto freshState,
            int maxAllowedVersionDrift = 10)
        {
            if (choice == null || freshState == null) return LayaValidationStatus.RejectedIllegal;
            var freshHard = BuildHardLegalMask(freshState);
            bool legalNow =
                freshHard.production.Contains(choice.production) &&
                freshHard.workers.Contains(choice.workers) &&
                freshHard.army.Contains(choice.army);

            if (!legalNow)
                return LayaValidationStatus.RejectedIllegal;

            long drift = Math.Abs(freshState.stateVersion - responseStateVersion);
            if (drift == 0) return LayaValidationStatus.Pass;
            if (drift <= maxAllowedVersionDrift) return LayaValidationStatus.Revalidated;
            return LayaValidationStatus.RejectedStale;
        }

        /// <summary>
        /// Stage 5 deterministic fallback when the Laya backend is offline, slow, or rejected.
        /// </summary>
        public static LayaThreeHeadChoice RunFallback(LayaStateDto s, LayaLegalMaskDto mask = null)
        {
            mask = mask ?? BuildSoftLegalMask(s);
            string prod = "NONE";
            if (s.needsHouse && mask.production.Contains("BUILD_HOUSE")) prod = "BUILD_HOUSE";
            else if (s.needsFarm && mask.production.Contains("BUILD_FARM")) prod = "BUILD_FARM";
            else if (s.phase == "UNDER_ATTACK" && s.enemyHasCavalry && mask.production.Contains("TRAIN_SPEARMAN")) prod = "TRAIN_SPEARMAN";
            else if (s.phase == "UNDER_ATTACK" && mask.production.Contains("TRAIN_SWORDSMAN")) prod = "TRAIN_SWORDSMAN";
            else if (mask.production.Contains("UPGRADE_TC_T2")) prod = "UPGRADE_TC_T2";
            else if (mask.production.Contains("TRAIN_WORKER")) prod = "TRAIN_WORKER";
            else if (mask.production.Count > 0) prod = mask.production[0];

            string work = mask.workers.Count > 0 ? mask.workers[0] : "GATHER_WOOD";
            if (s.lowestResource == "Gold" && mask.workers.Contains("GATHER_GOLD")) work = "GATHER_GOLD";
            else if (s.lowestResource == "Food" && mask.workers.Contains("GATHER_FOOD_FARM")) work = "GATHER_FOOD_FARM";
            else if (s.lowestResource == "Iron" && mask.workers.Contains("GATHER_IRON")) work = "GATHER_IRON";
            else if (mask.workers.Contains("GATHER_WOOD")) work = "GATHER_WOOD";

            string army = "HOLD";
            if (s.phase == "UNDER_ATTACK" && mask.army.Contains("DEFEND_BASE")) army = "DEFEND_BASE";
            else if (s.phase == "ENEMY_ARMY_DESTROYED" && mask.army.Contains("ATTACK_BUILDINGS")) army = "ATTACK_BUILDINGS";
            else if (s.phase == "ARMY_ADVANTAGE" && mask.army.Contains("ATTACK_ARMY")) army = "ATTACK_ARMY";
            else if (mask.army.Contains("SCOUT")) army = "SCOUT";

            return new LayaThreeHeadChoice
            {
                production = prod,
                workers = work,
                army = army,
                reason = "Deterministic local fallback (backend offline or stale)."
            };
        }

        private static float Dist2D(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        private static string ComputeLowestResource(int wood, int iron, int food, int gold, bool goldDiscovered)
        {
            string best = "Food";
            int bestVal = food;
            if (iron < bestVal) { best = "Iron"; bestVal = iron; }
            if (wood < bestVal) { best = "Wood"; bestVal = wood; }
            if (goldDiscovered && gold < bestVal) { best = "Gold"; }
            return best;
        }
    }
}
