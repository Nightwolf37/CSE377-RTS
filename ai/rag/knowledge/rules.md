# CSE377-RTS Authoritative Game Rules & Mechanics

## Starting Economy & Match Setup
- Each player starts with **200 Wood, 100 Iron, 150 Food, 0 Gold**, **0/5 Population** (`CurrentPopulation = 0`, `MaxPopulation = 5`), and **TechTier = 1**.
- Each player begins with **1 pre-constructed `TownCenter_T1`** (Player 0 at `(-84, 1.5, -84)`, Player 1 at `(84, 1.5, 84)`) and **0 starting Workers**.
- Immediate opening priority is training Workers from `TownCenter_T1` (50 Food each, 5s train time, `WorkerCost = 0`) and assigning them to starter Trees, home Iron veins, and a Farm.
- The procedural map (`ProceduralMapGenerator.cs`) is `240x240` (`mapHalfExtent = 120`): each base spawns `14` starter trees (`14..23` units from TC) and `4` home Iron veins (`19..34` units from TC), plus `4` expansion Iron veins (`45..82` units), `2` midfield Iron pairs, `2` corner Iron pairs, `2` central contested Gold pairs, and `3` flank/corner Gold pairs (`minGoldDistanceFromAnyTC = 88` units), along with a `7x7` forest grid and `60` scattered tree pairs.

## Resource Gathering, Veins & Farms
- **Tree (Wood):** `totalResources = 10`, `maxWorkerSlots = 1`, `gatherRatePerWorker = 1.0 Wood/s`. Workers carry up to `10` resource units (`WorkerController.cs`) and deposit at the nearest friendly Town Center. When a tree depletes, lumberjacks automatically retarget to the nearest reachable tree.
- **IronVein (Iron):** `totalResources = 300`, `maxWorkerSlots = 4`, `gatherRatePerWorker = 1.5 Iron/s` per worker. When an Iron vein depletes, miners return to idle (`IsFree`) rather than auto-retargeting.
- **GoldVein (Gold):** `totalResources = 300`, `maxWorkerSlots = 4`, `gatherRatePerWorker = 1.5 Gold/s` per worker. Gold veins are placed far from starting Town Centers (`>= 88` units), making Gold expansion a contested mid-game objective. Gold miners return to idle when a vein depletes.
- **Farm (Food):** Costs `100 Wood, 50 Iron` (`500` HP, `8s` build time). Walkable, infinite Food source with `4` worker slots (`DefaultMaxWorkers = 4`) producing `4.0 Food/s` at full staff (`1.0 Food/s` per actively stationed farmer). Food is deposited passively with no Town Center drop-off trip required.

## Population Cap & Housing
- Base population capacity is `5` (`MaxPopulation = 5` in `PlayerEconomy`).
- Building a `House` (`50 Wood, 20 Iron`, `400` HP, `5s` build time) adds `+5` `MaxPopulation` upon construction completion.
- If a completed `House` is destroyed, `MaxPopulation` decreases by `5` (`DecreaseMaxPopulation`).
- Every unit consumes `PopulationCost` (`1` for Worker, Swordsman, Archer, Spearman, Cavalry; `2` for Catapult; `4` for Trebuchet).
- When a military unit is queued with `WorkerCost > 0`, the absorbed worker population offsets the new unit's population cost (`extraPop = Max(0, PopulationCost - absorbedPop) == 0` because `PopulationCost == WorkerCost` for all 6 military units).

## Worker Conscription & Military Training
- `TownCenter_T1` and `TownCenter_T2` have `RequiresWorkerToTrain = false` and train `Worker` (`WorkerCost = 0`, `50 Food`, `5s`).
- `Barracks`, `Barracks_T2`, `Stables`, and `Engineer` all have `RequiresWorkerToTrain = true` and `MaxProductionQueue = 10`.
- Queueing a military unit (`BuildingController.TryQueueUnit`) **immediately despawns `Mathf.Max(1, unit.WorkerCost)` living friendly Workers** (selecting closest idle/free workers first, then closest busy workers):
  - `Swordsman`, `Archer`, `Spearman`, `Cavalry`: `WorkerCost = 1` (despawns `1` Worker).
  - `Catapult`: `WorkerCost = 2` (despawns `2` Workers).
  - `Trebuchet`: `WorkerCost = 4` (despawns `4` Workers).
- If there are fewer living friendly workers than `WorkerCost`, queueing the military unit fails.
- **Cancellation Refund (`CancelLastQueued`):** Canceling a queued military unit refunds its full resource cost and respawns the conscripted Workers.
- **Building Destruction:** If a production building is destroyed while units are queued, resources are **not** refunded, queued population slots are freed (`RemovePopulation`), and the conscripted workers are lost.

## Construction & Building Upgrades
- Newly placed buildings begin construction at **`10%` of `MaxHealth`** (`InitialConstructionHealthFraction = 0.10f`) and heal proportionally as workers build.
- At most **`4` builders** can work simultaneously on one construction or upgrade job (`MaxWorkersPerBuilding = 4`). Each actively working builder contributes `0.25x` build speed (`4` builders = `1.0x` nominal `BuildTime`; `1` builder = `0.25x` speed, i.e., `4x` slower; `0` builders = stalled).
- **Upgrades Pause Production:** While a building is upgrading (`isUpgrading`), unit training is blocked (`TryQueueUnit` fails) and `UpdateProduction` pauses until the upgrade completes.
- **Town Center Upgrade (`TownCenter_T1 -> TownCenter_T2`):** Costs **`400 Wood, 200 Iron, 0 Food, 150 Gold`** (`10s` nominal build time). Sets player `TechTier = 2` on completion, increases TC HP to `3500` and vision to `36`, and unlocks `Barracks_T2`, `Stables`, and `Engineer`.
- **Barracks Upgrade (`Barracks -> Barracks_T2`):** Requires player `TechTier >= 2` (`RequiredTier = 2` on `Barracks_T2.asset`). Costs **`100 Wood, 100 Iron, 0 Food, 50 Gold`** (`10s` nominal build time). Unlocks `Spearman` training.
- Note on Tech Tier Gating: Every unit `.asset` has raw `RequiredTier: 1`; Tier 2 gating is enforced on the building assets (`Barracks_T2`, `Stables`, `Engineer` all have `RequiredTier: 2`).

