using System.Collections.Generic;
using System.Text;

using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;

using Unity.Collections;
using Unity.Entities;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Diagnostics (1.13.8): what the game holds for each real junction this mod tapers, logged when it changes.
    ///
    /// 2026-12-14: after selecting a tapered junction with Traffic's lane tool, its node pieces were not drawn (the
    /// ground showed between the two segments). Moving the camera far, or switching this mod off and on (which puts
    /// the game's own shapes back), did not bring them back; saving and loading did. So it is state the game keeps
    /// only while running, and not the shapes. Logged per junction: Hidden on the node and its segments, preview
    /// copies of the node (Temp whose original it is), how many mesh batches the node and segments are drawn
    /// with, and the node-side composition of each segment with its state.
    ///
    /// One repair, for a state the game never means to keep: a node Hidden while no preview copy of it exists
    /// (the game hides an original only while a Temp copy stands in for it, and shows it again when the copy is
    /// applied or cleared). Seen twice in a row (about a second), Hidden is taken off and the node redrawn.
    /// </summary>
    public class JunctionProbeSystem : GameSystemBase
    {
        private const int Interval = 30;   // frames

        private RoadTaperSystem m_TaperSystem;
        private EntityQuery m_TempNodes;
        private readonly List<Entity> m_Junctions = new List<Entity>();
        private readonly Dictionary<Entity, string> m_Last = new Dictionary<Entity, string>();
        private readonly HashSet<Entity> m_OrphanSeen = new HashSet<Entity>();
        private readonly HashSet<Entity> m_Copied = new HashSet<Entity>();
        private int m_Frame;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_TempNodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
        }

        protected override void OnUpdate()
        {
            if (++m_Frame % Interval != 0)
            {
                return;
            }
            m_Junctions.Clear();
            m_TaperSystem.CollectRealJunctions(m_Junctions);
            if (m_Junctions.Count == 0)
            {
                return;
            }

            // Nodes that have a preview copy now.
            m_Copied.Clear();
            using (NativeArray<Temp> temps = m_TempNodes.ToComponentDataArray<Temp>(Allocator.Temp))
            {
                foreach (Temp temp in temps)
                {
                    if (temp.m_Original != Entity.Null)
                    {
                        m_Copied.Add(temp.m_Original);
                    }
                }
            }

            var seen = new HashSet<Entity>();
            foreach (Entity node in m_Junctions)
            {
                seen.Add(node);
                bool hidden = EntityManager.HasComponent<Hidden>(node);
                bool copied = m_Copied.Contains(node);
                // Batches come and go as the camera moves: compared without them, logged with them. Only with the
                // option "Detailed log" (1.13.21): the repair below runs either way.
                if (Mod.Detailed)
                {
                    string state = Describe(node, hidden, copied, false);
                    if (!m_Last.TryGetValue(node, out string old) || old != state)
                    {
                        m_Last[node] = state;
                        if (old != null)
                        {
                            Mod.Log.Info($"Junction probe, node {node.Index}:{node.Version}: {Describe(node, hidden, copied, true)} (was: {old})");
                        }
                    }
                }

                if (hidden && !copied)
                {
                    if (!m_OrphanSeen.Add(node))
                    {
                        EntityManager.RemoveComponent<Hidden>(node);
                        EntityManager.AddComponent<BatchesUpdated>(node);
                        m_OrphanSeen.Remove(node);
                        Mod.Log.Warn($"Junction probe, node {node.Index}:{node.Version}: hidden with no preview copy of it; shown again.");
                    }
                }
                else
                {
                    m_OrphanSeen.Remove(node);
                }
            }

            if (m_Last.Count > seen.Count)
            {
                var gone = new List<Entity>();
                foreach (Entity node in m_Last.Keys)
                {
                    if (!seen.Contains(node))
                    {
                        gone.Add(node);
                    }
                }
                foreach (Entity node in gone)
                {
                    m_Last.Remove(node);
                    m_OrphanSeen.Remove(node);
                }
            }
        }

        private string Describe(Entity node, bool hidden, bool copied, bool batches)
        {
            var text = new StringBuilder();
            text.Append(hidden ? "node hidden" : "node shown");
            text.Append(copied ? ", preview copy" : string.Empty);
            if (batches)
            {
                text.Append($", batches {Batches(node)}");
            }
            if (!EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return text.ToString();
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edge = connected[i].m_Edge;
                text.Append($"; segment {edge.Index}:{edge.Version}");
                if (EntityManager.HasComponent<Hidden>(edge))
                {
                    text.Append(" hidden");
                }
                if (EntityManager.HasComponent<Temp>(edge))
                {
                    text.Append(" temp");
                }
                if (batches)
                {
                    text.Append($" batches {Batches(edge)}");
                }
                if (EntityManager.HasComponent<Composition>(edge) && EntityManager.HasComponent<Edge>(edge))
                {
                    Composition composition = EntityManager.GetComponentData<Composition>(edge);
                    Edge ends = EntityManager.GetComponentData<Edge>(edge);
                    Entity nodeSide = ends.m_Start == node ? composition.m_StartNode : composition.m_EndNode;
                    text.Append($" node-composition {nodeSide.Index}");
                    if (nodeSide != Entity.Null && EntityManager.HasComponent<NetCompositionData>(nodeSide))
                    {
                        NetCompositionData data = EntityManager.GetComponentData<NetCompositionData>(nodeSide);
                        text.Append($" state {data.m_State}");
                    }
                    if (nodeSide != Entity.Null && EntityManager.HasComponent<NetCompositionMeshRef>(nodeSide))
                    {
                        text.Append($" mesh {EntityManager.GetComponentData<NetCompositionMeshRef>(nodeSide).m_Mesh.Index}");
                    }
                }
            }
            return text.ToString();
        }

        private int Batches(Entity entity)
        {
            return EntityManager.HasBuffer<MeshBatch>(entity) ? EntityManager.GetBuffer<MeshBatch>(entity, true).Length : -1;
        }
    }
}
