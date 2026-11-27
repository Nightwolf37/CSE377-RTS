#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using RTS.Buildings;
using RTS.Core;
using RTS.Data;
using RTS.DebugTools;
using RTS.Economy;
using RTS.Input;
using RTS.Pathfinding;

namespace RTS.EditorTools
{
    /// <summary>
    /// Procedural builder for a full 1v1 RTS game scene (Assets/Scenes/GameScene.unity).
    /// Menu:
    /// - RTS > Build Procedural Game Scene
    /// - RTS > Regenerate Procedural Map (Current Scene)
    ///
    /// Map layout:
    /// - Large 240x240 ground plane (scale 24x1x24) with Assets/Materials/Ground.mat.
    /// - Player 0 Town Center in the SW corner (-84, 1.5, -84) and Enemy Town Center in the NE corner (+84, 1.5, +84).
    /// - Procedural starter woodlines, dense forests, and scattered trees (10 wood, 1 worker slot each).
    /// - Procedural Iron veins (home, natural expansion, and midfield).
    /// - Fewer, high-value Gold veins placed strictly far from BOTH Town Centers along the contested neutral zone.
    /// </summary>
    public static class GameSceneBuilder
    {
        private const string DataDir = "Assets/Data";
        private const string PrefabDir = "Assets/Prefabs";
        private const string MaterialDir = "Assets/Materials";
        private const string ScenePath = "Assets/Scenes/GameScene.unity";

        // Unity's built-in Plane is 10x10 units at scale (1,1,1) -> scale 24 = 240x240 world units ([-120, +120])
        private const float GroundPlaneScale = 24f;
        private const float MapHalfExtent = GroundPlaneScale * 5f; // 120 units
        private const float TownCenterCornerOffset = 84f;          // 36 units from each map edge

        [MenuItem("RTS/Build Procedural Game Scene")]
        public static void BuildGameScene()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            EnsureFolder("Assets/Scenes");
            EnsureFolder(MaterialDir);

            // Load core assets; if any are missing (e.g. fresh checkout), build core data/prefabs first.
            if (!HasCoreAssets())
            {
                Debug.Log("[GameSceneBuilder] Core data/prefabs not found yet — generating via EnhancedTestSceneBuilder first...");
                EnhancedTestSceneBuilder.Build();
            }

            // ---- Create New Real Game Scene BEFORE loading ScriptableObject assets ----
            // (EditorSceneManager.NewScene unloads unreferenced ScriptableObjects in memory!)
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var tc1 = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/TownCenter_T1.asset");
            var worker = AssetDatabase.LoadAssetAtPath<UnitData>($"{DataDir}/Worker.asset");
            var swordsman = AssetDatabase.LoadAssetAtPath<UnitData>($"{DataDir}/Swordsman.asset");
            var house = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/House.asset");
            var farm = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/Farm.asset");
            var barracks1 = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/Barracks.asset");
            var stables = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/Stables.asset");
            var engineer = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/Engineer.asset");

            var tcPrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/TownCenter.prefab");
            var enemyTcPrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/EnemyTownCenter.prefab");
            var treePrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/Tree.prefab");
            var ironPrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/IronVein.prefab");
            var goldPrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/GoldVein.prefab");
            var dummyPrefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/TestDummy.prefab");

            if (tc1 == null || tcPrefab == null || enemyTcPrefab == null || treePrefab == null || ironPrefab == null || goldPrefab == null)
            {
                Debug.LogError("[GameSceneBuilder] Missing required core prefabs or data assets. Run 'RTS > Build Enhanced Town Center Test Scene' first.");
                return;
            }

            // ---- Directional Light ----
            var sun = Object.FindFirstObjectByType<Light>();
            if (sun != null)
            {
                sun.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
                sun.intensity = 1.1f;
            }

            // ---- Large Ground Plane (240x240) with Ground.mat ----
            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.position = Vector3.zero;
            ground.transform.localScale = new Vector3(GroundPlaneScale, 1f, GroundPlaneScale);
            ApplyGroundMaterial(ground);

            // ---- Core Managers ----
            var economy = new GameObject("PlayerEconomy").AddComponent<PlayerEconomy>();
            new GameObject("PathfindingManager").AddComponent<PathfindingManager>();
            new GameObject("MatchManager").AddComponent<MatchManager>();

