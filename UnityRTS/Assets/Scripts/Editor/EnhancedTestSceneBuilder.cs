#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using RTS.Buildings;
using RTS.Combat;
using RTS.Core;
using RTS.Data;
using RTS.DebugTools;
using RTS.Economy;
using RTS.Input;
using RTS.Pathfinding;
using RTS.Units;

namespace RTS.EditorTools
{
    /// <summary>
    /// One-click builder for the Town Center / worker test scene.
    /// Menu: RTS > Build Enhanced Town Center Test Scene. Safe to re-run (assets are overwritten in place).
    /// Applies existing materials from Assets/Materials/ to their corresponding prefabs.
    /// </summary>
    public static class EnhancedTestSceneBuilder
    {
        private const string DataDir = "Assets/Data";
        private const string PrefabDir = "Assets/Prefabs";
        private const string ProjectileDir = "Assets/Prefabs/Projectiles";
        private const string MaterialDir = "Assets/Materials";
        private const string ScenePath = "Assets/Scenes/EnhancedTownCenterTest.unity";

        [MenuItem("RTS/Build Enhanced Town Center Test Scene")]
        public static void Build()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            EnsureFolder(DataDir);
            EnsureFolder(PrefabDir);
            EnsureFolder(ProjectileDir);
            EnsureFolder(MaterialDir);

            // ---- Ranged Projectile Prefabs ----
            var arrowPrefab = BuildProjectilePrefab(
                "Arrow", PrimitiveType.Capsule, new Vector3(0.09f, 0.09f, 0.85f),
                new Vector3(90f, 0f, 0f), new Color(0.85f, 0.72f, 0.45f),
                speed: 22f, arcHeight: 1.2f, spinInFlight: false, homeOntoTarget: true);

            var catapultRockPrefab = BuildProjectilePrefab(
                "CatapultRock", PrimitiveType.Sphere, new Vector3(0.45f, 0.45f, 0.45f),
                Vector3.zero, new Color(0.42f, 0.40f, 0.38f),
                speed: 13f, arcHeight: 3.8f, spinInFlight: true, homeOntoTarget: false);

            var trebuchetStonePrefab = BuildProjectilePrefab(
                "TrebuchetStone", PrimitiveType.Sphere, new Vector3(0.72f, 0.72f, 0.72f),
                Vector3.zero, new Color(0.28f, 0.22f, 0.20f),
                speed: 11f, arcHeight: 6.5f, spinInFlight: true, homeOntoTarget: false);

            // ---- Worker data + prefab ----
            var worker = LoadOrCreate<UnitData>($"{DataDir}/Worker.asset");
            worker.UnitName = "Worker";
            worker.Type = UnitType.Worker;
            worker.MaxHealth = 50;
            worker.Damage = 3;
            worker.Speed = 4f;
            worker.TrainTime = 5f;
            worker.PopulationCost = 1;
            worker.WorkerCost = 0;
            worker.RequiredTier = 1;
            worker.Cost = new ResourceCost(food: 50);
            worker.AttackRange = 1.5f;
            worker.AttackCooldown = 1.2f;
            worker.AggroRange = 3.5f;
            worker.SplashRadius = 0f;
            worker.BuildingDamageMultiplier = 1f;
            worker.IsRanged = false;
            worker.ProjectilePrefab = null;

            var capsule = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            capsule.name = "Worker";
            ApplyMaterial(capsule, "Worker");
            var workerCtrl = capsule.AddComponent<WorkerController>(); // also adds the required Rigidbody
            ApplyUnitCombatFieldsToComponent(workerCtrl, worker);
            worker.Prefab = PrefabUtility.SaveAsPrefabAsset(capsule, $"{PrefabDir}/Worker.prefab");
            Object.DestroyImmediate(capsule);
            EditorUtility.SetDirty(worker);
            AssetDatabase.SaveAssets();

            // ---- Town Center data: T2 first so T1 can reference it ----
            var tc2 = LoadOrCreate<BuildingData>($"{DataDir}/TownCenter_T2.asset");
            tc2.BuildingName = "Town Center (T2)";
            tc2.Type = BuildingType.TownCenter;
            tc2.Tier = 2;
            tc2.MaxHealth = 3500;
            tc2.Cost = new ResourceCost(wood: 400, iron: 200, gold: 150);
            tc2.RequiredTier = 1;
            tc2.BuildTime = 10f; // upgrade construction duration
            tc2.UpgradeTarget = null;
            tc2.TrainableUnits = new[] { worker };
            tc2.MaxProductionQueue = 10;
            tc2.RequiresWorkerToTrain = false;

            var tc1 = LoadOrCreate<BuildingData>($"{DataDir}/TownCenter_T1.asset");
            tc1.BuildingName = "Town Center (T1)";
            tc1.Type = BuildingType.TownCenter;
            tc1.Tier = 1;
            tc1.MaxHealth = 2500;
            tc1.Cost = new ResourceCost();
            tc1.RequiredTier = 1;
            tc1.BuildTime = 0f;
            tc1.UpgradeTarget = tc2;
            tc1.TrainableUnits = new[] { worker };
            tc1.MaxProductionQueue = 10;
            tc1.RequiresWorkerToTrain = false;

