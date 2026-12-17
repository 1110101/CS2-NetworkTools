// Added in an unofficial, AI-generated fork of CS2-NetworkTools. MIT license, see LICENSE.txt.

namespace NetworkTools.Systems.Tools {
    using Colossal.Mathematics;
    using Game.Common;
    using Game.Net;
    using Game.Prefabs;
    using Game.Tools;
    using Unity.Entities;
    using Unity.Jobs;

    public partial class NT_SlideNodeToolSystem {
        private JobHandle ScheduleSlideJob(JobHandle inputDeps, ToolOutputMode outputMode) {
            var jobHandle = new SlideNodeJob {
                NodeEntity   = m_GrabbedNode,
                NodePosition = m_Slide.TargetPosition,
                EdgeBefore   = m_Slide.EdgeBefore,
                CurveBefore  = m_Slide.BeforeForward ? m_Slide.NewBefore : MathUtils.Invert(m_Slide.NewBefore),
                EdgeAfter    = m_Slide.EdgeAfter,
                CurveAfter   = m_Slide.AfterForward ? m_Slide.NewAfter : MathUtils.Invert(m_Slide.NewAfter),
                NodeLookup             = SystemAPI.GetComponentLookup<Node>(true),
                EdgeLookup             = SystemAPI.GetComponentLookup<Edge>(true),
                UpgradedLookup         = SystemAPI.GetComponentLookup<Upgraded>(true),
                ElevationLookup        = SystemAPI.GetComponentLookup<Elevation>(true),
                AggregatedLookup       = SystemAPI.GetComponentLookup<Aggregated>(true),
                PrefabRefLookup        = SystemAPI.GetComponentLookup<PrefabRef>(true),
                PseudoRandomSeedLookup = SystemAPI.GetComponentLookup<PseudoRandomSeed>(true),
                OutputMode             = outputMode,
                ECB                    = m_Barrier.CreateCommandBuffer(),
            }.Schedule(inputDeps);
            m_Barrier.AddJobHandleForProducer(jobHandle);

            return jobHandle;
        }

        private JobHandle Update(JobHandle inputDeps) {
            if (!m_UpdateNeeded) {
                applyMode = ApplyMode.None;
                return inputDeps;
            }

            // Recreate temp entities
            applyMode = ApplyMode.Clear;
            inputDeps = DestroyDefinitions(m_DefinitionQuery, m_Barrier, inputDeps);

            // A node back in its place needs no preview: the road shows as it is
            if (m_Slide.Moved) {
                inputDeps = ScheduleSlideJob(inputDeps, ToolOutputMode.Preview);
            }

            m_UpdateNeeded = false;

            return inputDeps;
        }

        private JobHandle Clear(JobHandle inputDeps) {
            applyMode = ApplyMode.Clear;
            inputDeps = DestroyDefinitions(m_DefinitionQuery, m_Barrier, inputDeps);
            return inputDeps;
        }

        private JobHandle Apply(JobHandle inputDeps) {
            applyMode = ApplyMode.Clear;
            inputDeps = DestroyDefinitions(m_DefinitionQuery, m_Barrier, inputDeps);

            if (m_GrabbedNode != Entity.Null && m_Slide.Moved) {
                m_Log.Debug($"Sliding node {m_GrabbedNode} to {m_Slide.TargetPosition}");
                inputDeps = ScheduleSlideJob(inputDeps, ToolOutputMode.Apply);
            }

            // Clear state to completely blank
            Release();

            return inputDeps;
        }
    }
}
