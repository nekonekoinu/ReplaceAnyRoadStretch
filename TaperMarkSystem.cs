using System.Collections.Generic;

using Colossal.Mathematics;

using Game;
using Game.Rendering;
using Game.Tools;

using Unity.Jobs;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Replace mode: a line across the road where each lane taper of the preview begins and ends, so its length
    /// ("Lane taper" in ReplaceLengthTooltipSystem) can be seen on the road (1.13.3, at the user's request: the
    /// stretch replaced shows where it ends, the taper did not). The lines are at the mouths of the two road pieces
    /// (RoadTaperSystem.PreviewTaper), drawn a little wider than the road, in amber to tell them from the stretch's
    /// outline (PartialReplaceSystem.DrawBand, light blue). Drawn in PostTool, where the stretch's outline is.
    /// </summary>
    public class TaperMarkSystem : GameSystemBase
    {
        private static readonly UnityEngine.Color s_Mark = new UnityEngine.Color(1f, 0.72f, 0.2f, 0.95f);
        private const float Overhang = 1.5f;   // metres beyond each edge of the road
        private const float LineWidth = 0.8f;

        private ToolSystem m_ToolSystem;
        private NetToolSystem m_NetTool;
        private RoadTaperSystem m_TaperSystem;
        private OverlayRenderSystem m_Overlay;
        private Game.Simulation.TerrainSystem m_TerrainSystem;
        private readonly List<RoadTaperSystem.PreviewTaper> m_Tapers = new List<RoadTaperSystem.PreviewTaper>();
        private bool m_Warned;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_NetTool = World.GetOrCreateSystemManaged<NetToolSystem>();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            m_TerrainSystem = World.GetOrCreateSystemManaged<Game.Simulation.TerrainSystem>();
        }

        protected override void OnUpdate()
        {
            if (!ReplaceLengthTooltipSystem.Showing(m_ToolSystem, m_NetTool))
            {
                return;
            }
            m_Tapers.Clear();
            m_TaperSystem.CollectPreviewTapers(m_Tapers);
            if (m_Tapers.Count == 0)
            {
                return;
            }
            try
            {
                OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle dependencies);
                dependencies.Complete();
                foreach (RoadTaperSystem.PreviewTaper taper in m_Tapers)
                {
                    if (taper.Length < 1f)
                    {
                        continue;
                    }
                    Across(buffer, taper.EndA1, taper.EndA2, OverlayHeight.Style(m_TerrainSystem, taper.EndA1, taper.EndA2));
                    Across(buffer, taper.EndB1, taper.EndB2, OverlayHeight.Style(m_TerrainSystem, taper.EndB1, taper.EndB2));
                }
            }
            catch (System.Exception e)
            {
                if (!m_Warned)
                {
                    m_Warned = true;
                    Mod.Log.Warn($"Drawing the taper marks failed: {e.Message}");
                }
            }
        }

        private static void Across(OverlayRenderSystem.Buffer buffer, float3 left, float3 right, OverlayRenderSystem.StyleFlags style)
        {
            float3 along = right - left;
            float2 direction = math.normalizesafe(along.xz);
            if (math.all(direction == 0f))
            {
                return;
            }
            float3 extend = new float3(direction.x, 0f, direction.y) * Overhang;
            var line = new Line3.Segment(left - extend, right + extend);
            // On an elevated road at the road's height, not on the ground under it (1.13.24).
            buffer.DrawLine(s_Mark, s_Mark, 0f, style, OverlayHeight.Place(line, style), LineWidth, new float2(1f, 1f));
        }
    }
}