            // ---- Town Center prefab (pre-constructed on Player 0, with TownCenter.mat and child SpawnPoint) ----
            var tcPrefab = BuildPrebuiltTownCenterPrefab(
                "TownCenter", tc1, playerId: 0, materialName: "TownCenter", fallbackColor: null);

            // ---- Enemy Town Center prefab (pre-constructed on Player 1, red EnemyTownCenter.mat) ----
            var enemyTcPrefab = BuildPrebuiltTownCenterPrefab(
                "EnemyTownCenter", tc1, playerId: 1, materialName: "EnemyTownCenter", fallbackColor: new Color(0.72f, 0.16f, 0.16f));

            // ---- Town Center T2 prefab (distinct upgraded keep with TownCenter_T2.mat fallback) ----
            var tc2Primitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            tc2Primitive.name = "TownCenter_T2";
            tc2Primitive.transform.position = new Vector3(0f, 1.75f, 0f);
            tc2Primitive.transform.localScale = new Vector3(3.5f, 3.5f, 3.5f);
            ApplyMaterial(tc2Primitive, "TownCenter_T2", fallbackColor: new Color(0.82f, 0.72f, 0.36f));
            var tc2PrefabCtrl = tc2Primitive.AddComponent<BuildingController>();

            var tc2Crown = GameObject.CreatePrimitive(PrimitiveType.Cube);
            tc2Crown.name = "KeepTower";
            Object.DestroyImmediate(tc2Crown.GetComponent<Collider>()); // main building collider handles collision
            tc2Crown.transform.SetParent(tc2Primitive.transform, false);
            tc2Crown.transform.localPosition = new Vector3(0f, 0.72f, 0f);
            tc2Crown.transform.localScale = new Vector3(0.55f, 0.45f, 0.55f);
            ApplyMaterial(tc2Crown, "TownCenter_T2", fallbackColor: new Color(0.82f, 0.72f, 0.36f));

            var tc2Spawn = new GameObject("SpawnPoint").transform;
            tc2Spawn.SetParent(tc2Primitive.transform, true);
            tc2Spawn.position = new Vector3(0f, 1f, -5.5f);

            var tc2PrefabSo = new SerializedObject(tc2PrefabCtrl);
            tc2PrefabSo.FindProperty("spawnPoint").objectReferenceValue = tc2Spawn;
            tc2PrefabSo.FindProperty("buildingData").objectReferenceValue = tc2;
            tc2PrefabSo.FindProperty("maxHealth").intValue = tc2.MaxHealth;
            tc2PrefabSo.FindProperty("currentHealth").intValue = tc2.MaxHealth;
            tc2PrefabSo.FindProperty("ownerPlayerId").intValue = 0;
            tc2PrefabSo.FindProperty("isConstructed").boolValue = true;
            tc2PrefabSo.FindProperty("constructionProgress").floatValue = 1f;
            tc2PrefabSo.ApplyModifiedPropertiesWithoutUndo();

            var tc2Prefab = PrefabUtility.SaveAsPrefabAsset(tc2Primitive, $"{PrefabDir}/TownCenter_T2.prefab");
            Object.DestroyImmediate(tc2Primitive);

            tc2.Prefab = tc2Prefab;
            EditorUtility.SetDirty(tc2);

            tc1.Prefab = tcPrefab;
            EditorUtility.SetDirty(tc1);

            // ---- Combat Troop data + prefabs (Swordsman, Archer, Spearman, Cavalry, Catapult, Trebuchet) ----
            var swordsman = BuildTroopUnit(
                "Swordsman", UnitType.Swordsman,
                hp: 120, dmg: 12, speed: 4.5f, attackRange: 1.8f, attackCooldown: 1.0f, aggroRange: 8.0f,
                trainTime: 5f, workerCost: 1, popCost: 1, scale: Vector3.one,
                cost: new ResourceCost(food: 60, iron: 20),
                fallbackColor: new Color(0.25f, 0.45f, 0.85f),
                counters: null);

            var archer = BuildTroopUnit(
                "Archer", UnitType.Archer,
                hp: 80, dmg: 15, speed: 4.0f, attackRange: 9.0f, attackCooldown: 1.2f, aggroRange: 11.0f,
                trainTime: 5f, workerCost: 1, popCost: 1, scale: Vector3.one,
                cost: new ResourceCost(food: 50, iron: 30),
                fallbackColor: new Color(0.20f, 0.72f, 0.42f),
                counters: null,
                isRanged: true, projectilePrefab: arrowPrefab, projectileSpeed: 22f, projectileArcHeight: 1.2f);

            var spearman = BuildTroopUnit(
                "Spearman", UnitType.Spearman,
                hp: 100, dmg: 8, speed: 4.5f, attackRange: 2.4f, attackCooldown: 1.1f, aggroRange: 8.5f,
                trainTime: 5f, workerCost: 1, popCost: 1, scale: Vector3.one,
                cost: new ResourceCost(food: 60, iron: 40),
                fallbackColor: new Color(0.62f, 0.30f, 0.78f),
                counters: new[] { new UnitCounterModifier { TargetType = UnitType.Cavalry, DamageMultiplier = 3f } });

