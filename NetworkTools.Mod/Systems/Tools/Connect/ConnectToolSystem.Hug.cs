// Added in an unofficial, AI-generated fork of NetworkTools. Licensed under the MIT license of
// the original project, see LICENSE.txt.

namespace NetworkTools.Systems.Tools.Connect {
    using System.Collections.Generic;

    using Colossal.Mathematics;

    using Game.Common;
    using Game.Net;
    using Game.Tools;

    using Unity.Collections;
    using Unity.Entities;
    using Unity.Mathematics;

    /// <summary>
    ///     Hugging: the direct ramp flattens itself just far enough to pass the roads lying in the
    ///     corner between its two ends.
    /// </summary>
    public partial class NT_ConnectToolSystem {
        /// <summary>Free strip kept between the ramp and a road it passes, in meters.</summary>
        private const float kHugGap = 2f;

        /// <summary>Points along the roads around the link: x, z, and half the road's width.</summary>
        private readonly List<float3> m_HugObstacles = new();

        private bool m_HugObstaclesValid;

        /// <summary>Radius the two bends of a hugging ramp keep where the ends leave room for it.</summary>
        private const float kHugBend = 35f;

        private float4x4 m_HugKey;
        private float2   m_HugResult;
        private bool     m_HugResultValid;

        /// <summary>
        ///     The job's configuration, with the radius and the flattening worked out when hugging
        ///     is on.
        /// </summary>
        internal ConnectJobConfig BuildHuggingJobConfig() {
            var config = BuildJobConfig();

            if (!LoopHug.Value
                || Mode.Value != ConnectMode.Loop
                || config.Shape != LoopShape.Orthogonal
                || Phase != OperationPhase.Ready) {
                return config;
            }

            if (!m_HugObstaclesValid) {
                CollectHugObstacles(in config);
                m_HugResultValid = false;
            }

            var key = new float4x4(
                new float4(config.StartPosition + config.StartMergeOffset, config.LoopRadiusFactor),
                new float4(config.EndPosition + config.EndMergeOffset, config.LoopOval),
                new float4(config.StartDirection, config.LoopFlatten),
                new float4(config.EndDirection, GetLoopWidth()));

            if (!m_HugResultValid || !key.Equals(m_HugKey)) {
                m_HugKey         = key;
                m_HugResult      = FindHug(config);
                m_HugResultValid = true;
            }

            config.LoopRadiusFactor = m_HugResult.x;
            config.LoopFlatten      = m_HugResult.y;
            return config;
        }

        /// <summary>
        ///     Samples the roads around the two ends.
        /// </summary>
        private void CollectHugObstacles(in ConnectJobConfig config) {
            m_HugObstacles.Clear();
            m_HugObstaclesValid = true;

            var middle = (config.StartPosition.xz + config.EndPosition.xz) * 0.5f;
            var reach  = math.distance(config.StartPosition.xz, config.EndPosition.xz) + 200f;

            var entities = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<Edge, Curve, Road>()
                .WithNone<Temp, Deleted>()
                .Build(EntityManager)
                .ToEntityArray(Allocator.Temp);

            for (var i = 0; i < entities.Length; i++) {
                var curve = EntityManager.GetComponentData<Curve>(entities[i]);

                if (math.distance(curve.m_Bezier.a.xz, middle) > reach + curve.m_Length) {
                    continue;
                }

                var width = GetNetWidth(entities[i]);
                if (width <= 0f) {
                    continue;
                }

                var steps = math.clamp((int)math.ceil(curve.m_Length / 6f), 2, 32);
                for (var s = 0; s <= steps; s++) {
                    var point = MathUtils.Position(curve.m_Bezier, (float)s / steps);
                    m_HugObstacles.Add(new float3(point.x, point.z, width * 0.5f));
                }
            }

            entities.Dispose();
        }

