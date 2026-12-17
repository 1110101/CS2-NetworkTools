// <copyright file="SlideNodeToolSystem.cs" company="Luca Rager">
// Copyright (c) Luca Rager. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace NetworkTools.Systems.Tools {
    using Colossal.Entities;
    using Colossal.Mathematics;
    using Game.Net;
    using Game.Tools;
    using NetworkTools.Components;
    using NetworkTools.Systems.Tools.Utils;
    using Unity.Entities;
    using Unity.Jobs;
    using Unity.Mathematics;

    /// <summary>
    ///     Slide Node tool — moves a node between two edges along them, keeping their shape.
    ///     Click a node to grab it, move the cursor along the road, click again to place it.
    ///     Holding the button and releasing it over the new place works too.
    /// </summary>
    public partial class NT_SlideNodeToolSystem : NT_BaseToolSystem, IToolPrefabProvider {
        /// <summary>
        ///     Distance from the node, in meters, within which the cursor puts it back in place.
        /// </summary>
        private const float ReturnDistance = 1f;

        /// <summary>
        ///     Smallest change of curve position that redraws the preview.
        /// </summary>
        private const float CurvePositionEpsilon = 0.0005f;

        /// <summary>
        ///     The node being slid, or <see cref="Entity.Null" /> when none is grabbed.
        /// </summary>
        private Entity m_GrabbedNode;

        /// <summary>
        ///     The grabbed node, its two edges and where the cursor puts it.
        /// </summary>
        private SlideState m_Slide;

        /// <summary>
        ///     True from the press that grabbed the node until that button is released.
        /// </summary>
        private bool m_GrabPressHeld;

        /// <inheritdoc />
        public override string toolID => "SlideNode Tool";

        /// <inheritdoc />
        protected override JobHandle OnUpdate(JobHandle inputDeps) {
            UpdateActions();

            var applyPressed     = m_ApplyAction.WasPressedThisFrame();
            var applyReleased    = m_ApplyAction.WasReleasedThisFrame();
            var secondaryPressed = m_SecondaryApplyAction.WasPressedThisFrame();

            if (m_GrabbedNode != Entity.Null) {
                if (secondaryPressed || !IsGrabValid()) {
                    Release();
                    m_UpdateNeeded = true;
                } else {
                    UpdateSlideTarget();

                    if (applyReleased && m_GrabPressHeld) {
                        // A drag ends where the button is released, a click leaves the node grabbed
                        m_GrabPressHeld = false;
                        if (m_Slide.Moved) {
                            Phase = OperationPhase.Applying;
                        }
                    } else if (applyPressed) {
                        Phase = OperationPhase.Applying;
                    }
                }

                return HandleTempEntities(inputDeps);
            }

            // Right click => exit the tool
            if (secondaryPressed) {
                m_Log.Debug("Cancel pressed, exiting tool.");
                RequestDisable();
                return inputDeps;
            }

            if (GetRaycastResult(out var controlPoint)) {
                var hovered = controlPoint.m_OriginalEntity;

                if (hovered != m_LastHoveredEntity.Value) {
                    SwapHighlightedEntities(m_LastHoveredEntity.Value, hovered, NT_Highlighted.DefaultNode);
                }

                m_LastHoveredEntity.Value = hovered;
                Phase                     = OperationPhase.Configuring;

                if (applyPressed) {
                    Grab(hovered);
                }
            } else {
                HandleNoHover();
            }

            return HandleTempEntities(inputDeps);
        }

        /// <summary>
        ///     Runs the jobs for the current phase: preview, apply or clear the temp entities.
        /// </summary>
        /// <param name="inputDeps">Input job dependencies.</param>
        /// <returns>Output job handle.</returns>
        private JobHandle HandleTempEntities(JobHandle inputDeps) {
            return Phase switch {
                OperationPhase.Ready    => Update(inputDeps),
                OperationPhase.Applying => Apply(inputDeps),
                _                       => Clear(inputDeps),
            };
        }

        private void HandleNoHover() {
            if (m_LastHoveredEntity.Value != Entity.Null) {
                ClearAllHighlights();
            }

            m_LastHoveredEntity.Value = Entity.Null;
            Phase                     = OperationPhase.Idle;
        }

        /// <summary>
        ///     Grabs a node: reads its two edges, path-ordered so that the first ends at the node
        ///     and the second starts at it.
        /// </summary>
        /// <param name="nodeEntity">The node to grab.</param>
        private void Grab(Entity nodeEntity) {
            if (!TryGetSlideEdges(nodeEntity, out var edgeBefore, out var edgeAfter)) {
                return;
            }

            var node        = EntityManager.GetComponentData<Node>(nodeEntity);
            var curveBefore = EntityManager.GetComponentData<Curve>(edgeBefore).m_Bezier;
            var curveAfter  = EntityManager.GetComponentData<Curve>(edgeAfter).m_Bezier;
            var beforeEnds  = EntityManager.GetComponentData<Edge>(edgeBefore).m_End == nodeEntity;
            var afterStarts = EntityManager.GetComponentData<Edge>(edgeAfter).m_Start == nodeEntity;

            m_Slide = new SlideState {
                EdgeBefore     = edgeBefore,
                EdgeAfter      = edgeAfter,
                BeforeForward  = beforeEnds,
                AfterForward   = afterStarts,
                Before         = beforeEnds ? curveBefore : MathUtils.Invert(curveBefore),
                After          = afterStarts ? curveAfter : MathUtils.Invert(curveAfter),
                NodePosition   = node.m_Position,
                OnBefore       = true,
                CurvePosition  = 1f,
                TargetPosition = node.m_Position,
                Moved          = false,
            };
            m_Slide.NewBefore = m_Slide.Before;
            m_Slide.NewAfter  = m_Slide.After;

            m_GrabbedNode   = nodeEntity;
            m_GrabPressHeld = true;

            RemoveHighlight(nodeEntity);
            EntityManager.AddComponentData(
                nodeEntity,
                NT_Selected.ForNode(NodeRenderMode.RenderSelected | NodeRenderMode.RenderAsCircle));

            Phase          = OperationPhase.Ready;
            m_UpdateNeeded = true;

            m_Log.Debug($"Grabbed node {nodeEntity} between {edgeBefore} and {edgeAfter}");
        }

        /// <summary>
        ///     Lets go of the grabbed node without moving it.
        /// </summary>
        private void Release() {
            if (m_GrabbedNode != Entity.Null && EntityManager.Exists(m_GrabbedNode)) {
                EntityManager.RemoveComponent<NT_Selected>(m_GrabbedNode);
            }

            m_GrabbedNode             = Entity.Null;
            m_GrabPressHeld           = false;
            m_Slide                   = default;
            m_LastHoveredEntity.Value = Entity.Null;
            Phase                     = OperationPhase.Idle;
        }

        /// <summary>
        ///     Checks that the grabbed node and its two edges are still there.
        /// </summary>
        private bool IsGrabValid() {
            return EntityManager.Exists(m_GrabbedNode)
                   && EntityManager.Exists(m_Slide.EdgeBefore)
                   && EntityManager.Exists(m_Slide.EdgeAfter)
                   && EntityManager.HasComponent<Curve>(m_Slide.EdgeBefore)
                   && EntityManager.HasComponent<Curve>(m_Slide.EdgeAfter);
        }

        /// <summary>
        ///     Moves the slide target under the cursor, along the two edges.
        /// </summary>
        private void UpdateSlideTarget() {
            // The cursor is read on a horizontal plane at the height of the road under it:
            // start from the height the target has, then once more from the height found
            var planeY   = m_Slide.TargetPosition.y;
            var onBefore = m_Slide.OnBefore;
            var t        = m_Slide.CurvePosition;
            var position = m_Slide.TargetPosition;
            var cursor   = position;

            for (var pass = 0; pass < 2; pass++) {
                if (!TryGetXZPlaneIntersection(planeY, out cursor)) {
                    return;
                }

                SlideNodeGeometry.Project(in m_Slide.Before, in m_Slide.After, cursor.xz, out onBefore, out t);
                position = MathUtils.Position(onBefore ? m_Slide.Before : m_Slide.After, t);
                planeY   = position.y;
            }

            // Close to where the node is, it goes back there
            if (math.distance(cursor.xz, m_Slide.NodePosition.xz) < ReturnDistance) {
                onBefore = true;
                t        = 1f;
                position = m_Slide.NodePosition;
            }

            if (onBefore == m_Slide.OnBefore && math.abs(t - m_Slide.CurvePosition) < CurvePositionEpsilon) {
                return;
            }

            m_Slide.OnBefore       = onBefore;
            m_Slide.CurvePosition  = t;
            m_Slide.TargetPosition = position;
            m_Slide.Moved          = onBefore ? t < 1f : t > 0f;

            SlideNodeGeometry.Slide(
                in m_Slide.Before,
                in m_Slide.After,
                onBefore,
                t,
                out m_Slide.NewBefore,
                out m_Slide.NewAfter);

            m_UpdateNeeded = true;
        }

        /// <summary>
        ///     Gets the two edges a node sits between, when it can slide: exactly two edges, each
        ///     with the node at one end.
        /// </summary>
        /// <param name="nodeEntity">The node.</param>
        /// <param name="edgeBefore">The first edge.</param>
        /// <param name="edgeAfter">The second edge.</param>
        /// <returns>True when the node can slide.</returns>
        private bool TryGetSlideEdges(Entity nodeEntity, out Entity edgeBefore, out Entity edgeAfter) {
            edgeBefore = Entity.Null;
            edgeAfter  = Entity.Null;

            if (!EntityManager.TryGetBuffer<ConnectedEdge>(nodeEntity, true, out var connectedEdges)
                || connectedEdges.Length != 2) {
                return false;
            }

            var first  = connectedEdges[0].m_Edge;
            var second = connectedEdges[1].m_Edge;

            if (first == second
                || !EntityManager.TryGetComponent<Edge>(first, out var firstEdge)
                || !EntityManager.TryGetComponent<Edge>(second, out var secondEdge)
                || !EntityManager.HasComponent<Curve>(first)
                || !EntityManager.HasComponent<Curve>(second)) {
                return false;
            }

            // An edge that only passes the node, or that starts and ends at it, cannot be cut there
            if ((firstEdge.m_Start == nodeEntity) == (firstEdge.m_End == nodeEntity)
                || (secondEdge.m_Start == nodeEntity) == (secondEdge.m_End == nodeEntity)) {
                return false;
            }

            edgeBefore = first;
            edgeAfter  = second;
            return true;
        }

        /// <inheritdoc />
        protected override bool GetRaycastResult(out ControlPoint controlPoint) =>
            TryGetNodeRaycast(out controlPoint);

        /// <summary>
        ///     State of a slide: the grabbed node's two edges and where the cursor puts the node.
        /// </summary>
        private struct SlideState {
            /// <summary>The edge that, path-ordered, ends at the node.</summary>
            public Entity EdgeBefore;

            /// <summary>The edge that, path-ordered, starts at the node.</summary>
            public Entity EdgeAfter;

            /// <summary>True when <see cref="EdgeBefore" /> ends at the node as stored.</summary>
            public bool BeforeForward;

            /// <summary>True when <see cref="EdgeAfter" /> starts at the node as stored.</summary>
            public bool AfterForward;

            /// <summary>Curve of <see cref="EdgeBefore" />, ending at the node.</summary>
            public Bezier4x3 Before;

            /// <summary>Curve of <see cref="EdgeAfter" />, starting at the node.</summary>
            public Bezier4x3 After;

            /// <summary>Where the node is.</summary>
            public float3 NodePosition;

            /// <summary>True when the target is on <see cref="Before" />.</summary>
            public bool OnBefore;

            /// <summary>Curve position of the target on that curve.</summary>
            public float CurvePosition;

            /// <summary>Where the cursor puts the node.</summary>
            public float3 TargetPosition;

            /// <summary>True when the target is not where the node is.</summary>
            public bool Moved;

            /// <summary>Path-ordered curve of <see cref="EdgeBefore" /> with the node at the target.</summary>
            public Bezier4x3 NewBefore;

            /// <summary>Path-ordered curve of <see cref="EdgeAfter" /> with the node at the target.</summary>
            public Bezier4x3 NewAfter;
        }
    }
}