            var cavalry = BuildTroopUnit(
                "Cavalry", UnitType.Cavalry,
                hp: 180, dmg: 14, speed: 7.0f, attackRange: 2.0f, attackCooldown: 1.0f, aggroRange: 10.0f,
                trainTime: 6f, workerCost: 1, popCost: 1, scale: new Vector3(1.15f, 1.15f, 1.15f),
                cost: new ResourceCost(food: 80, iron: 40, gold: 20),
                fallbackColor: new Color(0.75f, 0.50f, 0.22f),
                counters: null);

            var catapult = BuildTroopUnit(
                "Catapult", UnitType.Catapult,
                hp: 150, dmg: 40, speed: 2.0f, attackRange: 12.0f, attackCooldown: 2.5f, aggroRange: 13.5f,
                trainTime: 8f, workerCost: 2, popCost: 2, scale: new Vector3(1.3f, 0.9f, 1.3f),
                cost: new ResourceCost(food: 100, iron: 100, gold: 50),
                fallbackColor: new Color(0.55f, 0.38f, 0.24f),
                counters: null,
                isRanged: true, projectilePrefab: catapultRockPrefab, projectileSpeed: 13f, projectileArcHeight: 3.8f,
                splashRadius: 3.2f);

            var trebuchet = BuildTroopUnit(
                "Trebuchet", UnitType.Trebuchet,
                hp: 200, dmg: 75, speed: 1.5f, attackRange: 16.0f, attackCooldown: 3.5f, aggroRange: 18.0f,
                trainTime: 12f, workerCost: 4, popCost: 4, scale: new Vector3(1.45f, 1.25f, 1.45f),
                cost: new ResourceCost(food: 150, iron: 100, gold: 100),
                fallbackColor: new Color(0.42f, 0.28f, 0.18f),
                counters: null,
                isRanged: true, projectilePrefab: trebuchetStonePrefab, projectileSpeed: 11f, projectileArcHeight: 6.5f,
                splashRadius: 1.5f, buildingDamageMultiplier: 2.0f);

            // ---- Combat Test Dummy prefab ----
            var dummyPrefab = BuildTestDummyPrefab();

            // ---- Barracks T1 & T2 prefabs ----
            var barracksPrefab = BuildMilitaryBuildingPrefab(
                "Barracks", new Vector3(3.5f, 2.5f, 2.5f), new Vector3(0f, 1f, -3.2f),
                new Color(0.68f, 0.24f, 0.22f), worker, addTowerCrown: false);

            var barracks2Prefab = BuildMilitaryBuildingPrefab(
                "Barracks_T2", new Vector3(4.0f, 2.8f, 2.8f), new Vector3(0f, 1f, -3.5f),
                new Color(0.76f, 0.22f, 0.18f), worker, addTowerCrown: true);

            // ---- Barracks data: T2 first so T1 can reference it ----
            var barracks2 = LoadOrCreate<BuildingData>($"{DataDir}/Barracks_T2.asset");
            barracks2.BuildingName = "Barracks (T2)";
            barracks2.Type = BuildingType.Barracks;
            barracks2.Tier = 2;
            barracks2.MaxHealth = 1500;
            barracks2.Cost = new ResourceCost(wood: 100, iron: 100, gold: 50);
            barracks2.RequiredTier = 2; // Requires Town Center T2
            barracks2.BuildTime = 10f; // upgrade construction duration
            barracks2.UpgradeTarget = null;
            barracks2.PopulationBonus = 0;
            barracks2.MaxWorkerSlots = 0;
            barracks2.MaxProductionQueue = 10;
            barracks2.RequiresWorkerToTrain = true;
            barracks2.TrainableUnits = new[] { swordsman, archer, spearman };
            barracks2.Prefab = barracks2Prefab;
            EditorUtility.SetDirty(barracks2);

            var barracks1 = LoadOrCreate<BuildingData>($"{DataDir}/Barracks.asset");
            barracks1.BuildingName = "Barracks (T1)";
            barracks1.Type = BuildingType.Barracks;
            barracks1.Tier = 1;
            barracks1.MaxHealth = 1200;
            barracks1.Cost = new ResourceCost(wood: 200, iron: 100);
            barracks1.RequiredTier = 1;
            barracks1.BuildTime = 10f;
            barracks1.UpgradeTarget = barracks2;
            barracks1.PopulationBonus = 0;
            barracks1.MaxWorkerSlots = 0;
            barracks1.MaxProductionQueue = 10;
            barracks1.RequiresWorkerToTrain = true;
            barracks1.TrainableUnits = new[] { swordsman, archer };
            barracks1.Prefab = barracksPrefab;
            EditorUtility.SetDirty(barracks1);

            // ---- Stables data + prefab (Requires TC T2, trains Cavalry) ----
            var stablesPrefab = BuildMilitaryBuildingPrefab(
                "Stables", new Vector3(3.8f, 2.2f, 2.8f), new Vector3(0f, 1f, -3.4f),
                new Color(0.58f, 0.38f, 0.20f), worker, addTowerCrown: false);

            var stables = LoadOrCreate<BuildingData>($"{DataDir}/Stables.asset");
            stables.BuildingName = "Stables";
            stables.Type = BuildingType.Stables;
            stables.Tier = 1;
            stables.MaxHealth = 1400;
            stables.Cost = new ResourceCost(wood: 250, iron: 150, gold: 50);
            stables.RequiredTier = 2; // Requires Town Center T2
            stables.BuildTime = 12f;
            stables.UpgradeTarget = null;
            stables.PopulationBonus = 0;
            stables.MaxWorkerSlots = 0;
            stables.MaxProductionQueue = 10;
            stables.RequiresWorkerToTrain = true;
            stables.TrainableUnits = new[] { cavalry };
            stables.Prefab = stablesPrefab;
            EditorUtility.SetDirty(stables);