            var fog = new GameObject("FogOfWarManager").AddComponent<FogOfWarManager>();
            var fogSo = new SerializedObject(fog);
            fogSo.FindProperty("localPlayerId").intValue = 0;
            fogSo.FindProperty("fogEnabled").boolValue = true;
            fogSo.FindProperty("autoFitGround").boolValue = true;
            fogSo.FindProperty("mapHalfExtent").floatValue = MapHalfExtent;
            fogSo.FindProperty("gridResolution").intValue = 128;
            fogSo.ApplyModifiedPropertiesWithoutUndo();

            // ---- 2 Town Centers in Opposite Corners (SW vs NE), both facing inward ----
            var tcGo = (GameObject)PrefabUtility.InstantiatePrefab(tcPrefab);
            tcGo.name = "TownCenter";
            tcGo.transform.position = new Vector3(-TownCenterCornerOffset, 1.5f, -TownCenterCornerOffset);
            tcGo.transform.rotation = Quaternion.Euler(0f, 180f, 0f); // SpawnPoint faces +Z (inward toward map)
            var tc = tcGo.GetComponent<BuildingController>();
            tc.Initialize(tc1, playerId: 0, ownerEconomy: economy, startConstructed: true);

            var enemyTcGo = (GameObject)PrefabUtility.InstantiatePrefab(enemyTcPrefab);
            enemyTcGo.name = "EnemyTownCenter";
            enemyTcGo.transform.position = new Vector3(TownCenterCornerOffset, 1.5f, TownCenterCornerOffset);
            enemyTcGo.transform.rotation = Quaternion.identity; // SpawnPoint faces -Z (inward toward map)
            var enemyTc = enemyTcGo.GetComponent<BuildingController>();
            enemyTc.Initialize(tc1, playerId: 1, ownerEconomy: null, startConstructed: true);

            // ---- Procedural Map Generator (Trees, Iron, and Scarce Contested Gold) ----
            var resourceParent = new GameObject("ResourceNodes").transform;
            var generator = new GameObject("ProceduralMapGenerator").AddComponent<ProceduralMapGenerator>();
            var genSo = new SerializedObject(generator);
            genSo.FindProperty("seed").intValue = 0; // 0 = fresh random seed each build; set a fixed value to lock layout
            genSo.FindProperty("regenerateOnPlay").boolValue = false;
            genSo.FindProperty("mirrorForFairness").boolValue = true;
            genSo.FindProperty("treePrefab").objectReferenceValue = treePrefab;
            genSo.FindProperty("ironVeinPrefab").objectReferenceValue = ironPrefab;
            genSo.FindProperty("goldVeinPrefab").objectReferenceValue = goldPrefab;
            genSo.FindProperty("resourceParent").objectReferenceValue = resourceParent;
            genSo.FindProperty("mapHalfExtent").floatValue = MapHalfExtent;
            genSo.FindProperty("edgeMargin").floatValue = 8f;
            // Iron: abundant across home, expansion, midfield, and outer NW/SE corners (24 total)
            genSo.FindProperty("homeIronPerPlayer").intValue = 4;
            genSo.FindProperty("homeIronMinDist").floatValue = 19f;
            genSo.FindProperty("homeIronMaxDist").floatValue = 34f;
            genSo.FindProperty("expansionIronPerPlayer").intValue = 4;
            genSo.FindProperty("expansionIronMinDist").floatValue = 45f;
            genSo.FindProperty("expansionIronMaxDist").floatValue = 82f;
            genSo.FindProperty("midfieldIronPairs").intValue = 2;
            genSo.FindProperty("cornerIronPairs").intValue = 2;
            genSo.FindProperty("minIronSpacing").floatValue = 12f;
            // Gold: scarcer than Iron (10 total) and strictly far from BOTH Town Centers (center + NW/SE flanks & corners)
            genSo.FindProperty("centralGoldPairs").intValue = 2;
            genSo.FindProperty("flankGoldPairs").intValue = 3;
            genSo.FindProperty("minGoldDistanceFromAnyTC").floatValue = 88f;
            genSo.FindProperty("goldNeutralBandHalfWidth").floatValue = 20f;
            genSo.FindProperty("minGoldSpacing").floatValue = 16f;
            // Trees: 14 starter trees per TC + 7x7 full-square grid forests (~45 lush groves) + 120 scattered trees
            genSo.FindProperty("starterTreesPerTC").intValue = 14;
            genSo.FindProperty("forestGridSize").intValue = 7;
            genSo.FindProperty("treesPerForestMin").intValue = 11;
            genSo.FindProperty("treesPerForestMax").intValue = 16;
            genSo.FindProperty("forestClusterRadius").floatValue = 9.5f;
            genSo.FindProperty("scatteredTreePairs").intValue = 60;
            genSo.ApplyModifiedPropertiesWithoutUndo();

