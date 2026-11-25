using System.Collections.Generic;
using UnityEngine;
using RTS.Buildings;
using RTS.Core;
using RTS.Networking;
using RTS.Pathfinding;
using RTS.Units;

namespace RTS.Construction
{
    /// <summary>
    /// Construction queue. Every building under construction is a job (in the order it was placed).
    /// - Free (idle) workers are dispatched automatically: nearest first, up to 4 per building.
    /// - A worker only speeds a building up once it has ARRIVED and is working on it.
    /// - Speed = 0.25 per working worker: 4 = normal time, 2 = twice as long, 1 = four times, 0 = stalled.
    /// - Automatically detects unreachable buildings (both at placement and if walled off later),
    ///   releases any assigned workers so they never get stuck, and exposes <see cref="IsBuildingUnreachable"/>
    ///   so the UI displays a warning above the building.
    /// </summary>
    public class BuildingQueueManager : MonoBehaviour
    {
        public const int MaxWorkersPerBuilding = 4;
        public const float SpeedPerWorker = 0.25f;
        private const float DispatchInterval = 0.25f;
        private const float ReachabilityCheckInterval = 0.5f;

        public static BuildingQueueManager Instance { get; private set; }

        public static BuildingQueueManager GetOrCreate()
        {
            if (Instance == null)
                Instance = FindFirstObjectByType<BuildingQueueManager>();
            if (Instance == null)
                Instance = new GameObject("BuildingQueueManager").AddComponent<BuildingQueueManager>();
            return Instance;
        }

        public class BuildingJob
        {
            public BuildingController Building;
            /// <summary>Workers sent to this building (walking there or already working).</summary>
            public readonly List<WorkerController> Assigned = new List<WorkerController>();
            /// <summary>Workers standing at the building and actually building.</summary>
            public readonly HashSet<WorkerController> Working = new HashSet<WorkerController>();
            /// <summary>True when no worker can pathfind within build range of this site.</summary>
            public bool IsUnreachable;

            public int AssignedCount => Assigned.Count;
            public int WorkingCount => Working.Count;
            public float Speed => Working.Count * SpeedPerWorker;
        }

        private readonly List<BuildingJob> jobs = new List<BuildingJob>();
        private float dispatchTimer;
        private float reachabilityTimer;
        private int lastCheckedObstacleVersion = -1;

        /// <summary>Read-only view of the jobs, for UI / debugging.</summary>
        public IReadOnlyList<BuildingJob> Jobs => jobs;

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
        }

        /// <summary>Queue a freshly placed building and immediately evaluate its reachability.</summary>
        public void AddJob(BuildingController building)
        {
            if (building == null || FindJob(building) != null) return;

            var job = new BuildingJob { Building = building };
            jobs.Add(job);
            UpdateJobReachability(job);
            dispatchTimer = DispatchInterval; // dispatch workers on the next frame
        }

        /// <summary>Send a worker to a building (construction or upgrade). Fails if finished, unreachable, or already has 4 workers.</summary>
        public bool Join(BuildingController building, WorkerController worker)
        {
            var job = FindJob(building);
            if (job == null || !building.NeedsBuilderWork) return false;
            if (job.Assigned.Contains(worker)) return true;
            if (job.AssignedCount >= MaxWorkersPerBuilding) return false;

            if (worker != null)
            {
                var pf = PathfindingManager.GetOrCreate();
                if (!pf.CanWorkerReachBuilding(worker.transform.position, building, worker.AgentRadius, worker.BuildRange))
                {
                    UpdateJobReachability(job);
                    return false;
                }
            }

            job.IsUnreachable = false;
            job.Assigned.Add(worker);
            return true;
        }

        /// <summary>The worker reached the building (or stopped being there).</summary>
        public void SetWorking(BuildingController building, WorkerController worker, bool working)
        {
            var job = FindJob(building);
            if (job == null || !job.Assigned.Contains(worker)) return;

            if (working) job.Working.Add(worker);
            else job.Working.Remove(worker);
        }

        /// <summary>The worker is done with / was pulled off this building.</summary>
        public void Leave(BuildingController building, WorkerController worker)
        {
            var job = FindJob(building);
            if (job == null) return;

            job.Assigned.Remove(worker);
            job.Working.Remove(worker);
        }

