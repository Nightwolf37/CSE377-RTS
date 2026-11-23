using System.Collections.Generic;
using UnityEngine;

namespace RTS.Pathfinding
{
    public enum ObstacleShape2D
    {
        Box,
        Circle
    }

    /// <summary>
    /// Continuous 2D (XZ-plane) footprint of an obstacle used by Visibility Graph A*.
    /// Supports arbitrarily rotated boxes (OBBs) for buildings and circles for trees/nodes/units.
    /// </summary>
    public readonly struct PathObstacle2D
    {
        public readonly int OwnerId;
        public readonly ObstacleShape2D Shape;
        public readonly Vector2 Center;
        public readonly Vector2 AxisX;    // Unit local X axis in XZ plane (for Box)
        public readonly Vector2 AxisZ;    // Unit local Z axis in XZ plane (for Box)
        public readonly Vector2 HalfSize; // Uninflated half-extents (for Box)
        public readonly float Radius;     // Uninflated radius (for Circle)

        // Octagon vertex direction vectors (unit circle, 8 directions)
        private static readonly Vector2[] CircleDirs = CreateCircleDirections(8);
        private static readonly float OctagonCircumscale = 1f / Mathf.Cos(Mathf.PI / 8f);

        private PathObstacle2D(
            int ownerId,
            ObstacleShape2D shape,
            Vector2 center,
            Vector2 axisX,
            Vector2 axisZ,
            Vector2 halfSize,
            float radius)
        {
            OwnerId = ownerId;
            Shape = shape;
            Center = center;
            AxisX = axisX;
            AxisZ = axisZ;
            HalfSize = halfSize;
            Radius = radius;
        }

        public static PathObstacle2D CreateBox(int ownerId, Vector2 center, Vector2 axisX, Vector2 axisZ, Vector2 halfSize)
        {
            Vector2 ax = axisX.sqrMagnitude > 1e-6f ? axisX.normalized : Vector2.right;
            Vector2 az = axisZ.sqrMagnitude > 1e-6f ? axisZ.normalized : new Vector2(-ax.y, ax.x);
            return new PathObstacle2D(
                ownerId,
                ObstacleShape2D.Box,
                center,
                ax,
                az,
                new Vector2(Mathf.Max(0.05f, halfSize.x), Mathf.Max(0.05f, halfSize.y)),
                0f);
        }

        public static PathObstacle2D CreateCircle(int ownerId, Vector2 center, float radius)
        {
            return new PathObstacle2D(
                ownerId,
                ObstacleShape2D.Circle,
                center,
                Vector2.right,
                Vector2.up,
                Vector2.zero,
                Mathf.Max(0.05f, radius));
        }

        /// <summary>Compute the world XZ axis-aligned bounding box of this obstacle inflated by <paramref name="inflate"/>.</summary>
        public void GetInflatedAabb(float inflate, out float minX, out float maxX, out float minZ, out float maxZ)
        {
            if (Shape == ObstacleShape2D.Circle)
            {
                float r = Radius + inflate;
                minX = Center.x - r;
                maxX = Center.x + r;
                minZ = Center.y - r;
                maxZ = Center.y + r;
            }
            else
            {
                float hx = HalfSize.x + inflate;
                float hz = HalfSize.y + inflate;
                float ex = Mathf.Abs(AxisX.x) * hx + Mathf.Abs(AxisZ.x) * hz;
                float ez = Mathf.Abs(AxisX.y) * hx + Mathf.Abs(AxisZ.y) * hz;
                minX = Center.x - ex;
                maxX = Center.x + ex;
                minZ = Center.y - ez;
                maxZ = Center.y + ez;
            }
        }

        /// <summary>Returns true if <paramref name="point"/> lies strictly inside the inflated obstacle.</summary>
        public bool ContainsPoint(Vector2 point, float inflate)
        {
            Vector2 rel = point - Center;
            if (Shape == ObstacleShape2D.Circle)
            {
                float r = Radius + inflate;
                return rel.sqrMagnitude < r * r;
            }

            float lx = Vector2.Dot(rel, AxisX);
            float lz = Vector2.Dot(rel, AxisZ);
            float hx = HalfSize.x + inflate;
            float hz = HalfSize.y + inflate;
            return Mathf.Abs(lx) < hx && Mathf.Abs(lz) < hz;
        }

        /// <summary>
        /// Returns true if the line segment [a, b] intersects the inflated obstacle interior.
        /// Uses exact closest-point check for circles and local-frame slab test for OBBs.
        /// </summary>
        public bool SegmentIntersects(Vector2 a, Vector2 b, float inflate)
        {
            if (Shape == ObstacleShape2D.Circle)
            {
                return SegmentIntersectsCircle(a, b, Center, Radius + inflate);
            }

            return SegmentIntersectsObb(a, b, inflate);
        }

        private static bool SegmentIntersectsCircle(Vector2 a, Vector2 b, Vector2 center, float radius)
        {
            Vector2 ab = b - a;
            Vector2 ac = center - a;
            float abLenSq = ab.sqrMagnitude;
            float rSq = radius * radius;

            if (abLenSq < 1e-10f)
            {
                return ac.sqrMagnitude < rSq;
            }

            float t = Mathf.Clamp01(Vector2.Dot(ac, ab) / abLenSq);
            Vector2 closest = a + ab * t;
            return (closest - center).sqrMagnitude < rSq;
        }

        private bool SegmentIntersectsObb(Vector2 a, Vector2 b, float inflate)
        {
            Vector2 relA = a - Center;
            Vector2 relB = b - Center;

            float ax = Vector2.Dot(relA, AxisX);
            float az = Vector2.Dot(relA, AxisZ);
            float bx = Vector2.Dot(relB, AxisX);
            float bz = Vector2.Dot(relB, AxisZ);

            float dx = bx - ax;
            float dz = bz - az;

            float hx = HalfSize.x + inflate;
            float hz = HalfSize.y + inflate;

            float tMin = 0f;
            float tMax = 1f;

            // X slab
            if (Mathf.Abs(dx) < 1e-8f)
            {
                if (ax <= -hx || ax >= hx) return false;
            }
            else
            {
                float invD = 1f / dx;
                float t1 = (-hx - ax) * invD;
                float t2 = (hx - ax) * invD;
                if (t1 > t2) { float tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin >= tMax) return false;
            }

            // Z slab
            if (Mathf.Abs(dz) < 1e-8f)
            {
                if (az <= -hz || az >= hz) return false;
            }
            else
            {
                float invD = 1f / dz;
                float t1 = (-hz - az) * invD;
                float t2 = (hz - az) * invD;
                if (t1 > t2) { float tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin >= tMax) return false;
            }

            // Require strict interior penetration (tMax > tMin)
            return tMax > tMin;
        }

        /// <summary>
        /// Appends the visibility graph corner vertices for this obstacle.
        /// Placed slightly outside the blocking radius so tangent edges never falsely self-intersect.
        /// </summary>
        public void AppendGraphVertices(float vertexInflate, List<Vector2> output)
        {
            if (Shape == ObstacleShape2D.Circle)
            {
                // Circumscribed octagon so adjacent edges stay strictly outside the blocking circle
                float r = (Radius + vertexInflate) * OctagonCircumscale;
                for (int i = 0; i < CircleDirs.Length; i++)
                {
                    output.Add(Center + CircleDirs[i] * r);
                }
                return;
            }

            float hx = HalfSize.x + vertexInflate;
            float hz = HalfSize.y + vertexInflate;
            Vector2 ex = AxisX * hx;
            Vector2 ez = AxisZ * hz;

            output.Add(Center + ex + ez);
            output.Add(Center - ex + ez);
            output.Add(Center - ex - ez);
            output.Add(Center + ex - ez);
        }

        /// <summary>
        /// Appends approach points around the obstacle perimeter (corners + edge midpoints)
        /// for units walking up to interact with this obstacle (e.g. cut tree, build house, deposit at TC).
        /// </summary>
        public void AppendApproachPoints(float approachInflate, List<Vector2> output)
        {
            if (Shape == ObstacleShape2D.Circle)
            {
                float r = Radius + approachInflate;
                for (int i = 0; i < CircleDirs.Length; i++)
                {
                    output.Add(Center + CircleDirs[i] * r);
                }
                return;
            }

            float hx = HalfSize.x + approachInflate;
            float hz = HalfSize.y + approachInflate;
            Vector2 ex = AxisX * hx;
            Vector2 ez = AxisZ * hz;

            // 4 edge midpoints (closest points to each face)
            output.Add(Center + ex);
            output.Add(Center - ex);
            output.Add(Center + ez);
            output.Add(Center - ez);

            // Near-corner face points: lie flush on the inflated faces (distance = approachInflate,
            // NOT sqrt(2) * approachInflate like diagonal corners!) so workers approaching from
            // any corner always land comfortably within dropoffRange / buildRange.
            Vector2 nearCornerX = AxisX * HalfSize.x;
            Vector2 nearCornerZ = AxisZ * HalfSize.y;

            output.Add(Center + ex + nearCornerZ);
            output.Add(Center + ex - nearCornerZ);
            output.Add(Center - ex + nearCornerZ);
            output.Add(Center - ex - nearCornerZ);

            output.Add(Center + ez + nearCornerX);
            output.Add(Center + ez - nearCornerX);
            output.Add(Center - ez + nearCornerX);
            output.Add(Center - ez - nearCornerX);

            // For larger buildings (e.g. Town Center), also add quarter-face points
            if (HalfSize.x > 0.8f)
            {
                Vector2 halfEx = AxisX * (HalfSize.x * 0.5f);
                output.Add(Center + ez + halfEx);
                output.Add(Center + ez - halfEx);
                output.Add(Center - ez + halfEx);
                output.Add(Center - ez - halfEx);
            }
            if (HalfSize.y > 0.8f)
            {
                Vector2 halfEz = AxisZ * (HalfSize.y * 0.5f);
                output.Add(Center + ex + halfEz);
                output.Add(Center + ex - halfEz);
                output.Add(Center - ex + halfEz);
                output.Add(Center - ex - halfEz);
            }
        }

        /// <summary>
        /// Returns the closest approach point on this obstacle's inflated faces to <paramref name="point"/>
        /// whose Euclidean distance to the obstacle's real surface is exactly <paramref name="approachInflate"/>
        /// (never sqrt(2) * approachInflate at box corners).
        /// </summary>
        public Vector2 ClosestApproachPoint(Vector2 point, float approachInflate)
        {
            if (Shape == ObstacleShape2D.Circle)
            {
                return ClosestPointOnBoundary(point, approachInflate);
            }

            Vector2 rel = point - Center;
            float lx = Vector2.Dot(rel, AxisX);
            float lz = Vector2.Dot(rel, AxisZ);
            float hx = HalfSize.x + approachInflate;
            float hz = HalfSize.y + approachInflate;

            // If approaching diagonally from a corner quadrant, snap onto the nearer face edge
            // so distance to the building surface is exactly approachInflate (not sqrt(2) * approachInflate).
            if (Mathf.Abs(lx) > HalfSize.x && Mathf.Abs(lz) > HalfSize.y)
            {
                float overX = Mathf.Abs(lx) - HalfSize.x;
                float overZ = Mathf.Abs(lz) - HalfSize.y;
                if (overX >= overZ)
                {
                    lx = lx >= 0f ? hx : -hx;
                    lz = Mathf.Clamp(lz, -HalfSize.y, HalfSize.y);
                }
                else
                {
                    lx = Mathf.Clamp(lx, -HalfSize.x, HalfSize.x);
                    lz = lz >= 0f ? hz : -hz;
                }
                return Center + AxisX * lx + AxisZ * lz;
            }

            return ClosestPointOnBoundary(point, approachInflate);
        }

        /// <summary>
        /// Returns the closest point on the inflated boundary of this obstacle to <paramref name="point"/>.
        /// If <paramref name="point"/> is inside, pushes it out along the shortest axis/radial vector.
        /// </summary>
        public Vector2 ClosestPointOnBoundary(Vector2 point, float boundaryInflate)
        {
            Vector2 rel = point - Center;

            if (Shape == ObstacleShape2D.Circle)
            {
                float r = Radius + boundaryInflate;
                float len = rel.magnitude;
                if (len < 1e-5f) return Center + Vector2.right * r;
                return Center + (rel / len) * r;
            }

            float lx = Vector2.Dot(rel, AxisX);
            float lz = Vector2.Dot(rel, AxisZ);
            float hx = HalfSize.x + boundaryInflate;
            float hz = HalfSize.y + boundaryInflate;

            if (Mathf.Abs(lx) < hx && Mathf.Abs(lz) < hz)
            {
                // Inside: push out to the nearest face
                float dx = hx - Mathf.Abs(lx);
                float dz = hz - Mathf.Abs(lz);
                if (dx < dz)
                {
                    lx = lx >= 0f ? hx : -hx;
                }
                else
                {
                    lz = lz >= 0f ? hz : -hz;
                }
            }
            else
            {
                // Outside: clamp to the inflated box surface
                lx = Mathf.Clamp(lx, -hx, hx);
                lz = Mathf.Clamp(lz, -hz, hz);
            }

            return Center + AxisX * lx + AxisZ * lz;
        }

        /// <summary>Horizontal distance from <paramref name="point"/> to the uninflated obstacle surface (0 if inside).</summary>
        public float DistanceToSurface(Vector2 point)
        {
            Vector2 rel = point - Center;
            if (Shape == ObstacleShape2D.Circle)
            {
                return Mathf.Max(0f, rel.magnitude - Radius);
            }

            float lx = Mathf.Abs(Vector2.Dot(rel, AxisX)) - HalfSize.x;
            float lz = Mathf.Abs(Vector2.Dot(rel, AxisZ)) - HalfSize.y;
            float ox = Mathf.Max(0f, lx);
            float oz = Mathf.Max(0f, lz);
            return Mathf.Sqrt(ox * ox + oz * oz);
        }

        private static Vector2[] CreateCircleDirections(int count)
        {
            var dirs = new Vector2[count];
            float step = Mathf.PI * 2f / count;
            for (int i = 0; i < count; i++)
            {
                float angle = i * step;
                dirs[i] = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
            }
            return dirs;
        }
    }
}
