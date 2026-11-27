#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using Fusion;
using Fusion.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using RTS.AI;
using RTS.Data;
using RTS.Networking;

namespace RTS.EditorTools
{
    /// <summary>
    /// One-click (and automatic first-time) setup tool for Photon Fusion 2 multiplayer:
    /// 1. Adds NetworkObject + NetworkTransform + NetworkUnitSync to all Unit prefabs.
    /// 2. Adds NetworkObject + NetworkBuildingSync to all Building prefabs.
    /// 3. Creates NetworkMatchController.prefab and NetworkPlayerState.prefab under Assets/Prefabs/Networking/.
    /// 4. Creates Assets/Resources/RtsNetworkCatalog.asset with all UnitData, BuildingData, and core Fusion prefabs.
    /// 5. Rebuilds Fusion's NetworkProjectConfig Prefab Table so every prefab is spawnable via Runner.Spawn.
    /// 6. Ensures RtsNetworkSession exists in GameScene.unity.
    /// </summary>
    public static class MultiplayerSetupTool
    {
        private const string PrefabDir = "Assets/Prefabs";
        private const string NetPrefabDir = "Assets/Prefabs/Networking";
        private const string DataDir = "Assets/Data";
        private const string ResourcesDir = "Assets/Resources";
        private const string CatalogPath = "Assets/Resources/RtsNetworkCatalog.asset";
        private const string GameScenePath = "Assets/Scenes/GameScene.unity";

        private static readonly string[] UnitPrefabNames =
        {
            "Worker", "Swordsman", "Archer", "Spearman", "Cavalry", "Catapult", "Trebuchet"
        };

        private static readonly string[] BuildingPrefabNames =
        {
            "TownCenter", "EnemyTownCenter", "TownCenter_T2",
            "House", "Farm", "Barracks", "Barracks_T2", "Stables", "Engineer"
        };

        private static readonly string[] UnitDataNames =
        {
            "Worker", "Swordsman", "Archer", "Spearman", "Cavalry", "Catapult", "Trebuchet"
        };

        private static readonly string[] BuildingDataNames =
        {
            "TownCenter_T1", "TownCenter_T2", "House", "Farm",
            "Barracks", "Barracks_T2", "Stables", "Engineer"
        };

        [InitializeOnLoadMethod]
        private static void AutoSetupOnceIfMissing()
        {
            if (Application.isPlaying || Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess())
                return;

            EditorApplication.delayCall += () =>
            {
                if (Application.isPlaying || FusionMppm.Status == FusionMppmStatus.VirtualInstance) return;
                if (AssetDatabase.LoadAssetAtPath<RtsNetworkCatalog>(CatalogPath) == null)
                {
                    Debug.Log("[MultiplayerSetupTool] First-time Photon Fusion multiplayer setup running automatically...");
                    SetupPrefabsAndCatalog(updateGameScene: false);
                }
            };
        }

        [MenuItem("RTS/Setup Photon Fusion Multiplayer (Prefabs & Scene)")]
        public static void SetupAllFromMenu()
        {
            SetupPrefabsAndCatalog(updateGameScene: true);
        }

        public static RtsNetworkCatalog SetupPrefabsAndCatalog(bool updateGameScene)
        {
            EnsureFolder(NetPrefabDir);
            EnsureFolder(ResourcesDir);

            // 1. Configure Unit prefabs with NetworkObject + NetworkTransform + NetworkUnitSync
            int unitsConfigured = 0;
            foreach (string name in UnitPrefabNames)
            {
                string path = $"{PrefabDir}/{name}.prefab";
                if (ConfigureUnitPrefab(path)) unitsConfigured++;
            }

            // 2. Configure Building prefabs with NetworkObject + NetworkBuildingSync
            int buildingsConfigured = 0;
            foreach (string name in BuildingPrefabNames)
            {
                string path = $"{PrefabDir}/{name}.prefab";
                if (ConfigureBuildingPrefab(path)) buildingsConfigured++;
            }

            // 3. Create / update core Fusion networking prefabs
            GameObject matchControllerPrefab = EnsureCoreNetworkPrefab<NetworkMatchController>(
                $"{NetPrefabDir}/NetworkMatchController.prefab", "NetworkMatchController");
            GameObject playerStatePrefab = EnsureCoreNetworkPrefab<NetworkPlayerState>(
                $"{NetPrefabDir}/NetworkPlayerState.prefab", "NetworkPlayerState");

            // 4. Create / update RtsNetworkCatalog in Assets/Resources/
            RtsNetworkCatalog catalog = AssetDatabase.LoadAssetAtPath<RtsNetworkCatalog>(CatalogPath);
            if (catalog == null)
            {
                catalog = ScriptableObject.CreateInstance<RtsNetworkCatalog>();
                AssetDatabase.CreateAsset(catalog, CatalogPath);
            }

            catalog.MatchControllerPrefab = matchControllerPrefab;
            catalog.PlayerStatePrefab = playerStatePrefab;
            catalog.TownCenterP0Prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/TownCenter.prefab");
            catalog.TownCenterP1Prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{PrefabDir}/EnemyTownCenter.prefab");

            var units = new List<UnitData>();
            foreach (string uName in UnitDataNames)
            {
                var u = AssetDatabase.LoadAssetAtPath<UnitData>($"{DataDir}/{uName}.asset");
                if (u != null) units.Add(u);
            }
            catalog.Units = units.ToArray();

            var buildings = new List<BuildingData>();
            foreach (string bName in BuildingDataNames)
            {
                var b = AssetDatabase.LoadAssetAtPath<BuildingData>($"{DataDir}/{bName}.asset");
                if (b != null) buildings.Add(b);
            }
            catalog.Buildings = buildings.ToArray();

            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // 5. Rebuild Photon Fusion's Prefab Table so Runner.Spawn recognizes every prefab
            NetworkProjectConfigUtilities.RebuildPrefabTable();

            // 6. Wire RtsNetworkSession in active scene / GameScene.unity
            if (updateGameScene)
            {
                WireSessionInGameScene(catalog);
            }
            else
            {
                WireSessionInActiveSceneIfGameScene(catalog);
            }

            Debug.Log(
                $"[MultiplayerSetupTool] Setup complete! Configured {unitsConfigured} unit prefabs, " +
                $"{buildingsConfigured} building prefabs, RtsNetworkCatalog ({catalog.Units.Length} units, {catalog.Buildings.Length} buildings), " +
                "and rebuilt Photon Fusion Prefab Table.");

            return catalog;
        }