        public int GetAssignedCount(BuildingController b)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative && b != null)
                return b.NetworkAssignedBuilders;
            return FindJob(b)?.AssignedCount ?? 0;
        }

        public int GetWorkingCount(BuildingController b)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative && b != null)
                return b.NetworkWorkingBuilders;
            return FindJob(b)?.WorkingCount ?? 0;
        }

        public bool IsBuildingUnreachable(BuildingController b)
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative && b != null)
                return b.NetworkIsUnreachable;
            return FindJob(b)?.IsUnreachable ?? false;
        }

        private void Update()
        {
            if (RtsNetworkContext.IsMultiplayerActive && !RtsNetworkContext.IsAuthoritative) return;
            for (int i = jobs.Count - 1; i >= 0; i--)
            {
                var job = jobs[i];
                if (job.Building == null || !job.Building.IsAlive || !job.Building.NeedsBuilderWork)
                {
                    jobs.RemoveAt(i); // workers notice this themselves and go idle
                    continue;
                }

                job.Assigned.RemoveAll(w => w == null);
                job.Working.RemoveWhere(w => w == null);

                // AddWorkProgress advances initial construction or an active upgrade
                if (job.Speed > 0f) job.Building.AddWorkProgress(job.Speed * Time.deltaTime);
            }

            // Re-evaluate reachability immediately whenever any obstacle changes (e.g. a surrounding
            // house finishes construction and seals off this site), or periodically as a safety net.
            var pf = PathfindingManager.Instance;
            int currentObsVersion = pf != null ? pf.ObstacleVersion : -1;
            reachabilityTimer += Time.deltaTime;
            if (jobs.Count > 0 && (currentObsVersion != lastCheckedObstacleVersion || reachabilityTimer >= ReachabilityCheckInterval))
            {
                lastCheckedObstacleVersion = currentObsVersion;
                reachabilityTimer = 0f;
                RefreshAllJobReachability();
            }

            dispatchTimer += Time.deltaTime;
            if (dispatchTimer >= DispatchInterval)
            {
                dispatchTimer = 0f;
                DispatchFreeWorkers();
            }
        }

        private void RefreshAllJobReachability()
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                UpdateJobReachability(jobs[i]);
            }
        }

        private void UpdateJobReachability(BuildingJob job)
        {
            if (job == null || job.Building == null || !job.Building.NeedsBuilderWork) return;

            var pf = PathfindingManager.GetOrCreate();
            bool reachable = pf.IsBuildingReachableByWorkers(job.Building);
            job.IsUnreachable = !reachable;

            if (job.IsUnreachable && job.Assigned.Count > 0)
            {
                // Release all workers currently trying to reach this now-unreachable site
                var toRelease = new List<WorkerController>(job.Assigned);
                for (int i = 0; i < toRelease.Count; i++)
                {
                    if (toRelease[i] != null)
                    {
                        toRelease[i].AbandonUnreachableBuilding(job.Building);
                    }
                }
                job.Assigned.Clear();
                job.Working.Clear();
            }
        }

        /// <summary>Fill every reachable job up to 4 workers using the nearest free workers. Oldest job gets first pick.</summary>
        private void DispatchFreeWorkers()
        {
            bool anyNeed = false;
            foreach (var job in jobs)
                if (!job.IsUnreachable && job.AssignedCount < MaxWorkersPerBuilding) { anyNeed = true; break; }
            if (!anyNeed) return;

            var workers = EntityRegistry.AllWorkers;

            foreach (var job in jobs)
            {
                if (job.IsUnreachable) continue;

                int need = MaxWorkersPerBuilding - job.AssignedCount;
                if (need <= 0) continue;

                Vector3 site = job.Building.transform.position;
                int siteOwner = job.Building.OwnerPlayerId;
                var free = new List<WorkerController>();
                for (int i = 0; i < workers.Count; i++)
                {
                    var w = workers[i];
                    if (w != null && w.IsFree && w.BelongsTo(siteOwner)) free.Add(w);
                }

                free.Sort((a, b) =>
                    (a.transform.position - site).sqrMagnitude.CompareTo((b.transform.position - site).sqrMagnitude));

                for (int i = 0; i < free.Count && need > 0; i++)
                {
                    // AssignToBuild checks reachability and marks the worker non-free
                    if (free[i].AssignToBuild(job.Building)) need--;
                }
            }
        }

        private BuildingJob FindJob(BuildingController building)
        {
            return jobs.Find(j => j.Building == building);
        }
    }
}