        /// <summary>
        ///     Finds the radius factor and the flattening with which the ramp passes every road in
        ///     its corner: the radius it has if that will do, else the next larger one that does,
        ///     and with it the least flattening. Gives what comes closest when nothing passes.
        /// </summary>
        private float2 FindHug(ConnectJobConfig config) {
            var manual     = new float2(config.LoopRadiusFactor, config.LoopFlatten);
            var best       = manual;
            var bestMargin = float.MinValue;
            var found      = false;
            var path       = new NativeList<float2>(128, Allocator.Temp);
            var inCorner   = new NativeList<float3>(64, Allocator.Temp);

            // First with bends that stay easy to drive, then with any
            for (var pass = 0; pass < 2 && !found; pass++) {
                for (var grow = 0; grow <= 20 && !found; grow++) {
                    var factor = math.lerp(manual.x, 1f, grow / 20f);

                    config.LoopRadiusFactor = factor;
                    config.LoopFlatten      = 0f;
                    if (!LoopGenerator.TrySolve(in config, out var solution)
                        || solution.Kind != LoopGenerator.LoopKind.Single
                        || math.abs(solution.Sweep) > math.PI * 0.95f) {
                        continue;
                    }

                    if (!TryGetCornerRoads(config, in solution, ref path, ref inCorner)) {
                        continue;
                    }

                    if (inCorner.Length == 0) {
                        // Nothing in the way: the ramp stays as it was set
                        if (grow == 0) {
                            best  = manual;
                            found = true;
                        }

                        continue;
                    }

                    var limit = pass == 0
                        ? math.clamp(1f - kHugBend / solution.Radius, 0f, LoopFlatten.Max)
                        : LoopFlatten.Max;

                    for (var step = 0; step <= 19; step++) {
                        var flatten = math.min(step * 0.05f, limit);

                        config.LoopFlatten = flatten;
                        path.Clear();
                        if (!LoopGenerator.TryGetPlanPath(in config, in solution, ref path, out var corner)) {
                            break;
                        }

                        var margin = float.MaxValue;
                        for (var i = 0; i < inCorner.Length; i++) {
                            var distance = DistanceToPath(path, inCorner[i].xy);
                            var signed   = IsInside(corner, path, inCorner[i].xy) ? distance : -distance;
                            margin = math.min(margin, signed - inCorner[i].z);
                        }

                        if (margin > bestMargin) {
                            bestMargin = margin;
                            best       = new float2(factor, flatten);
                        }

                        if (margin >= 0f) {
                            found = true;
                            break;
                        }

                        if (flatten >= limit) {
                            break;
                        }
                    }
                }
            }

            path.Dispose();
            inCorner.Dispose();
            return best;
        }

        /// <summary>
        ///     Gathers the road points in the corner between the two ends: everything the flattest
        ///     ramp of this radius would still enclose, less the two roads it joins.
        /// </summary>
        private bool TryGetCornerRoads(
            ConnectJobConfig config, in LoopGenerator.LoopSolution solution,
            ref NativeList<float2> path, ref NativeList<float3> inCorner) {
            path.Clear();
            inCorner.Clear();

            config.LoopFlatten = LoopFlatten.Max;
            if (!LoopGenerator.TryGetPlanPath(in config, in solution, ref path, out var corner)) {
                return false;
            }

            var a        = config.StartPosition.xz + config.StartMergeOffset.xz;
            var u        = math.normalizesafe(config.StartDirection.xz);
            var b        = config.EndPosition.xz + config.EndMergeOffset.xz;
            var v        = math.normalizesafe(-config.EndDirection.xz);
            var loopHalf = GetLoopWidth() * 0.5f;

            for (var i = 0; i < m_HugObstacles.Count; i++) {
                var obstacle = m_HugObstacles[i];
                var point    = obstacle.xy;

                // The two roads the ramp joins, and whatever runs into them alongside
                var onRoad = obstacle.z * 2f + 1f;
                if (math.abs(Cross(point - a, u)) < onRoad || math.abs(Cross(point - b, v)) < onRoad) {
                    continue;
                }

                if (IsInside(corner, path, point)) {
                    inCorner.Add(new float3(point, obstacle.z + loopHalf + kHugGap));
                }
            }

            return true;
        }

        private static float Cross(float2 p, float2 q) {
            return p.x * q.y - p.y * q.x;
        }

        /// <summary>
        ///     Whether a point lies in the area between the corner and the path.
        /// </summary>
        private static bool IsInside(float2 corner, NativeList<float2> path, float2 point) {
            var inside = false;
            var count  = path.Length + 1;

            for (int i = 0, j = count - 1; i < count; j = i++) {
                var p = i < path.Length ? path[i] : corner;
                var q = j < path.Length ? path[j] : corner;

                if ((p.y > point.y) != (q.y > point.y)
                    && point.x < (q.x - p.x) * (point.y - p.y) / (q.y - p.y) + p.x) {
                    inside = !inside;
                }
            }

            return inside;
        }

        private static float DistanceToPath(NativeList<float2> path, float2 point) {
            var best = float.MaxValue;

            for (var i = 1; i < path.Length; i++) {
                var from   = path[i - 1];
                var along  = path[i] - from;
                var length = math.lengthsq(along);
                var t      = length > 1e-6f ? math.saturate(math.dot(point - from, along) / length) : 0f;
                best = math.min(best, math.distancesq(point, from + along * t));
            }

            return math.sqrt(best);
        }
    }
}