## Combat, Siege & Unit Counters
- **Unit Counter Matrix:**
  - `Spearman` (`8` base damage, `100` HP, trained at `Barracks_T2`) deals **`3.0x` damage vs `Cavalry`** (`24` effective damage).
  - `Cavalry` (`180` HP, `14` damage, speed `7.0`, trained at `Stables`) excels at flanking `Archer` and sniping `Catapult`/`Trebuchet`, but loses hard to `Spearman`.
  - `Archer` (`80` HP, `15` damage, range `9.0`, trained at `Barracks`/`Barracks_T2`) fires homing `Arrow` projectiles (`homeOntoMovingTarget = 1`, speed `22`) and counters slow melee infantry like `Spearman` at range.
  - `Catapult` (`150` HP, `40` damage, range `12.0`, `SplashRadius = 3.2`, `WorkerCost = 2`, trained at `Engineer`) is an anti-army splash siege unit.
  - `Trebuchet` (`200` HP, `75` damage, range `16.0`, `SplashRadius = 1.5`, `BuildingDamageMultiplier = 2.0`, `WorkerCost = 4`, cost `0 Wood / 100 Iron / 150 Food / 100 Gold`, trained at `Engineer`) deals **`150` damage per shot to buildings** and outranges all units.
- **Projectile & Splash Mechanics (`Projectile.cs`):**
  - `Arrow.prefab` tracks moving targets (`homeOntoMovingTarget = 1`).
  - `CatapultRock.prefab` and `TrebuchetStone.prefab` are **non-homing** (`homeOntoMovingTarget = 0`), targeting the aim point at launch time so fast/micro-managed units can dodge siege shots.
  - Splash damage affects only enemy entities (`!entity.IsEnemyOf`, zero friendly fire) within `SplashRadius`, scaling linearly from **`100%` at center down to `60%` at the outer splash edge**.
- **Damage Formula & Combat Leash:**
  - Effective damage applies `UnitData.GetEffectiveDamage(targetType)` first, then multiplies by `BuildingDamageMultiplier` when targeting a building, clamped to at least `1`.
  - Auto-acquired targets leash beyond `Max(aggroRange * 1.75, attackRange + 2)`. Enemy targets lost in Fog of War clear the active combat target. Workers only auto-engage when `IsFree`.

## Victory & Defeat Conditions
- **Victory (`MatchManager.cs`):** Destroy all enemy Town Centers (`TownCenter_T1` or `TownCenter_T2`).
- **Defeat (`MatchManager.cs`):** Lose all friendly Town Centers.
- Protecting the Town Center and prioritizing `Trebuchet` (`2.0x` building damage) or sustained army pushes to snipe the enemy Town Center is the decisive win condition.

## Fog of War & Vision Ranges
- `FogOfWarManager` tracks three visibility states per player: `Unexplored`, `Explored`, and `Visible`.
- Only entities inside actively `Visible` tiles (`IsEntityVisibleToPlayer`) are visible in real time; targets entering fog drop combat targeting.
- **Unit Vision Ranges:** `Worker = 15`, `Swordsman = 16`, `Spearman = 16`, `Archer = 20`, `Cavalry = 24`, `Catapult = 20`, `Trebuchet = 24`.
- **Building Vision Ranges:** Unconstructed buildings = `10`; completed `TownCenter_T1 = 30`, `TownCenter_T2 = 36`, `Barracks = 20`, `Barracks_T2 = 20`, `Stables = 20`, `Engineer = 20`, `House = 16`, `Farm = 14`.
- Fail-Closed AI Snapshot Rule: If `FogOfWarManager.Instance == null`, the AI snapshot exposes zero enemy entities and zero remote resource nodes, never leaking hidden map state.

## AI Commander Safety & HITL Rules
- **Authoritative Player Identity:** External callers and LLM plans must never supply or override `PlayerId`; `GameActionValidator` binds `plan.PlayerId = RtsNetworkContext.LocalPlayerId` on entry.
- **Human-in-the-Loop (HITL) Boundary:** `POST /propose-plan` only validates, estimates cost, and enqueues plans for human approval (`PendingPlan`), never invoking `ExecuteApprovedPlan` directly.
- **Strict Action Validation:** All 8 `AiActionType` values (`TrainUnit`, `PlaceBuilding`, `UpgradeBuilding`, `MoveUnits`, `AttackTarget`, `AssignWorkersToResource`, `AssignWorkersToFarm`, `StopUnits`) are validated against live economy, population cap, tech tier, `WorkerCost` conscription availability, production queue limits, and Fog of War visibility before execution through `RtsCommandRouter`.
- **Localhost Isolation:** `UnityAiBridgeServer` binds strictly to `127.0.0.1` with a per-session cryptographic bearer token and marshals scene reads to the Unity main thread.