            // ---- Engineer data + prefab (Requires TC T2, trains Catapult & Trebuchet) ----
            var engineerPrefab = BuildMilitaryBuildingPrefab(
                "Engineer", new Vector3(3.8f, 2.6f, 3.0f), new Vector3(0f, 1f, -3.6f),
                new Color(0.45f, 0.42f, 0.36f), worker, addTowerCrown: false);

            var engineer = LoadOrCreate<BuildingData>($"{DataDir}/Engineer.asset");
            engineer.BuildingName = "Engineer";
            engineer.Type = BuildingType.Engineer;
            engineer.Tier = 1;
            engineer.MaxHealth = 1400;
            engineer.Cost = new ResourceCost(wood: 300, iron: 200, gold: 100);
            engineer.RequiredTier = 2; // Requires Town Center T2
            engineer.BuildTime = 12f;
            engineer.UpgradeTarget = null;
            engineer.PopulationBonus = 0;
            engineer.MaxWorkerSlots = 0;
            engineer.MaxProductionQueue = 10;
            engineer.RequiresWorkerToTrain = true;
            engineer.TrainableUnits = new[] { catapult, trebuchet };
            engineer.Prefab = engineerPrefab;
            EditorUtility.SetDirty(engineer);

            // ---- House data + prefab ----
            var house = LoadOrCreate<BuildingData>($"{DataDir}/House.asset");
            house.BuildingName = "House";
            house.Type = BuildingType.House;
            house.Tier = 1;
            house.MaxHealth = 400;
            house.Cost = new ResourceCost(wood: 50, iron: 20);
            house.RequiredTier = 1;
            house.BuildTime = 5f;
            house.PopulationBonus = 5;
            house.TrainableUnits = null;

            var housePrimitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            housePrimitive.name = "House";
            housePrimitive.transform.localScale = new Vector3(2f, 2f, 2f);
            ApplyMaterial(housePrimitive, "House");
            housePrimitive.AddComponent<BuildingController>();
            var housePrefab = PrefabUtility.SaveAsPrefabAsset(housePrimitive, $"{PrefabDir}/House.prefab");
            Object.DestroyImmediate(housePrimitive);
            house.Prefab = housePrefab;
            EditorUtility.SetDirty(house);

            // ---- Farm data + prefab ----
            var farm = LoadOrCreate<BuildingData>($"{DataDir}/Farm.asset");
            farm.BuildingName = "Farm";
            farm.Type = BuildingType.Farm;
            farm.Tier = 1;
            farm.MaxHealth = 500;
            farm.Cost = new ResourceCost(wood: 100, iron: 50);
            farm.RequiredTier = 1;
            farm.BuildTime = 8f;
            farm.PopulationBonus = 0;
            farm.MaxWorkerSlots = 4;
            farm.TrainableUnits = null;

            var farmPrimitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            farmPrimitive.name = "Farm";
            farmPrimitive.transform.localScale = new Vector3(3f, 0.08f, 3f);
            ApplyMaterial(farmPrimitive, "Farm", fallbackColor: new Color(0.32f, 0.62f, 0.24f));
            farmPrimitive.AddComponent<BuildingController>();
            farmPrimitive.AddComponent<FarmController>();
            var farmPrefab = PrefabUtility.SaveAsPrefabAsset(farmPrimitive, $"{PrefabDir}/Farm.prefab");
            Object.DestroyImmediate(farmPrimitive);
            farm.Prefab = farmPrefab;
            EditorUtility.SetDirty(farm);

            AssetDatabase.SaveAssets();

            // ---- Tree prefab (10 wood -> 1 worker cuts a full tree in 1 trip) ----
            var treePrimitive = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            treePrimitive.name = "Tree";
            treePrimitive.transform.localScale = new Vector3(1f, 2f, 1f);
            ApplyMaterial(treePrimitive, "Tree");
            var treeNode = treePrimitive.AddComponent<ResourceNode>();
            var nodeSo = new SerializedObject(treeNode);
            nodeSo.FindProperty("resourceType").enumValueIndex = (int)ResourceType.Wood;
            nodeSo.FindProperty("maxWorkerSlots").intValue = 1;
            nodeSo.FindProperty("totalResources").intValue = 10;
            nodeSo.FindProperty("currentResources").intValue = 10;
            nodeSo.FindProperty("gatherRatePerWorker").floatValue = 1f;
            nodeSo.ApplyModifiedPropertiesWithoutUndo();
            var treePrefab = PrefabUtility.SaveAsPrefabAsset(treePrimitive, $"{PrefabDir}/Tree.prefab");
            Object.DestroyImmediate(treePrimitive);

            // ---- Iron & Gold Vein prefabs (solid boulders, 4 worker slots each) ----
            var ironPrefab = BuildVeinPrefab("IronVein", ResourceType.Iron, new Color(0.45f, 0.50f, 0.56f), 4, 300, 1.5f);
            var goldPrefab = BuildVeinPrefab("GoldVein", ResourceType.Gold, new Color(0.92f, 0.75f, 0.18f), 4, 300, 1.5f);