        private static bool ConfigureUnitPrefab(string prefabPath)
        {
            if (!File.Exists(prefabPath)) return false;

            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            if (root == null) return false;

            try
            {
                bool changed = false;
                if (root.GetComponent<NetworkObject>() == null)
                {
                    root.AddComponent<NetworkObject>();
                    changed = true;
                }
                if (root.GetComponent<NetworkTransform>() == null)
                {
                    root.AddComponent<NetworkTransform>();
                    changed = true;
                }
                if (root.GetComponent<NetworkUnitSync>() == null)
                {
                    root.AddComponent<NetworkUnitSync>();
                    changed = true;
                }

                if (changed)
                {
                    PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                }
                return true;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static bool ConfigureBuildingPrefab(string prefabPath)
        {
            if (!File.Exists(prefabPath)) return false;

            GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
            if (root == null) return false;

            try
            {
                bool changed = false;
                if (root.GetComponent<NetworkObject>() == null)
                {
                    root.AddComponent<NetworkObject>();
                    changed = true;
                }
                if (root.GetComponent<NetworkBuildingSync>() == null)
                {
                    root.AddComponent<NetworkBuildingSync>();
                    changed = true;
                }

                if (changed)
                {
                    PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                }
                return true;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static GameObject EnsureCoreNetworkPrefab<TBehaviour>(string prefabPath, string objectName)
            where TBehaviour : NetworkBehaviour
        {
            var existing = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (existing != null)
            {
                GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
                try
                {
                    bool changed = false;
                    if (root.GetComponent<NetworkObject>() == null) { root.AddComponent<NetworkObject>(); changed = true; }
                    if (root.GetComponent<TBehaviour>() == null) { root.AddComponent<TBehaviour>(); changed = true; }
                    if (changed) PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }
                return AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            }

            var temp = new GameObject(objectName);
            temp.AddComponent<NetworkObject>();
            temp.AddComponent<TBehaviour>();
            var saved = PrefabUtility.SaveAsPrefabAsset(temp, prefabPath);
            Object.DestroyImmediate(temp);
            return saved;
        }

        private static void WireSessionInActiveSceneIfGameScene(RtsNetworkCatalog catalog)
        {
            var active = EditorSceneManager.GetActiveScene();
            if (!active.IsValid() || active.path != GameScenePath) return;

            EnsureSessionInOpenScene(catalog);
            EnsureAiCommanderInOpenScene();
            EditorSceneManager.MarkSceneDirty(active);
        }

        private static void WireSessionInGameScene(RtsNetworkCatalog catalog)
        {
            var active = EditorSceneManager.GetActiveScene();
            if (active.IsValid() && active.path == GameScenePath)
            {
                EnsureSessionInOpenScene(catalog);
                EnsureAiCommanderInOpenScene();
                EditorSceneManager.SaveScene(active);
                return;
            }

            if (!File.Exists(GameScenePath)) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            var scene = EditorSceneManager.OpenScene(GameScenePath, OpenSceneMode.Single);
            EnsureSessionInOpenScene(catalog);
            EnsureAiCommanderInOpenScene();
            EditorSceneManager.SaveScene(scene);
        }

        public static RtsNetworkSession EnsureSessionInOpenScene(RtsNetworkCatalog catalog)
        {
            var session = Object.FindFirstObjectByType<RtsNetworkSession>();
            if (session == null)
            {
                session = new GameObject("RtsNetworkSession").AddComponent<RtsNetworkSession>();
            }

            var so = new SerializedObject(session);
            so.FindProperty("catalog").objectReferenceValue = catalog;
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(session);
            return session;
        }

        /// <summary>
        /// Ensures UnityAiBridgeServer and AiCommanderPanel exist in the open scene (with inspector toggles
        /// so the game still runs cleanly even when the Python AI backend is offline).
        /// </summary>
        public static GameObject EnsureAiCommanderInOpenScene()
        {
            var panel = Object.FindFirstObjectByType<AiCommanderPanel>();
            var bridge = Object.FindFirstObjectByType<UnityAiBridgeServer>();

            GameObject host = panel != null
                ? panel.gameObject
                : (bridge != null ? bridge.gameObject : new GameObject("AiCommanderSystem"));

            if (bridge == null)
            {
                bridge = host.AddComponent<UnityAiBridgeServer>();
            }
            if (panel == null)
            {
                panel = host.AddComponent<AiCommanderPanel>();
            }

            EditorUtility.SetDirty(bridge);
            EditorUtility.SetDirty(panel);
            return host;
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
#endif
