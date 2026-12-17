namespace NetworkTools.Systems.Tools.Connect {
    using Colossal.Entities;
    using Colossal.Mathematics;

    using Game.Net;
    using Game.Prefabs;
    using NetworkTools.Components.Tools;
    using NetworkTools.Systems.Tools.Parameters;
    using Unity.Collections;
    using Unity.Entities;
    using Unity.Mathematics;

    /// <summary>
    ///     Lifecycle and config initialization for <see cref="NT_ConnectToolSystem"/>.
    /// </summary>
    public partial class NT_ConnectToolSystem {
        /// <inheritdoc />
        public bool HasToolComponent(PrefabBase prefab) {
            return m_PrefabSystem.HasComponent<NT_ConnectTool>(prefab);
        }

        private void InitializeParameters() {
            m_Log.Debug($"InitializeParameters: Initializing {Mode.Value}");

            if (Phase != OperationPhase.Ready) {
                return;
            }

            var startNodeEntity     = m_SelectedNodes[0];
            var endNodeEntity       = m_SelectedNodes[1];
            var startNode           = EntityManager.GetComponentData<Node>(startNodeEntity);
            var endNode             = EntityManager.GetComponentData<Node>(endNodeEntity);
            var startConnectedEdges = EntityManager.GetBuffer<ConnectedEdge>(startNodeEntity, true);
            var endConnectedEdges   = EntityManager.GetBuffer<ConnectedEdge>(endNodeEntity, true);
            var startPosition       = startNode.m_Position;
            var endPosition         = endNode.m_Position;

            m_HugObstaclesValid = false;

            // Both ends of a loop start on their nodes
            m_LoopStartAnchor = Entity.Null;
            m_LoopEndAnchor   = Entity.Null;

            StartPosition.Value  = startPosition;
            EndPosition.Value    = endPosition;
            StartDirection.Value = ComputeNodeDirection(startNodeEntity, startConnectedEdges, startPosition, endPosition);
            EndDirection.Value   = ComputeNodeDirection(endNodeEntity, endConnectedEdges, endPosition, startPosition);

            switch (Mode.Value) {
                case ConnectMode.SimpleCurve:  SimpleCurveGenerator.Initialize(this);  break;
                case ConnectMode.ComplexCurve: ComplexCurveGenerator.Initialize(this); break;
                case ConnectMode.Loop:
                    LoopGenerator.Initialize(this);
                    LoopStartPoint.Value = startPosition;
                    LoopEndPoint.Value   = endPosition;
                    PickLoopDirections();
                    break;
            }

            RebuildHandlesForActiveMode();
        }

        /// <summary>
        ///     Angle, in degrees, by which the link is turned off a road where it does not run in
        ///     along the road's edge: the corner shape, and a road no wider than the link itself.
        /// </summary>
        private const float kNarrowRoadAngle = 15f;

        /// <summary>
        ///     How far down an end's direction, in meters, its merge point handle is shown while
        ///     that end leaves its node straight.
        /// </summary>
        private const float kMinMergeLength = 16f;

        /// <summary>
        ///     One way for the loop to leave or reach a node.
        /// </summary>
        private struct LoopEnd {
            /// <summary>Direction the link has at the node, as the start and end directions are.</summary>
            public float3 Direction;

            /// <summary>The road the end follows, or zero for the direction of the other modes.</summary>
            public float3 Road;

            /// <summary>Where the loop is solved from, relative to the node: zero, or out on the edge of the road.</summary>
            public float3 Merge;

            /// <summary>Side of the road the loop has to keep to: 1 left, -1 right, 0 either.</summary>
            public float Side;
        }

        /// <summary>
        ///     Picks how the loop leaves the start node and reaches the end node.
        ///     A node on a road is left the way a ramp leaves it. The 270 degree loop runs in along
        ///     the edge of the road, on either side of it, and a short curve takes it into the node.
        ///     The corner, and a loop on a road no wider than itself, leave the road at a small
        ///     angle instead. The way the other modes leave a node is tried as well.
        ///     A pair fits when the shape can be built with it and the loop keeps to its side of each
        ///     road it follows. Of the pairs that fit, those that follow the roads come first, then
        ///     the one whose arc comes closest to the two nodes: for two nodes around a crossing,
        ///     the loop in the corner between them.
        /// </summary>
        internal void PickLoopDirections() {
            if (!m_SelectedNodes.IsCreated || m_SelectedNodes.Length < 2) {
                return;
            }

            var startNode     = m_SelectedNodes[0];
            var endNode       = m_SelectedNodes[1];
            var startPosition = StartPosition.Value;
            var endPosition   = EndPosition.Value;

            var bestStart = new LoopEnd {
                Direction = DefaultLoopDirection(startNode, m_LoopStartAnchor, m_LoopStartAnchorPosition, startPosition, endPosition),
            };
            var bestEnd = new LoopEnd {
                Direction = DefaultLoopDirection(endNode, m_LoopEndAnchor, m_LoopEndAnchorPosition, endPosition, startPosition),
            };
            var bestFactor = 0.5f;
            var bestRadius = 0f;
            var onRoad     = false;
            var shape      = LoopShapeMode.Value;

            m_LoopStartMerge = float3.zero;
            m_LoopEndMerge   = float3.zero;

            // The two shapes for parallel roads are told by where the roads end, as before
            if (shape == LoopShape.Orthogonal || shape == LoopShape.Crossing) {
                var starts = new NativeList<LoopEnd>(8, Allocator.Temp) { bestStart };
                var ends   = new NativeList<LoopEnd>(8, Allocator.Temp) { bestEnd };
                var width  = GetLoopWidth();

                // A loop runs in along the edges of the two roads. A corner between two nodes has
                // no room for that: the run along each edge would take up most of its radius.
                var alongEdge = shape == LoopShape.Crossing;
                AddRoadEnds(startNode, m_LoopStartAnchor, m_LoopStartAnchorPosition, width, alongEdge, ref starts);
                AddRoadEnds(endNode, m_LoopEndAnchor, m_LoopEndAnchorPosition, width, alongEdge, ref ends);

                var config       = BuildJobConfig();
                config.MergeEndsFree = false;
                var bestRun      = float.MaxValue;
                var bestDefaults = int.MaxValue;

                for (var i = 0; i < starts.Length; i++) {
                    for (var j = 0; j < ends.Length; j++) {
                        config.StartDirection   = starts[i].Direction;
                        config.StartMergeOffset = starts[i].Merge;
                        config.EndDirection     = ends[j].Direction;
                        config.EndMergeOffset   = ends[j].Merge;

                        // A default direction counts against a pair where a road could be followed
                        var defaults = (i == 0 && starts.Length > 1 ? 1 : 0) + (j == 0 && ends.Length > 1 ? 1 : 0);

                        // The straight runs are shortest at one end of the radius range: the
                        // tightest arc for a loop, the widest for a corner
                        for (var factor = 0f; factor <= 1f; factor += 1f) {
                            config.LoopRadiusFactor = factor;

                            if (!LoopGenerator.TrySolve(in config, out var solution)
                                || solution.Kind != LoopGenerator.LoopKind.Single
                                || !KeepsToOneSide(starts[i], startPosition, in solution)
                                || !KeepsToOneSide(ends[j], endPosition, in solution)) {
                                continue;
                            }

                            var run = solution.StartOffset + solution.EndOffset;
                            if (defaults < bestDefaults || (defaults == bestDefaults && run < bestRun - 0.5f)) {
                                bestDefaults = defaults;
                                bestRun      = run;
                                bestStart    = starts[i];
                                bestEnd      = ends[j];
                                bestFactor   = factor;
                                bestRadius   = solution.Radius;
                                onRoad       = i > 0 || j > 0;
                            }
                        }
                    }
                }

                starts.Dispose();
                ends.Dispose();
            }

            m_LoopStartMerge = bestStart.Merge;
            m_LoopEndMerge   = bestEnd.Merge;
            StartDirection.SetValue(bestStart.Direction, ChangeOrigin.Dependency);
            EndDirection.SetValue(bestEnd.Direction, ChangeOrigin.Dependency);

            // On a road, start from the arc that stays closest to the two nodes. With ends that
            // may touch their roads anywhere the radius runs over a wider range: find that arc's
            // place in it, so the knob can make the loop smaller as well as larger.
            if (onRoad && TryGetLoopRadiusRange(out var smallest, out var largest)) {
                bestFactor = math.saturate((bestRadius - smallest) / (largest - smallest));
            }

            LoopRadiusFactor.SetValue(onRoad ? bestFactor : 0.5f, ChangeOrigin.Dependency);
            ShowLoopRadius();

            PlaceLoopMergePoint(true);
            PlaceLoopMergePoint(false);
        }

        /// <summary>
        ///     Gets the radii the loop's arc can have with its two ends as they are.
        /// </summary>
        private bool TryGetLoopRadiusRange(out float smallest, out float largest) {
            smallest = 0f;
            largest  = 0f;

            var config = BuildJobConfig();

            if (!LoopGenerator.TrySolve(in config, out var solution)
                || solution.Kind != LoopGenerator.LoopKind.Single
                || solution.RadiusMax - solution.RadiusMin < 0.5f) {
                return false;
            }

            smallest = solution.RadiusMin;
            largest  = solution.RadiusMax;
            return true;
        }

        /// <summary>
        ///     Shows the radius the loop has in the radius field.
        /// </summary>
        private void ShowLoopRadius() {
            if (m_SyncingLoopRadius || Mode.Value != ConnectMode.Loop) {
                return;
            }

            var config = BuildJobConfig();

            if (!LoopGenerator.TrySolve(in config, out var solution)) {
                return;
            }

            m_SyncingLoopRadius = true;
            LoopRadius.SetValue(math.clamp(solution.Radius, LoopRadius.Min, LoopRadius.Max), ChangeOrigin.Dependency);
            m_SyncingLoopRadius = false;
        }

        /// <summary>
        ///     Gives the loop the radius typed into the radius field, as far as its ends allow.
        /// </summary>
        private void ApplyLoopRadius() {
            if (m_SyncingLoopRadius
                || Phase != OperationPhase.Ready
                || Mode.Value != ConnectMode.Loop
                || !TryGetLoopRadiusRange(out var smallest, out var largest)) {
                return;
            }

            m_SyncingLoopRadius = true;
            LoopRadiusFactor.SetValue(
                math.saturate((LoopRadius.Value - smallest) / (largest - smallest)),
                ChangeOrigin.Code);
            m_SyncingLoopRadius = false;

            // What the ends allowed is what the field shows
            ShowLoopRadius();
        }

        /// <summary>
        ///     Puts the handle of a merge point where the loop comes off the road at that end, or a
        ///     little way down the end's direction when it leaves its node straight.
        /// </summary>
        private void PlaceLoopMergePoint(bool atStart) {
            var position  = atStart ? StartPosition.Value : EndPosition.Value;
            var merge     = atStart ? m_LoopStartMerge : m_LoopEndMerge;
            var direction = atStart ? StartDirection.Value : EndDirection.Value;

            if (math.lengthsq(merge.xz) < 0.01f) {
                direction.y = 0f;
                merge       = math.normalizesafe(direction) * kMinMergeLength;
            }

            (atStart ? LoopStartMergePoint : LoopEndMergePoint).SetValue(position + merge, ChangeOrigin.Dependency);
        }

        /// <summary>
        ///     Takes a merge point the player has dragged: the loop is solved from there, along the
        ///     road at that end that runs most nearly the way the point lies from it.
        /// </summary>
        private void OnLoopMergeDragged(bool atStart, ChangeOrigin origin) {
            if (origin != ChangeOrigin.Handle || Phase != OperationPhase.Ready || Mode.Value != ConnectMode.Loop
                || !m_SelectedNodes.IsCreated || m_SelectedNodes.Length < 2) {
                return;
            }

            var point    = atStart ? LoopStartMergePoint : LoopEndMergePoint;
            var position = atStart ? StartPosition.Value : EndPosition.Value;
            var merge    = point.Value - position;
            merge.y = 0f;

            if (math.lengthsq(merge) < 1f) {
                return;
            }

            // The roads at this end, each as a pair of candidates
            var ends = new NativeList<LoopEnd>(8, Allocator.Temp);
            AddRoadEnds(
                m_SelectedNodes[atStart ? 0 : 1],
                atStart ? m_LoopStartAnchor : m_LoopEndAnchor,
                atStart ? m_LoopStartAnchorPosition : m_LoopEndAnchorPosition,
                GetLoopWidth(),
                true,
                ref ends);

            var toward    = math.normalize(merge);
            var direction = toward;
            var best      = 0f;

            for (var i = 0; i < ends.Length; i++) {
                var along = math.dot(ends[i].Road, toward);
                if (along > best) {
                    best      = along;
                    direction = ends[i].Road;
                }
            }

            ends.Dispose();

            if (atStart) {
                m_LoopStartMerge = merge;
                StartDirection.SetValue(direction, ChangeOrigin.Code);
            } else {
                m_LoopEndMerge = merge;
                EndDirection.SetValue(direction, ChangeOrigin.Code);
            }

            SyncHandlesFor(LoopRadiusFactor);
            m_UpdateNeeded = true;
        }

        /// <summary>
        ///     Checks that a solved loop keeps to its side of the road an end follows: it leaves to
        ///     the side its centre is on, and no point of its arc comes back across the road.
        ///     An end that follows no road passes.
        /// </summary>
        private static bool KeepsToOneSide(
            in LoopEnd                    end,
            float3                        node,
            in LoopGenerator.LoopSolution solution) {
            if (math.lengthsq(end.Road) < 0.5f) {
                return true;
            }

            var along = math.normalize(end.Road.xz);
            var side  = math.sign(Side(along, node.xz, solution.Center));

            if (side == 0f) {
                return true;
            }

            if (end.Side != 0f && end.Side != side) {
                return false;
            }

            if (((along.x * end.Direction.z) - (along.y * end.Direction.x)) * side < -0.01f) {
                return false;
            }

            const int   kSamples   = 16;
            const float kTolerance = 0.75f;
            var theta0 = math.atan2(solution.ArcStart.y - solution.Center.y, solution.ArcStart.x - solution.Center.x);

            for (var k = 0; k <= kSamples; k++) {
                var theta = theta0 + (solution.Sweep * k / kSamples);
                var point = solution.Center + (solution.Radius * new float2(math.cos(theta), math.sin(theta)));

                if (Side(along, node.xz, point) * side < -kTolerance) {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        ///     Signed distance of a point from the line through <paramref name="origin" /> along
        ///     <paramref name="along" />, positive to its left.
        /// </summary>
        private static float Side(float2 along, float2 origin, float2 point) {
            return (along.x * (point.y - origin.y)) - (along.y * (point.x - origin.x));
        }

        /// <summary>
        ///     Adds the ways the loop can follow the roads at a node. For each road that leaves the
        ///     node, when the loop is to run in along the edge and the road is wider than the loop:
        ///     along the road's edge, to its left and to its right. Otherwise: off the road by a
        ///     small angle, to either side.
        ///     A dead end has none to add: it is left the way its road was going.
        /// </summary>
        private void AddRoadEnds(
            Entity                  nodeEntity,
            Entity                  anchorEdge,
            float                   anchorPosition,
            float                   loopWidth,
            bool                    alongEdge,
            ref NativeList<LoopEnd> ends) {
            // An end slid onto an edge has that edge's road, both ways from where it is
            if (anchorEdge != Entity.Null) {
                if (TryGetFlatTangent(anchorEdge, anchorPosition, out var tangent)) {
                    AddRoadEnd(tangent, anchorEdge, loopWidth, alongEdge, ref ends);
                    AddRoadEnd(-tangent, anchorEdge, loopWidth, alongEdge, ref ends);
                }

                return;
            }

            if (!EntityManager.TryGetBuffer<ConnectedEdge>(nodeEntity, true, out var connectedEdges)
                || connectedEdges.Length < 2) {
                return;
            }

            for (var i = 0; i < connectedEdges.Length; i++) {
                var edgeEntity = connectedEdges[i].m_Edge;

                if (TryGetLeavingDirection(nodeEntity, edgeEntity, out var road)) {
                    AddRoadEnd(road, edgeEntity, loopWidth, alongEdge, ref ends);
                }
            }
        }

        /// <summary>
        ///     Adds the two ways the loop can follow one road: to its left and to its right.
        /// </summary>
        private void AddRoadEnd(float3 road, Entity edgeEntity, float loopWidth, bool alongEdge, ref NativeList<LoopEnd> ends) {
            // How far out from the middle of the road the loop's curve starts: a quarter of its
            // own width inside the road's edge, so that it grows out of the outer lane
            var roadWidth = GetNetWidth(edgeEntity);
            var out_      = (roadWidth * 0.5f) - (loopWidth * 0.25f);
            var left      = new float3(-road.z, 0f, road.x);

            if (alongEdge && roadWidth - loopWidth >= 2f) {
                ends.Add(new LoopEnd { Direction = road, Road = road, Merge = left * out_, Side = 1f });
                ends.Add(new LoopEnd { Direction = road, Road = road, Merge = -left * out_, Side = -1f });
                return;
            }

            var angle = math.radians(kNarrowRoadAngle);
            ends.Add(new LoopEnd { Direction = math.mul(quaternion.RotateY(angle), road), Road = road });
            ends.Add(new LoopEnd { Direction = math.mul(quaternion.RotateY(-angle), road), Road = road });
        }

        /// <summary>
        ///     Gets the direction an end of the loop has when it follows no road: the one the other
        ///     modes use on a node, and straight across the road toward the other end on an edge.
        /// </summary>
        private float3 DefaultLoopDirection(Entity nodeEntity, Entity anchorEdge, float anchorPosition, float3 position, float3 other) {
            if (anchorEdge == Entity.Null || !TryGetFlatTangent(anchorEdge, anchorPosition, out var tangent)) {
                return ComputeNodeDirection(
                    nodeEntity, EntityManager.GetBuffer<ConnectedEdge>(nodeEntity, true), position, other);
            }

            var toOther = other - position;
            toOther.y = 0f;
            var across = toOther - (tangent * math.dot(toOther, tangent));

            return math.normalizesafe(across, new float3(-tangent.z, 0f, tangent.x));
        }

        /// <summary>
        ///     Gets the flat direction of an edge at a curve position.
        /// </summary>
        private bool TryGetFlatTangent(Entity edgeEntity, float curvePosition, out float3 tangent) {
            tangent = default;

            if (!EntityManager.Exists(edgeEntity) || !EntityManager.TryGetComponent<Curve>(edgeEntity, out var curve)) {
                return false;
            }

            tangent   = MathUtils.Tangent(curve.m_Bezier, curvePosition);
            tangent.y = 0f;
            tangent   = math.normalizesafe(tangent);

            return math.lengthsq(tangent) > 0.5f;
        }

        /// <summary>
        ///     Moves an end of the loop to the place on the roads at its node that is closest to a
        ///     position, and remembers the edge it is on. Close to the node it goes back onto it.
        /// </summary>
        /// <param name="atStart">True for the loop's start, false for its end.</param>
        /// <param name="position">Where the handle was dragged to.</param>
        /// <returns>The place on the road.</returns>
        internal float3 SlideLoopEnd(bool atStart, float3 position) {
            const float kBackOnNode = 3f;
            const float kOffFarNode = 0.05f;

            var current = atStart ? StartPosition.Value : EndPosition.Value;
            var index   = atStart ? 0 : 1;

            if (!m_SelectedNodes.IsCreated
                || m_SelectedNodes.Length <= index
                || !EntityManager.TryGetComponent<Node>(m_SelectedNodes[index], out var node)
                || !EntityManager.TryGetBuffer<ConnectedEdge>(m_SelectedNodes[index], true, out var connectedEdges)) {
                return current;
            }

            var nodeEntity   = m_SelectedNodes[index];
            var bestEdge     = Entity.Null;
            var bestPosition = 0f;
            var bestPlace    = node.m_Position;
            var bestDistance = float.MaxValue;

            for (var i = 0; i < connectedEdges.Length; i++) {
                var edgeEntity = connectedEdges[i].m_Edge;

                if (!EntityManager.TryGetComponent<Edge>(edgeEntity, out var edge)
                    || !EntityManager.TryGetComponent<Curve>(edgeEntity, out var curve)
                    || (edge.m_Start == nodeEntity) == (edge.m_End == nodeEntity)) {
                    continue;
                }

                var distance = MathUtils.Distance(curve.m_Bezier.xz, position.xz, out var t);

                // Not onto the node at the far end of the edge
                t = edge.m_Start == nodeEntity ? math.min(t, 1f - kOffFarNode) : math.max(t, kOffFarNode);

                if (distance < bestDistance) {
                    bestDistance = distance;
                    bestEdge     = edgeEntity;
                    bestPosition = t;
                    bestPlace    = MathUtils.Position(curve.m_Bezier, t);
                }
            }

            if (bestEdge == Entity.Null || math.distance(bestPlace.xz, node.m_Position.xz) < kBackOnNode) {
                bestEdge  = Entity.Null;
                bestPlace = node.m_Position;
            }

            if (atStart) {
                m_LoopStartAnchor         = bestEdge;
                m_LoopStartAnchorPosition = bestPosition;
            } else {
                m_LoopEndAnchor         = bestEdge;
                m_LoopEndAnchorPosition = bestPosition;
            }

            return bestPlace;
        }

        /// <summary>
        ///     Follows an end of the loop the player has slid along its road: the link starts or
        ///     ends there, and the loop's directions are picked anew for the place.
        /// </summary>
        private void OnLoopEndSlid(bool atStart, ChangeOrigin origin) {
            if (origin != ChangeOrigin.Handle || Phase != OperationPhase.Ready || Mode.Value != ConnectMode.Loop) {
                return;
            }

            var point = atStart ? LoopStartPoint : LoopEndPoint;

            (atStart ? StartPosition : EndPosition).Value = point.Value;
            PickLoopDirections();
            SyncHandlesFor(point);
            SyncHandlesFor(LoopRadiusFactor);
        }

        /// <summary>
        ///     Gets the width of the network the loop is laid with.
        /// </summary>
        private float GetLoopWidth() {
            var prefab = NetPrefab.NetPrefabEntity;

            if (prefab == Entity.Null
                && m_SelectedNodes.Length > 0
                && EntityManager.TryGetComponent<PrefabRef>(m_SelectedNodes[0], out var prefabRef)) {
                prefab = prefabRef.m_Prefab;
            }

            return prefab != Entity.Null && EntityManager.TryGetComponent<NetGeometryData>(prefab, out var geometry)
                       ? geometry.m_DefaultWidth
                       : 8f;
        }

        /// <summary>
        ///     Gets the width of the network of an edge, or zero when it has none.
        /// </summary>
        private float GetNetWidth(Entity edgeEntity) {
            return EntityManager.TryGetComponent<PrefabRef>(edgeEntity, out var prefabRef)
                   && EntityManager.TryGetComponent<NetGeometryData>(prefabRef.m_Prefab, out var geometry)
                       ? geometry.m_DefaultWidth
                       : 0f;
        }

        /// <summary>
        ///     Gets the flat direction in which an edge leaves one of its two nodes.
        /// </summary>
        private bool TryGetLeavingDirection(Entity nodeEntity, Entity edgeEntity, out float3 direction) {
            direction = default;

            if (!EntityManager.TryGetComponent<Edge>(edgeEntity, out var edge)
                || !EntityManager.TryGetComponent<Curve>(edgeEntity, out var curve)
                || (edge.m_Start == nodeEntity) == (edge.m_End == nodeEntity)) {
                return false;
            }

            var tangent = edge.m_Start == nodeEntity
                ? MathUtils.StartTangent(curve.m_Bezier)
                : -MathUtils.EndTangent(curve.m_Bezier);
            tangent.y = 0f;
            direction = math.normalizesafe(tangent);

            return math.lengthsq(direction) > 0.5f;
        }

        /// <summary>
        /// Computes the outgoing direction for a selected node based on its connectivity:
        /// <list type="bullet">
        ///   <item>End node (1 edge): continues the direction of the connected edge.</item>
        ///   <item>In-between node (2 edges): perpendicular to the through-direction, facing the other node.</item>
        ///   <item>Intersection (3+ edges) or isolated: horizontal vector toward the other node.</item>
        /// </list>
        /// </summary>
        /// <param name="nodeEntity">The node entity to compute the direction for.</param>
        /// <param name="connectedEdges">The connected edges buffer for the node.</param>
        /// <param name="nodePosition">Position of this node.</param>
        /// <param name="otherPosition">Position of the other selected node (used for fallback and perpendicular orientation).</param>
        private float3 ComputeNodeDirection(
            Entity nodeEntity,
            DynamicBuffer<ConnectedEdge> connectedEdges,
            float3 nodePosition,
            float3 otherPosition) {
            var edgeCount = connectedEdges.Length;

            if (edgeCount == 1) {
                // End node: continue the direction of the connected edge past the dead end
                return ComputeEndNodeDirection(nodeEntity, connectedEdges[0].m_Edge, nodePosition, otherPosition);
            }

            if (edgeCount == 2) {
                // In-between node: perpendicular to the road's through-direction
                return ComputeInBetweenNodeDirection(nodeEntity, connectedEdges[0].m_Edge, nodePosition, otherPosition);
            }

            // Intersection (3+ edges) or isolated (0 edges): direct vector toward the other node
            return ComputeDirectionToward(nodePosition, otherPosition);
        }

        /// <summary>
        /// For an end node, returns the continuation direction past the dead end (away from the connected edge).
        /// Preserves the full 3D tangent so the curve follows the road's slope.
        /// </summary>
        private float3 ComputeEndNodeDirection(Entity nodeEntity, Entity edgeEntity, float3 nodePosition, float3 otherPosition) {
            if (!EntityManager.TryGetComponent<Edge>(edgeEntity, out var edge) ||
                !EntityManager.TryGetComponent<Curve>(edgeEntity, out var curve)) {
                return ComputeDirectionToward(nodePosition, otherPosition);
            }

            // Get the tangent at this node that continues the road direction past the dead end:
            // - If this node is the edge's end:   the road arrives going in EndTangent direction → continue that way.
            // - If this node is the edge's start:  the road departs in StartTangent direction  → continue opposite.
            var tangent = edge.m_End == nodeEntity
                ? MathUtils.EndTangent(curve.m_Bezier)
                : -MathUtils.StartTangent(curve.m_Bezier);

            return math.normalizesafe(tangent, ComputeDirectionToward(nodePosition, otherPosition));
        }

        /// <summary>
        /// For an in-between node (2 edges), returns a direction perpendicular to the road's
        /// through-direction, oriented toward the other selected node.
        /// Operates in full 3D so the result follows the road's slope.
        /// </summary>
        private float3 ComputeInBetweenNodeDirection(Entity nodeEntity, Entity edgeEntity, float3 nodePosition, float3 otherPosition) {
            if (!EntityManager.TryGetComponent<Edge>(edgeEntity, out var edge) ||
                !EntityManager.TryGetComponent<Curve>(edgeEntity, out var curve)) {
                return ComputeDirectionToward(nodePosition, otherPosition);
            }

            var throughDir = edge.m_Start == nodeEntity
                ? MathUtils.StartTangent(curve.m_Bezier)
                : -MathUtils.EndTangent(curve.m_Bezier);
            throughDir = math.normalizesafe(throughDir, new float3(1, 0, 0));

            // Project toOther onto the plane perpendicular to throughDir
            var toOther = otherPosition - nodePosition;
            var perpendicular = toOther - throughDir * math.dot(toOther, throughDir);

            if (math.lengthsq(perpendicular) < 0.0001f) {
                perpendicular = math.cross(throughDir, new float3(0, 1, 0));
                if (math.lengthsq(perpendicular) < 0.0001f) {
                    perpendicular = math.cross(throughDir, new float3(1, 0, 0));
                }
            }

            return math.normalizesafe(perpendicular);
        }

        /// <summary>
        /// Returns the 3D direction from one position to another.
        /// </summary>
        private static float3 ComputeDirectionToward(float3 from, float3 to) {
            return math.normalizesafe(to - from, new float3(1, 0, 0));
        }

        protected override void OnCreate() {
            base.OnCreate();

            m_Log.Prefix = nameof(NT_ConnectToolSystem);

            // Configuration
            RenderHandles             = true;
            //DisableVanillaCourseSplit = true;

            // Mode change reinitializes context and handles
            Mode.OnChanged += _ => {
                if (Phase == OperationPhase.Ready)
                    InitializeParameters();
            };

            // A direction the player turns by hand is theirs: the loop then leaves that node
            // straight along it, not from the edge of the road
            StartDirection.OnChanged += origin => {
                if (origin != ChangeOrigin.Handle || Mode.Value != ConnectMode.Loop) return;
                m_LoopStartMerge = float3.zero;
                PlaceLoopMergePoint(true);
            };
            EndDirection.OnChanged += origin => {
                if (origin != ChangeOrigin.Handle || Mode.Value != ConnectMode.Loop) return;
                m_LoopEndMerge = float3.zero;
                PlaceLoopMergePoint(false);
            };

            // The radius, as its handle sets it and as it is typed in meters
            LoopRadiusFactor.OnChanged += _ => ShowLoopRadius();
            LoopRadius.OnChanged       += _ => ApplyLoopRadius();

            // A merge point dragged by hand
            LoopStartMergePoint.OnChanged += origin => OnLoopMergeDragged(true, origin);
            LoopEndMergePoint.OnChanged   += origin => OnLoopMergeDragged(false, origin);

            // An end of the loop slid along its road
            LoopStartPoint.OnChanged += origin => OnLoopEndSlid(true, origin);
            LoopEndPoint.OnChanged   += origin => OnLoopEndSlid(false, origin);

            LoopHug.OnChanged += _ => m_HugObstaclesValid = false;

            // Freeing or locking the control points changes what their handles slide on
            FreeControlPoints.OnChanged += _ => {
                if (Phase == OperationPhase.Ready && Mode.Value != ConnectMode.Loop) {
                    RebuildHandlesForActiveMode();
                }
            };

            // Data
            m_SelectedNodes = new NativeList<Entity>(32, Allocator.Persistent);
        }

        protected override void OnDestroy() {
            if (m_SelectedNodes.IsCreated) {
                m_SelectedNodes.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnStartRunning() {
            base.OnStartRunning();

            // Reset internal state
            m_LastHitPosition = default;
            Phase             = OperationPhase.Idle;
            base.requireNetArrows = true;

            // Initialize selection state (makes all nodes eligible)
            ResetToIdle();
        }

        protected override void OnStopRunning() {
            base.OnStopRunning();

            base.requireNetArrows = false;

            // Clear selection state
            ClearSelectionState();

            // Back to Idle, as OnStartRunning does: reopening the tool from the panel notifies the
            // parameters before it runs, and a Ready phase would initialize them from no selection.
            Phase = OperationPhase.Idle;
        }
    }
}