            // ---- Scene ----
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(10f, 1f, 10f);

            var economy = new GameObject("PlayerEconomy").AddComponent<PlayerEconomy>();
            new GameObject("PathfindingManager").AddComponent<PathfindingManager>();
            new GameObject("MatchManager").AddComponent<MatchManager>();

            var fog = new GameObject("FogOfWarManager").AddComponent<FogOfWarManager>();
            var fogSo = new SerializedObject(fog);
            fogSo.FindProperty("localPlayerId").intValue = 0;
            fogSo.FindProperty("fogEnabled").boolValue = true;
            fogSo.FindProperty("autoFitGround").boolValue = true;
            fogSo.FindProperty("mapHalfExtent").floatValue = 50f;
            fogSo.FindProperty("gridResolution").intValue = 128;
            fogSo.ApplyModifiedPropertiesWithoutUndo();

            var tcGo = (GameObject)PrefabUtility.InstantiatePrefab(tcPrefab);
            tcGo.name = "TownCenter";
            tcGo.transform.position = new Vector3(0f, 1.5f, 0f);
            var tc = tcGo.GetComponent<BuildingController>();
            tc.Initialize(tc1, playerId: 0, ownerEconomy: economy, startConstructed: true);

            // ---- Enemy Town Center (Player 1) — spawns already constructed; destroy it to win! ----
            var enemyTcGo = (GameObject)PrefabUtility.InstantiatePrefab(enemyTcPrefab);
            enemyTcGo.name = "EnemyTownCenter";
            enemyTcGo.transform.position = new Vector3(0f, 1.5f, 34f);
            var enemyTc = enemyTcGo.GetComponent<BuildingController>();
            enemyTc.Initialize(tc1, playerId: 1, ownerEconomy: null, startConstructed: true);

            var cam = Camera.main;

            var selection = new GameObject("UnitSelection").AddComponent<UnitSelection>();
            var selSo = new SerializedObject(selection);
            selSo.FindProperty("mainCamera").objectReferenceValue = cam;
            selSo.ApplyModifiedPropertiesWithoutUndo();

            var harness = new GameObject("TestHarness").AddComponent<EnhancedTestHarness>();
            var hSo = new SerializedObject(harness);
            hSo.FindProperty("economy").objectReferenceValue = economy;
            hSo.FindProperty("townCenter").objectReferenceValue = tc;
            hSo.FindProperty("enemyTownCenter").objectReferenceValue = enemyTc;
            hSo.FindProperty("townCenterData").objectReferenceValue = tc1;
            hSo.FindProperty("workerData").objectReferenceValue = worker;
            hSo.FindProperty("enemyRaiderData").objectReferenceValue = swordsman;
            hSo.FindProperty("unitSelection").objectReferenceValue = selection;
            hSo.FindProperty("mainCamera").objectReferenceValue = cam;
            hSo.FindProperty("houseData").objectReferenceValue = house;
            hSo.FindProperty("farmData").objectReferenceValue = farm;
            hSo.FindProperty("barracksData").objectReferenceValue = barracks1;
            hSo.FindProperty("stablesData").objectReferenceValue = stables;
            hSo.FindProperty("engineerData").objectReferenceValue = engineer;
            hSo.FindProperty("testDummyPrefab").objectReferenceValue = dummyPrefab;
            hSo.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(harness);

            // ---- Combat Test Range (enemy dummies for melee, ranged, Spearman vs Cavalry, Catapult splash, Trebuchet siege) ----
            var dummyParent = new GameObject("CombatTestDummies").transform;
            SpawnSceneDummy(dummyPrefab, dummyParent, "TestDummy_Normal", new Vector3(-6f, 1f, 11f), 500);
            SpawnSceneDummy(dummyPrefab, dummyParent, "TestDummy_Cavalry", new Vector3(0f, 1f, 12f), 500, actAsUnit: true, unitType: UnitType.Cavalry);
            SpawnSceneDummy(dummyPrefab, dummyParent, "TestDummy_Splash_1", new Vector3(5.5f, 1f, 11f), 400);
            SpawnSceneDummy(dummyPrefab, dummyParent, "TestDummy_Splash_2", new Vector3(7.3f, 1f, 11f), 400);
            SpawnSceneDummy(dummyPrefab, dummyParent, "TestDummy_Splash_3", new Vector3(6.4f, 1f, 12.6f), 400);

            var buildingDummy = GameObject.CreatePrimitive(PrimitiveType.Cube);
            buildingDummy.name = "TestDummy_Building";
            buildingDummy.transform.SetParent(dummyParent, false);
            buildingDummy.transform.position = new Vector3(12f, 1.1f, 11f);
            buildingDummy.transform.localScale = new Vector3(2.2f, 2.2f, 2.2f);
            ApplyMaterial(buildingDummy, "TestDummy", fallbackColor: new Color(0.85f, 0.20f, 0.20f));
            var bdComp = buildingDummy.AddComponent<CombatTestDummy>();
            bdComp.Configure("Building Dummy", 1000, teamPlayerId: 1, actAsBuilding: true);
            var bdSo = new SerializedObject(bdComp);
            bdSo.FindProperty("ownerPlayerId").intValue = 1;
            bdSo.FindProperty("maxHealth").intValue = 1000;
            bdSo.FindProperty("currentHealth").intValue = 1000;
            bdSo.FindProperty("dummyLabel").stringValue = "Building Dummy";
            bdSo.FindProperty("simulateBuilding").boolValue = true;
            bdSo.ApplyModifiedPropertiesWithoutUndo();