            generator.GenerateMap();
            EditorUtility.SetDirty(generator);

            // ---- Main Camera framed on Player 0's SW Town Center with expanded 240x240 bounds ----
            var cam = Camera.main;
            if (cam != null)
            {
                cam.transform.position = new Vector3(-TownCenterCornerOffset, 24f, -TownCenterCornerOffset - 22f);
                cam.transform.rotation = Quaternion.Euler(50f, 0f, 0f);
                cam.farClipPlane = 400f;

                var camCtrl = cam.GetComponent<RtsCameraController>();
                if (camCtrl == null) camCtrl = cam.gameObject.AddComponent<RtsCameraController>();

                float bound = MapHalfExtent - 2f;
                var camSo = new SerializedObject(camCtrl);
                camSo.FindProperty("panSpeed").floatValue = 32f;
                camSo.FindProperty("mapBoundsMin").vector2Value = new Vector2(-bound, -bound);
                camSo.FindProperty("mapBoundsMax").vector2Value = new Vector2(bound, bound);
                camSo.FindProperty("maxZoomDistance").floatValue = 85f;
                camSo.ApplyModifiedPropertiesWithoutUndo();
            }

            // ---- Unit Selection ----
            var selection = new GameObject("UnitSelection").AddComponent<UnitSelection>();
            var selSo = new SerializedObject(selection);
            selSo.FindProperty("mainCamera").objectReferenceValue = cam;
            selSo.ApplyModifiedPropertiesWithoutUndo();

            // ---- Game HUD / Test Harness (all data files auto-assigned) ----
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

            // ---- Photon Fusion 2 Multiplayer Session, Prefabs & AI Strategic Commander ----
            var netCatalog = MultiplayerSetupTool.SetupPrefabsAndCatalog(updateGameScene: false);
            MultiplayerSetupTool.EnsureSessionInOpenScene(netCatalog);
            MultiplayerSetupTool.EnsureAiCommanderInOpenScene();

            // ---- Save Scene & Register in Build Settings ----
            EditorSceneManager.SaveScene(scene, ScenePath);
            EnsureSceneInBuildSettings(ScenePath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Selection.activeGameObject = generator.gameObject;
            Debug.Log(
                $"[GameSceneBuilder] Procedural Game Scene built at {ScenePath} (240x240 map, seed {generator.LastUsedSeed}). " +
                "Run 'RTS > Regenerate Procedural Map (Current Scene)' anytime for a new layout.");
        }

        [MenuItem("RTS/Regenerate Procedural Map (Current Scene)")]
        public static void RegenerateCurrentSceneMap()
        {
            var generator = Object.FindFirstObjectByType<ProceduralMapGenerator>();
            if (generator == null)
            {
                Debug.LogWarning("[GameSceneBuilder] No ProceduralMapGenerator found in the current scene. Run 'RTS > Build Procedural Game Scene' first.");
                return;
            }

            generator.GenerateMap(overrideSeed: 0);
            EditorUtility.SetDirty(generator);
            EditorSceneManager.MarkSceneDirty(generator.gameObject.scene);
            Debug.Log($"[GameSceneBuilder] Regenerated procedural map with seed {generator.LastUsedSeed}.");
        }

        private static bool HasCoreAssets()
        {
            return AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/TownCenter_T1.asset") != null &&
                   AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/TownCenter.prefab") != null &&
                   AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/EnemyTownCenter.prefab") != null &&
                   AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/Tree.prefab") != null &&
                   AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/IronVein.prefab") != null &&
                   AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/GoldVein.prefab") != null;
        }

        /// <summary>
        /// Loads Assets/Materials/Ground.mat and applies it to the ground plane.
        /// Never overwrites an existing Ground.mat; creates a matte grass-green fallback if missing.
        /// </summary>
        private static void ApplyGroundMaterial(GameObject ground)
        {
            var rend = ground.GetComponent<Renderer>();
            if (rend == null) return;

            string matPath = $"{MaterialDir}/Ground.mat";
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                mat = new Material(shader)
                {
                    color = new Color(0.28f, 0.44f, 0.22f)
                };
                if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.12f);
                if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.12f);
                AssetDatabase.CreateAsset(mat, matPath);
            }

            rend.sharedMaterial = mat;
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

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
#endif
