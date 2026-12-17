using System.Collections.Generic;

using Game;
using Game.Common;
using Game.Net;
using Game.Tools;

using Unity.Entities;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Has the game rebuild junctions an edit tapered, once the edit is over (see RoadTaperSystem, "settling").
    /// Runs in Modification1, before GeometrySystem (Modification4): the junction and its segments are marked
    /// Updated the way a tool marks what it changed, so the game recomputes their geometry, RoadTaperSystem
    /// tapers them again, and the lanes, the terrain under the road and the meshes are rebuilt from that.
    /// </summary>
    public class TaperSettleSystem : GameSystemBase
    {
        private RoadTaperSystem m_TaperSystem;
        private TerrainRefreshSystem m_TerrainRefresh;
        private readonly List<Entity> m_Nodes = new List<Entity>();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_TerrainRefresh = World.GetOrCreateSystemManaged<TerrainRefreshSystem>();
        }

        protected override void OnUpdate()
        {
            m_Nodes.Clear();
            if (!m_TaperSystem.TakeSettleNodes(m_Nodes))
            {
                return;
            }
            int junctions = 0;
            int segments = 0;
            foreach (Entity node in m_Nodes)
            {
                if (!IsLive(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
                {
                    continue;
                }
                MarkUpdated(node);
                junctions++;
                DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                var edges = new List<Entity>(connected.Length);
                for (int i = 0; i < connected.Length; i++)
                {
                    edges.Add(connected[i].m_Edge);
                }
                foreach (Entity edge in edges)
                {
                    if (IsLive(edge))
                    {
                        MarkUpdated(edge);
                        segments++;
                    }
                }
            }
            if (junctions > 0)
            {
                Mod.Detail($"Settling {junctions} tapered junction(s) ({segments} segment(s)): rebuilt by the game once more now that the edit is over.");
                // The terrain under them is redrawn in full around the camera a little later (brown patches).
                m_TerrainRefresh.Request();
            }
        }

        private bool IsLive(Entity entity)
        {
            return EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Temp>(entity);
        }

        /// <summary>Updated, with both end nodes for a segment (RoadTaperSystem.MarkUpdatedWithEnds, 1.22.0).</summary>
        private void MarkUpdated(Entity entity)
        {
            RoadTaperSystem.MarkUpdatedWithEnds(EntityManager, entity);
        }
    }
}