            // ---- Starter trees in a ring near Town Center ----
            var resourceParent = new GameObject("ResourceNodes").transform;
            const int starterTreeCount = 6;
            const float radius = 15f;
            for (int i = 0; i < starterTreeCount; i++)
            {
                float rad = i * (360f / starterTreeCount) * Mathf.Deg2Rad;
                var tree = (GameObject)PrefabUtility.InstantiatePrefab(treePrefab);
                tree.name = $"Tree_{i}";
                tree.transform.SetParent(resourceParent, false);
                tree.transform.position = new Vector3(Mathf.Cos(rad) * radius, 2f, Mathf.Sin(rad) * radius);
            }

            // ---- 1 Iron Vein and 1 Gold Vein near the Town Center for immediate testing ----
            var nearIron = (GameObject)PrefabUtility.InstantiatePrefab(ironPrefab);
            nearIron.name = "IronVein_Near";
            nearIron.transform.SetParent(resourceParent, false);
            nearIron.transform.position = new Vector3(-9f, 0.5f, -5f);

            var nearGold = (GameObject)PrefabUtility.InstantiatePrefab(goldPrefab);
            nearGold.name = "GoldVein_Near";
            nearGold.transform.SetParent(resourceParent, false);
            nearGold.transform.position = new Vector3(9f, 0.5f, -5f);

            // ---- Map-wide spawner: spreads Iron/Gold veins, dense forests, and scattered trees at game start ----
            var veinSpawner = new GameObject("ResourceVeinSpawner").AddComponent<ResourceVeinSpawner>();
            var vsSo = new SerializedObject(veinSpawner);
            vsSo.FindProperty("ironVeinPrefab").objectReferenceValue = ironPrefab;
            vsSo.FindProperty("goldVeinPrefab").objectReferenceValue = goldPrefab;
            vsSo.FindProperty("treePrefab").objectReferenceValue = treePrefab;
            vsSo.FindProperty("veinParent").objectReferenceValue = resourceParent;
            vsSo.FindProperty("ironVeinCount").intValue = 4;
            vsSo.FindProperty("goldVeinCount").intValue = 4;
            vsSo.FindProperty("forestCount").intValue = 6;
            vsSo.FindProperty("treesPerForestMin").intValue = 6;
            vsSo.FindProperty("treesPerForestMax").intValue = 9;
            vsSo.FindProperty("scatteredTreeCount").intValue = 12;
            vsSo.ApplyModifiedPropertiesWithoutUndo();

            if (cam != null)
            {
                cam.transform.position = new Vector3(0f, 22f, -20f);
                cam.transform.rotation = Quaternion.Euler(50f, 0f, 0f);
                if (cam.GetComponent<RtsCameraController>() == null)
                {
                    cam.gameObject.AddComponent<RtsCameraController>();
                }
            }

            EditorSceneManager.SaveScene(scene, ScenePath);
            EnsureSceneInBuildSettings(ScenePath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Selection.activeGameObject = tcGo;
            Debug.Log($"Test scene built at {ScenePath}. Press Play.");
        }

