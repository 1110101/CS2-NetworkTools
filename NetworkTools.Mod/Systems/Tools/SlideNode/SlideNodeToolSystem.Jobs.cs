// Added in an unofficial, AI-generated fork of CS2-NetworkTools. MIT license, see LICENSE.txt.

namespace NetworkTools.Systems.Tools {
    using Colossal.Mathematics;
    using Game.Common;
    using Game.Net;
    using Game.Prefabs;
    using Game.Tools;
    using NetworkTools.Systems.Tools.RoadShape;
    using Unity.Burst;
    using Unity.Collections;
    using Unity.Entities;
    using Unity.Jobs;
    using Unity.Mathematics;

    public partial class NT_SlideNodeToolSystem {
        /// <summary>
        ///     Previews or applies a slide: the node at its new position and its two edges on
        ///     their new curves. The curves are given as the edges store them, not path-ordered.
        /// </summary>
#if USE_BURST
        [BurstCompile]
#endif
        private struct SlideNodeJob : IJob {
            public required            Entity                            NodeEntity;
            public required            float3                            NodePosition;
            public required            Entity                            EdgeBefore;
            public required            Bezier4x3                         CurveBefore;
            public required            Entity                            EdgeAfter;
            public required            Bezier4x3                         CurveAfter;
            [ReadOnly] public required ComponentLookup<Node>             NodeLookup;
            [ReadOnly] public required ComponentLookup<Edge>             EdgeLookup;
            [ReadOnly] public required ComponentLookup<Upgraded>         UpgradedLookup;
            [ReadOnly] public required ComponentLookup<Elevation>        ElevationLookup;
            [ReadOnly] public required ComponentLookup<Aggregated>       AggregatedLookup;
            [ReadOnly] public required ComponentLookup<PrefabRef>        PrefabRefLookup;
            [ReadOnly] public required ComponentLookup<PseudoRandomSeed> PseudoRandomSeedLookup;
            public required            ToolOutputMode                    OutputMode;
            public required            EntityCommandBuffer               ECB;

            public void Execute() {
                if (!EdgeLookup.TryGetComponent(EdgeBefore, out var before)
                    || !EdgeLookup.TryGetComponent(EdgeAfter, out var after)
                    || !NodeLookup.TryGetComponent(NodeEntity, out var node)) {
                    return;
                }

                if (OutputMode == ToolOutputMode.Preview) {
                    OutputPreviewEdge(EdgeBefore, before, CurveBefore);
                    OutputPreviewEdge(EdgeAfter, after, CurveAfter);
                    return;
                }

                OutputApplyEdge(EdgeBefore, before, CurveBefore);
                OutputApplyEdge(EdgeAfter, after, CurveAfter);

                node.m_Position = NodePosition;
                ECB.SetComponent(NodeEntity, node);
                MarkUpdated(NodeEntity);
            }

            /// <summary>
            ///     Writes an edge's new curve in place, and marks what hangs on it as updated.
            /// </summary>
            private void OutputApplyEdge(Entity edgeEntity, Edge edge, Bezier4x3 curve) {
                ECB.SetComponent(
                    edgeEntity,
                    new Curve {
                        m_Bezier = curve,
                        m_Length = MathUtils.Length(curve),
                    });
                MarkUpdated(edgeEntity);

                // The node at the other end redraws its side of the edge
                MarkUpdated(edge.m_Start == NodeEntity ? edge.m_End : edge.m_Start);

                if (AggregatedLookup.TryGetComponent(edgeEntity, out var aggregated)) {
                    MarkUpdated(aggregated.m_Aggregate);
                }
            }

