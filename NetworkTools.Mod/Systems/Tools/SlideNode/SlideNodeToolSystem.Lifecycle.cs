// Added in an unofficial, AI-generated fork of CS2-NetworkTools. MIT license, see LICENSE.txt.

namespace NetworkTools.Systems.Tools {
    using System.Collections.Generic;

    using Game.Input;
    using Game.Prefabs;

    using NetworkTools.Components.Tools;

    using Unity.Entities;

    public partial class NT_SlideNodeToolSystem {
        /// <inheritdoc />
        public bool HasToolComponent(PrefabBase prefab) { return m_PrefabSystem.HasComponent<NT_SlideNodeTool>(prefab); }

        /// <inheritdoc />
        protected override void OnCreate() {
            base.OnCreate();

            m_Log.Prefix = nameof(NT_SlideNodeToolSystem);

            // Configuration
            DisableVanillaValidation    = true;
            DisableVanillaNodeReduction = true;
            UseCustomEligibilityFilter  = true;
        }

        /// <inheritdoc />
        protected override void OnStartRunning() {
            base.OnStartRunning();

            m_GrabbedNode   = Entity.Null;
            m_GrabPressHeld = false;
            m_Slide         = default;
            Phase           = OperationPhase.Idle;

            MarkEligibleEntities();
        }

        /// <inheritdoc />
        protected override void OnStopRunning() {
            m_Log.Debug("OnStopRunning: Cleaning up state components");

            Release();

            base.OnStopRunning();
        }

        /// <inheritdoc />
        protected override void OnEligibilityReset() {
            // The targets changed under the grab: the node may not be one of them any more
            if (m_GrabbedNode != Entity.Null) {
                Release();
                m_UpdateNeeded = true;
            }

            base.OnEligibilityReset();
        }

        /// <inheritdoc />
        protected override bool FilterEligibleEntity(Entity entity) {
            return TryGetSlideEdges(entity, out _, out _);
        }

        /// <inheritdoc />
        public override IReadOnlyList<HintTooltipEntry> GetHintTooltips(
            OperationPhase phase,
            ProxyAction    applyAction,
            ProxyAction    secondaryApplyAction) {
            return phase switch {
                OperationPhase.Idle => new HintTooltipEntry[] {
                    new("NetworkTools.HintTooltip.SlideNode.Select"),
                    new("NetworkTools.HintTooltip.Common.Exit", secondaryApplyAction)
                },
                OperationPhase.Configuring => new HintTooltipEntry[] {
                    new("NetworkTools.HintTooltip.SlideNode.Grab", applyAction),
                    new("NetworkTools.HintTooltip.Common.Exit", secondaryApplyAction)
                },
                OperationPhase.Ready => new HintTooltipEntry[] {
                    new("NetworkTools.HintTooltip.SlideNode.Apply", applyAction),
                    new("NetworkTools.HintTooltip.SlideNode.Release", secondaryApplyAction)
                },
                _ => System.Array.Empty<HintTooltipEntry>()
            };
        }
    }
}