        private static void EnsureSceneInBuildSettings(string scenePath)
        {
            var existing = EditorBuildSettings.scenes;
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i].path == scenePath) return;
            }

            var updated = new EditorBuildSettingsScene[existing.Length + 1];
            for (int i = 0; i < existing.Length; i++) updated[i] = existing[i];
            updated[existing.Length] = new EditorBuildSettingsScene(scenePath, true);
            EditorBuildSettings.scenes = updated;
        }

        private static GameObject BuildMilitaryBuildingPrefab(
            string prefabName,
            Vector3 scale,
            Vector3 spawnWorldOffset,
            Color fallbackColor,
            UnitData workerRefund,
            bool addTowerCrown)
        {
            var primitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            primitive.name = prefabName;
            primitive.transform.position = new Vector3(0f, scale.y * 0.5f, 0f);
            primitive.transform.localScale = scale;
            ApplyMaterial(primitive, prefabName, fallbackColor);
            var ctrl = primitive.AddComponent<BuildingController>();

            if (addTowerCrown)
            {
                var crown = GameObject.CreatePrimitive(PrimitiveType.Cube);
                crown.name = "WatchTower";
                Object.DestroyImmediate(crown.GetComponent<Collider>());
                crown.transform.SetParent(primitive.transform, false);
                crown.transform.localPosition = new Vector3(0f, 0.72f, 0f);
                crown.transform.localScale = new Vector3(0.45f, 0.45f, 0.45f);
                ApplyMaterial(crown, prefabName, fallbackColor);
            }

            var spawn = new GameObject("SpawnPoint").transform;
            spawn.SetParent(primitive.transform, true);
            spawn.position = spawnWorldOffset;

            var so = new SerializedObject(ctrl);
            so.FindProperty("spawnPoint").objectReferenceValue = spawn;
            so.FindProperty("workerRefundData").objectReferenceValue = workerRefund;
            so.ApplyModifiedPropertiesWithoutUndo();

            var prefab = PrefabUtility.SaveAsPrefabAsset(primitive, $"{PrefabDir}/{prefabName}.prefab");
            Object.DestroyImmediate(primitive);
            return prefab;
        }

        private static UnitData BuildTroopUnit(
            string unitName,
            UnitType type,
            int hp,
            int dmg,
            float speed,
            float attackRange,
            float attackCooldown,
            float aggroRange,
            float trainTime,
            int workerCost,
            int popCost,
            Vector3 scale,
            ResourceCost cost,
            Color fallbackColor,
            UnitCounterModifier[] counters,
            bool isRanged = false,
            GameObject projectilePrefab = null,
            float projectileSpeed = 18f,
            float projectileArcHeight = 1.5f,
            float splashRadius = 0f,
            float buildingDamageMultiplier = 1f)
        {
            var data = LoadOrCreate<UnitData>($"{DataDir}/{unitName}.asset");
            data.UnitName = unitName;
            data.Type = type;
            data.MaxHealth = hp;
            data.Damage = dmg;
            data.Speed = speed;
            data.AttackRange = attackRange;
            data.AttackCooldown = attackCooldown;
            data.AggroRange = aggroRange;
            data.SplashRadius = splashRadius;
            data.BuildingDamageMultiplier = buildingDamageMultiplier;
            data.IsRanged = isRanged;
            data.ProjectilePrefab = projectilePrefab;
            data.ProjectileSpeed = projectileSpeed;
            data.ProjectileArcHeight = projectileArcHeight;
            data.TrainTime = trainTime;
            data.WorkerCost = workerCost;
            data.PopulationCost = popCost;
            data.RequiredTier = 1;
            data.Cost = cost;
            data.CounterModifiers = counters;

            var capsule = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            capsule.name = unitName;
            capsule.transform.localScale = scale;
            ApplyMaterial(capsule, unitName, fallbackColor);
            var ctrl = capsule.AddComponent<UnitController>();
            ApplyUnitCombatFieldsToComponent(ctrl, data);

            data.Prefab = PrefabUtility.SaveAsPrefabAsset(capsule, $"{PrefabDir}/{unitName}.prefab");
            Object.DestroyImmediate(capsule);
            EditorUtility.SetDirty(data);
            return data;
        }

        private static void ApplyUnitCombatFieldsToComponent(UnitController ctrl, UnitData data)
        {
            var so = new SerializedObject(ctrl);
            so.FindProperty("unitData").objectReferenceValue = data;
            so.FindProperty("damage").intValue = data.Damage;
            so.FindProperty("moveSpeed").floatValue = data.Speed;
            so.FindProperty("attackRange").floatValue = data.AttackRange;
            so.FindProperty("attackCooldown").floatValue = data.AttackCooldown;
            so.FindProperty("aggroRange").floatValue = data.AggroRange;
            so.FindProperty("splashRadius").floatValue = data.SplashRadius;
            so.FindProperty("buildingDamageMultiplier").floatValue = data.BuildingDamageMultiplier;
            so.FindProperty("isRanged").boolValue = data.IsRanged;
            so.FindProperty("projectilePrefab").objectReferenceValue = data.ProjectilePrefab;
            so.FindProperty("projectileSpeed").floatValue = data.ProjectileSpeed;
            so.FindProperty("projectileArcHeight").floatValue = data.ProjectileArcHeight;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static GameObject BuildProjectilePrefab(
            string prefabName,
            PrimitiveType shape,
            Vector3 meshScale,
            Vector3 meshLocalEuler,
            Color fallbackColor,
            float speed,
            float arcHeight,
            bool spinInFlight,
            bool homeOntoTarget)
        {
            var root = new GameObject(prefabName);
            var visual = GameObject.CreatePrimitive(shape);
            visual.name = "Visual";
            Object.DestroyImmediate(visual.GetComponent<Collider>()); // projectiles must not collide physically
            visual.transform.SetParent(root.transform, false);
            visual.transform.localRotation = Quaternion.Euler(meshLocalEuler);
            visual.transform.localScale = meshScale;
            ApplyMaterial(visual, prefabName, fallbackColor);

            var proj = root.AddComponent<Projectile>();
            var so = new SerializedObject(proj);
            so.FindProperty("speed").floatValue = speed;
            so.FindProperty("arcHeight").floatValue = arcHeight;
            so.FindProperty("spinInFlight").boolValue = spinInFlight;
            so.FindProperty("homeOntoMovingTarget").boolValue = homeOntoTarget;
            so.ApplyModifiedPropertiesWithoutUndo();

            var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{ProjectileDir}/{prefabName}.prefab");
            Object.DestroyImmediate(root);
            return prefab;
        }

        private static GameObject BuildTestDummyPrefab()
        {
            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "TestDummy";
            ApplyMaterial(body, "TestDummy", fallbackColor: new Color(0.85f, 0.20f, 0.20f));

            // Horizontal crossbar arms so the training dummy is unmistakable on the field
            var arms = GameObject.CreatePrimitive(PrimitiveType.Cube);
            arms.name = "Crossbar";
            Object.DestroyImmediate(arms.GetComponent<Collider>());
            arms.transform.SetParent(body.transform, false);
            arms.transform.localPosition = new Vector3(0f, 0.25f, 0f);
            arms.transform.localScale = new Vector3(1.7f, 0.18f, 0.18f);
            ApplyMaterial(arms, "TestDummy", fallbackColor: new Color(0.85f, 0.20f, 0.20f));

            var dummy = body.AddComponent<CombatTestDummy>();
            var so = new SerializedObject(dummy);
            so.FindProperty("ownerPlayerId").intValue = 1;
            so.FindProperty("maxHealth").intValue = 500;
            so.FindProperty("currentHealth").intValue = 500;
            so.FindProperty("dummyLabel").stringValue = "Test Dummy";
            so.ApplyModifiedPropertiesWithoutUndo();

            var prefab = PrefabUtility.SaveAsPrefabAsset(body, $"{PrefabDir}/TestDummy.prefab");
            Object.DestroyImmediate(body);
            return prefab;
        }

        private static void SpawnSceneDummy(
            GameObject dummyPrefab,
            Transform parent,
            string name,
            Vector3 position,
            int hp,
            bool actAsUnit = false,
            UnitType unitType = UnitType.Swordsman)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(dummyPrefab);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.position = position;

            var dummy = go.GetComponent<CombatTestDummy>();
            var so = new SerializedObject(dummy);
            so.FindProperty("ownerPlayerId").intValue = 1;
            so.FindProperty("maxHealth").intValue = hp;
            so.FindProperty("currentHealth").intValue = hp;
            so.FindProperty("dummyLabel").stringValue = actAsUnit ? $"Dummy ({unitType})" : "Test Dummy";
            so.FindProperty("simulateUnitType").boolValue = actAsUnit;
            so.FindProperty("simulatedUnitType").enumValueIndex = (int)unitType;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static GameObject BuildPrebuiltTownCenterPrefab(
            string prefabName,
            BuildingData data,
            int playerId,
            string materialName,
            Color? fallbackColor)
        {
            var primitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
            primitive.name = prefabName;
            primitive.transform.position = new Vector3(0f, 1.5f, 0f);
            primitive.transform.localScale = new Vector3(3f, 3f, 3f);
            ApplyMaterial(primitive, materialName, fallbackColor);
            var ctrl = primitive.AddComponent<BuildingController>();

            var spawn = new GameObject("SpawnPoint").transform;
            spawn.SetParent(primitive.transform, true);
            spawn.position = new Vector3(0f, 1f, -5f);

            var so = new SerializedObject(ctrl);
            so.FindProperty("spawnPoint").objectReferenceValue = spawn;
            so.FindProperty("buildingData").objectReferenceValue = data;
            so.FindProperty("economy").objectReferenceValue = null;
            so.FindProperty("maxHealth").intValue = data.MaxHealth;
            so.FindProperty("currentHealth").intValue = data.MaxHealth;
            so.FindProperty("ownerPlayerId").intValue = playerId;
            so.FindProperty("isConstructed").boolValue = true;
            so.FindProperty("constructionProgress").floatValue = 1f;
            so.ApplyModifiedPropertiesWithoutUndo();

            var prefab = PrefabUtility.SaveAsPrefabAsset(primitive, $"{PrefabDir}/{prefabName}.prefab");
            Object.DestroyImmediate(primitive);
            return prefab;
        }

        private static GameObject BuildVeinPrefab(
            string prefabName,
            ResourceType resourceType,
            Color fallbackColor,
            int maxSlots,
            int totalResources,
            float gatherRate)
        {
            var primitive = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            primitive.name = prefabName;
            primitive.transform.localScale = new Vector3(2f, 2f, 2f);
            ApplyMaterial(primitive, prefabName, fallbackColor);

            var node = primitive.AddComponent<ResourceNode>();
            var so = new SerializedObject(node);
            so.FindProperty("resourceType").enumValueIndex = (int)resourceType;
            so.FindProperty("maxWorkerSlots").intValue = maxSlots;
            so.FindProperty("totalResources").intValue = totalResources;
            so.FindProperty("currentResources").intValue = totalResources;
            so.FindProperty("gatherRatePerWorker").floatValue = gatherRate;
            so.ApplyModifiedPropertiesWithoutUndo();

            var prefab = PrefabUtility.SaveAsPrefabAsset(primitive, $"{PrefabDir}/{prefabName}.prefab");
            Object.DestroyImmediate(primitive);
            return prefab;
        }

        /// <summary>
        /// Loads Assets/Materials/{materialName}.mat and applies it to the object's Renderer.
        /// Never overwrites manually created materials; only creates a fallback if missing and fallbackColor is given.
        /// </summary>
        private static void ApplyMaterial(GameObject go, string materialName, Color? fallbackColor = null)
        {
            var rend = go.GetComponentInChildren<Renderer>();
            if (rend == null) return;

            string matPath = $"{MaterialDir}/{materialName}.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null && fallbackColor.HasValue)
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                mat = new Material(shader) { color = fallbackColor.Value };
                AssetDatabase.CreateAsset(mat, matPath);
            }

            if (mat != null)
            {
                rend.sharedMaterial = mat;
            }
        }

        private static T LoadOrCreate<T>(string path) where T : ScriptableObject
        {
            var asset = AssetDatabase.LoadAssetAtPath<T>(path);
            if (asset != null) return asset;

            asset = ScriptableObject.CreateInstance<T>();
            AssetDatabase.CreateAsset(asset, path);
            return asset;
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
#endif
