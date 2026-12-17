namespace NetworkTools.Systems.Tools.Connect {
    using Colossal.Mathematics;

    using Game.Common;
    using Game.Net;
    using Game.Objects;
    using Game.Prefabs;
    using Game.Simulation;
    using Game.Tools;

    using NetworkTools.Systems.Tools.Utils;
    using Unity.Burst;
    using Unity.Collections;
    using Unity.Entities;
    using Unity.Jobs;
    using Unity.Mathematics;

    public partial class NT_ConnectToolSystem {
#if USE_BURST
        [BurstCompile]
#endif
        internal struct CreateDefinitionsJob : IJob {
            [ReadOnly] public required ConnectMode        Mode;
            [ReadOnly] public required ConnectJobConfig   Config;
            [ReadOnly] public required ToolOutputMode     OutputMode;
            [ReadOnly] public required NativeList<Entity> SelectedNodeEntities;
            [ReadOnly] public required Entity             NetPrefabEntity;
            [ReadOnly] public required Entity             NetLanePrefabEntity;

            [ReadOnly] public required ComponentLookup<Node>             NodeLookup;
            [ReadOnly] public required ComponentLookup<PrefabRef>        PrefabRefLookup;
            [ReadOnly] public required ComponentLookup<PseudoRandomSeed> PseudoRandomSeedLookup;
            [ReadOnly] public required BufferLookup<ConnectedEdge>       ConnectedEdgeLookup;
            [ReadOnly] public required ComponentLookup<Edge>             EdgeLookup;
            [ReadOnly] public required ComponentLookup<Curve>            CurveLookup;
            [ReadOnly] public required ComponentLookup<Upgraded>         UpgradedLookup;
            [ReadOnly] public required ComponentLookup<Aggregated>       AggregatedLookup;
            [ReadOnly] public required ComponentLookup<NetGeometryData>  NetGeometryDataLookup;
            [ReadOnly] public required ComponentLookup<PlaceableNetData> PlaceableNetDataLookup;
            [ReadOnly] public required TerrainHeightData                 TerrainHeight;

            public required EntityCommandBuffer ECB;

            public void Execute() {
                // 1. Create data structures
                var curves = new NativeList<EdgeConfig>(64, Allocator.Temp);

                // Resolve all runtime prefab data into a local config copy so generators
                // receive a self-contained snapshot without needing component lookups.
                var config = Config;
                config.NetPrefabEntity = NetPrefabEntity;
                config.NetLanePrefabEntity = NetLanePrefabEntity;

                // Node classification (bridge / cutting / ground) needs the terrain under each node,
                // which only the job has.
                config.Terrain    = TerrainHeight;
                config.HasTerrain = true;
                if (NetGeometryDataLookup.TryGetComponent(NetPrefabEntity, out var netGeom))
                {
                    config.NetWidth = netGeom.m_DefaultWidth;
                    config.ElevationLimit = netGeom.m_ElevationLimit;
                }

                // A network the game keeps above the ground is laid as it is without Tunnel mode.
                if (!PlaceableNetDataLookup.TryGetComponent(NetPrefabEntity, out var placeable)
                    || !TunnelRuns.CanTunnel(placeable)) {
                    config.Tunnel = false;
                }

                // 2. Create definitions
                switch (Mode) {
                    case ConnectMode.SimpleCurve:
                        new SimpleCurveGenerator().GenerateConnection(config, ref curves);
                        break;
                    case ConnectMode.ComplexCurve:
                        new ComplexCurveGenerator().GenerateConnection(config, ref curves);
                        break;
                    case ConnectMode.Loop:
                        new LoopGenerator().GenerateConnection(config, ref curves);
                        break;
                }

                // 3. Output
                if (config.Tunnel) {
                    var split = new NativeList<EdgeConfig>(64, Allocator.Temp);

                    for (var i = 0; i < curves.Length; i++) {
                        TunnelRuns.SplitAtGrade(
                            ref TerrainHeight,
                            curves[i],
                            config.NetWidth * 0.5f,
                            config.ElevationLimit,
                            CoursePosFlags.IsRight,
                            ref split);
                    }

                    Output(split, in config);
                    split.Dispose();
                } else {
                    Output(curves, in config);
                }

                // Cleanup
                curves.Dispose();
            }

            /// <summary>
            ///     Gets a picked node when the given position is on it, flat on the ground.
            /// </summary>
            private Entity PickedNodeAt(int index, float3 position) {
                if (!SelectedNodeEntities.IsCreated || SelectedNodeEntities.Length <= index) {
                    return Entity.Null;
                }

                var nodeEntity = SelectedNodeEntities[index];

                return NodeLookup.TryGetComponent(nodeEntity, out var node)
                       && math.distance(node.m_Position.xz, position.xz) < 0.25f
                           ? nodeEntity
                           : Entity.Null;
            }

            /// <summary>
            ///     Ties an end of the link to what it joins.
            ///     An end on its picked node is tied to that node. One slid off its node along the
            ///     road is tied to the edge it is on, which the game cuts there.
            ///     A loop that comes in along the edge of a road ends out on that edge, where its arc
            ///     touches it: that end is tied to the road beside it, node or edge, and takes the
            ///     height the road has there, while its curve stays out on the edge.
            /// </summary>
            /// <param name="curve">The first or the last curve of the link.</param>
            /// <param name="atStart">True for the start of the first curve, false for the end of the last.</param>
            /// <param name="config">The job configuration.</param>
            private void TieEnd(ref EdgeConfig curve, bool atStart, in ConnectJobConfig config) {
                var index      = atStart ? 0 : 1;
                var anchorEdge = atStart ? config.StartAnchorEdge : config.EndAnchorEdge;
                var anchorAt   = atStart ? config.StartAnchorPosition : config.EndAnchorPosition;
                var anchor     = atStart ? config.StartPosition : config.EndPosition;
                var merge      = atStart ? config.StartMergeOffset : config.EndMergeOffset;
                var end        = atStart ? curve.Bezier.a : curve.Bezier.d;
                var entity     = Entity.Null;
                var split      = 0f;
                var place      = end;

                if (Mode == ConnectMode.Loop && math.lengthsq(merge.xz) > 0.01f) {
                    // The middle of the road beside where the arc touches its edge
                    var beside = end - new float3(merge.x, 0f, merge.z);

                    if (!TryFindOnRoad(index, anchorEdge, beside, out entity, out split, out place)) {
                        return;
                    }

                    // The arc was laid at the height of the node: move its end to the road's own
                    var rise = place.y - end.y;
                    if (atStart) {
                        curve.Bezier.a.y += rise;
                        curve.Bezier.b.y += rise;
                    } else {
                        curve.Bezier.d.y += rise;
                        curve.Bezier.c.y += rise;
                    }
                } else if (anchorEdge != Entity.Null
                           && CurveLookup.HasComponent(anchorEdge)
                           && math.distance(anchor.xz, end.xz) < 0.25f) {
                    entity = anchorEdge;
                    split  = anchorAt;
                } else {
                    entity = PickedNodeAt(index, end);
                }

                if (atStart) {
                    curve.StartNodeEntity    = entity;
                    curve.StartSplitPosition = split;
                    curve.StartNodePosition  = place;
                } else {
                    curve.EndNodeEntity    = entity;
                    curve.EndSplitPosition = split;
                    curve.EndNodePosition  = place;
                }
            }

            /// <summary>
            ///     Finds the place on the road at a picked node that is closest to a position: on the
            ///     edge the end was slid onto, or on the edges that leave the node. A place at an end
            ///     of an edge is the node there.
            /// </summary>
            private bool TryFindOnRoad(
                int        index,
                Entity     anchorEdge,
                float3     position,
                out Entity entity,
                out float  split,
                out float3 place) {
                const float kOnNode = 0.03f;

                entity = Entity.Null;
                split  = 0f;
                place  = position;

                if (!SelectedNodeEntities.IsCreated || SelectedNodeEntities.Length <= index) {
                    return false;
                }

                var nodeEntity   = SelectedNodeEntities[index];
                var bestEdge     = Entity.Null;
                var bestAt       = 0f;
                var bestDistance = float.MaxValue;

                if (anchorEdge != Entity.Null && CurveLookup.TryGetComponent(anchorEdge, out var anchorCurve)) {
                    bestDistance = MathUtils.Distance(anchorCurve.m_Bezier.xz, position.xz, out bestAt);
                    bestEdge     = anchorEdge;
                } else if (ConnectedEdgeLookup.TryGetBuffer(nodeEntity, out var connectedEdges)) {
                    for (var i = 0; i < connectedEdges.Length; i++) {
                        var edgeEntity = connectedEdges[i].m_Edge;

                        if (!EdgeLookup.TryGetComponent(edgeEntity, out var candidate)
                            || !CurveLookup.TryGetComponent(edgeEntity, out var candidateCurve)
                            || (candidate.m_Start == nodeEntity) == (candidate.m_End == nodeEntity)) {
                            continue;
                        }

                        var distance = MathUtils.Distance(candidateCurve.m_Bezier.xz, position.xz, out var t);
                        if (distance < bestDistance) {
                            bestDistance = distance;
                            bestEdge     = edgeEntity;
                            bestAt       = t;
                        }
                    }
                }

                if (bestEdge == Entity.Null || !EdgeLookup.TryGetComponent(bestEdge, out var edge)) {
                    return false;
                }

                var curve = CurveLookup[bestEdge];

                if (bestAt <= kOnNode || bestAt >= 1f - kOnNode) {
                    entity = bestAt <= kOnNode ? edge.m_Start : edge.m_End;
                    place  = NodeLookup.TryGetComponent(entity, out var node)
                        ? node.m_Position
                        : MathUtils.Position(curve.m_Bezier, bestAt <= kOnNode ? 0f : 1f);
                    return true;
                }

                entity = bestEdge;
                split  = bestAt;
                place  = MathUtils.Position(curve.m_Bezier, bestAt);
                return true;
            }

            private void Output(NativeList<EdgeConfig> curves, in ConnectJobConfig config) {
                // Output selected edges
                for (var i = 0; i < curves.Length; i++)
                {
                    var curve = curves[i];
                    // Connect generators leave node positions at the bezier endpoints.
                    curve.StartNodePosition = curve.Bezier.a;
                    curve.EndNodePosition   = curve.Bezier.d;
                    curve.StartNodeRotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(curve.Bezier));
                    curve.EndNodeRotation   = NetUtils.GetNodeRotation(MathUtils.EndTangent(curve.Bezier));

                    // The two ends of the link are tied to what they join, so the game joins them
                    // there instead of looking for a node of the same place and height.
                    if ((curve.StartNodeFlags & CoursePosFlags.IsFirst) != 0) {
                        TieEnd(ref curve, true, in config);
                    }

                    if ((curve.EndNodeFlags & CoursePosFlags.IsLast) != 0) {
                        TieEnd(ref curve, false, in config);
                    }

                    NetCourseEmitter.EmitPreview(ref ECB, in curve, CreationFlags.SubElevation);
                }
            }
        }
    }
}