            /// <summary>
            ///     Lays the definition that redraws an edge on its new curve.
            ///     The end at the sliding node is free, the other one stays on its node.
            /// </summary>
            private void OutputPreviewEdge(Entity edgeEntity, Edge edge, Bezier4x3 curve) {
                var definitionEntity = ECB.CreateEntity();

                var creationDefinition = new CreationDefinition {
                    m_Original = edgeEntity,
                    m_Flags    = CreationFlags.Recreate | CreationFlags.Parent,
                };

                if (PrefabRefLookup.TryGetComponent(edgeEntity, out var prefabRef)) {
                    creationDefinition.m_Prefab = prefabRef;
                }

                if (PseudoRandomSeedLookup.TryGetComponent(edgeEntity, out var seed)) {
                    creationDefinition.m_RandomSeed = seed.m_Seed;
                }

                ECB.AddComponent(definitionEntity, creationDefinition);
                ECB.AddComponent<Updated>(definitionEntity);

                var slidesAtStart = edge.m_Start == NodeEntity;
                var composition   = GetNetworkComposition(edgeEntity);
                var startFlags    = CoursePosFlags.FreeHeight | CoursePosFlags.IsGrid | CoursePosFlags.IsRight;
                var endFlags      = CoursePosFlags.FreeHeight | CoursePosFlags.IsGrid | CoursePosFlags.IsRight;

                if (composition == NetworkComposition.Elevated) {
                    startFlags |= CoursePosFlags.ForceElevatedEdge | CoursePosFlags.ForceElevatedNode;
                    endFlags   |= CoursePosFlags.ForceElevatedEdge | CoursePosFlags.ForceElevatedNode;
                }

                // The course runs from the node that stays to the one that slides
                if (slidesAtStart) {
                    endFlags   |= CoursePosFlags.IsFirst;
                    startFlags |= CoursePosFlags.IsLast;
                } else {
                    startFlags |= CoursePosFlags.IsFirst;
                    endFlags   |= CoursePosFlags.IsLast;
                }

                // The elevations the edge and its nodes store: Apply keeps those, so the preview
                // gets the same ground, elevated and tunnel pieces as the result
                var startElevation  = float2.zero;
                var endElevation    = float2.zero;
                var courseElevation = float2.zero;

                if (ElevationLookup.TryGetComponent(edge.m_Start, out var atStart)) {
                    startElevation = atStart.m_Elevation;
                }

                if (ElevationLookup.TryGetComponent(edge.m_End, out var atEnd)) {
                    endElevation = atEnd.m_Elevation;
                }

                if (ElevationLookup.TryGetComponent(edgeEntity, out var atEdge)) {
                    courseElevation = atEdge.m_Elevation;
                }

                var netCourse = new NetCourse {
                    m_Curve      = curve,
                    m_Length     = MathUtils.Length(curve),
                    m_FixedIndex = -1,
                    m_Elevation  = courseElevation,
                    m_StartPosition = new CoursePos {
                        m_Entity        = slidesAtStart ? Entity.Null : edge.m_Start,
                        m_Position      = curve.a,
                        m_Rotation      = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve)),
                        m_CourseDelta   = 0,
                        m_Elevation     = startElevation,
                        m_Flags         = startFlags,
                        m_ParentMesh    = -1,
                        m_SplitPosition = 0,
                    },
                    m_EndPosition = new CoursePos {
                        m_Entity        = slidesAtStart ? edge.m_End : Entity.Null,
                        m_Position      = curve.d,
                        m_Rotation      = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve)),
                        m_CourseDelta   = 1,
                        m_Elevation     = endElevation,
                        m_Flags         = endFlags,
                        m_ParentMesh    = -1,
                        m_SplitPosition = 0,
                    },
                };

                ApplyComposition(ref netCourse, composition);

                ECB.AddComponent(definitionEntity, netCourse);
            }

            /// <summary>
            ///     Holds a course to what its edge is: on the ground, elevated or a tunnel.
            /// </summary>
            private static void ApplyComposition(ref NetCourse netCourse, NetworkComposition composition) {
                switch (composition) {
                    case NetworkComposition.Ground:
                        netCourse.m_Elevation                 = SlopeUtils.ForceGroundElevation;
                        netCourse.m_StartPosition.m_Elevation = SlopeUtils.ForceGroundElevation;
                        netCourse.m_EndPosition.m_Elevation   = SlopeUtils.ForceGroundElevation;
                        break;

                    case NetworkComposition.Tunnel:
                        netCourse.m_Elevation                 = math.min(netCourse.m_Elevation, SlopeUtils.TunnelThreshold);
                        netCourse.m_StartPosition.m_Elevation = math.min(netCourse.m_StartPosition.m_Elevation, SlopeUtils.TunnelThreshold);
                        netCourse.m_EndPosition.m_Elevation   = math.min(netCourse.m_EndPosition.m_Elevation, SlopeUtils.TunnelThreshold);
                        break;

                    case NetworkComposition.Elevated:
                        netCourse.m_Elevation                 = math.max(netCourse.m_Elevation, SlopeUtils.ElevatedThreshold);
                        netCourse.m_StartPosition.m_Elevation = math.max(netCourse.m_StartPosition.m_Elevation, SlopeUtils.ElevatedThreshold);
                        netCourse.m_EndPosition.m_Elevation   = math.max(netCourse.m_EndPosition.m_Elevation, SlopeUtils.ElevatedThreshold);
                        break;
                }
            }

            /// <summary>
            ///     Gets what an edge is from its Upgraded component.
            /// </summary>
            private NetworkComposition GetNetworkComposition(Entity entity) {
                if (!UpgradedLookup.TryGetComponent(entity, out var upgraded)) {
                    return NetworkComposition.None;
                }

                if ((upgraded.m_Flags.m_General & CompositionFlags.General.Elevated) != 0) {
                    return NetworkComposition.Elevated;
                }

                if ((upgraded.m_Flags.m_General & CompositionFlags.General.Tunnel) != 0) {
                    return NetworkComposition.Tunnel;
                }

                return NetworkComposition.Ground;
            }

            private void MarkUpdated(Entity entity) {
                ECB.AddComponent<Updated>(entity);
                ECB.AddComponent<BatchesUpdated>(entity);
            }
        }
    }
}
