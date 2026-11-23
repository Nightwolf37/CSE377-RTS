using UnityEngine;

namespace RTS.Pathfinding
{
    /// <summary>
    /// Optional component for any custom scene object (rocks, walls, cliffs, props)
    /// that units should pathfind around. Buildings and ResourceNodes are tracked
    /// automatically by PathfindingManager without needing this component.
    /// </summary>
    public class PathObstacle : MonoBehaviour
    {
        [Tooltip("If true, uses a circular footprint instead of deriving an OBB from colliders.")]
        [SerializeField] private bool useCircleFootprint = false;
        [SerializeField] private float circleRadius = 1.0f;

        public bool UseCircleFootprint => useCircleFootprint;
        public float CircleRadius => circleRadius;

        private void OnEnable()
        {
            PathfindingManager.Instance?.NotifyObstaclesChanged();
        }

        private void OnDisable()
        {
            PathfindingManager.Instance?.NotifyObstaclesChanged();
        }
    }
}
