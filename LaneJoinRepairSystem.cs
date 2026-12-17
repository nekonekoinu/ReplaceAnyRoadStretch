using System.Collections.Generic;

using Game;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Tools;

using Unity.Collections;
using Unity.Entities;

using CarLane = Game.Net.CarLane;
using ConnectedEdge = Game.Net.ConnectedEdge;
using Edge = Game.Net.Edge;
using EdgeLane = Game.Net.EdgeLane;
using Lane = Game.Net.Lane;
using SubLane = Game.Net.SubLane;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Repairs, once after a city is loaded, the nodes where two segments' lanes no longer meet (1.22.0).
    ///
    /// At a node joining two segments that need no lanes of their own, the game skips the node's lanes and keys both
    /// segments' lane ends by the node (LaneReferencesSystem.FixSkippedLanesJob). Up to 1.21.x this mod marked a segment
    /// Updated without its far node (see RoadTaperSystem.MarkUpdatedWithEnds): the segment got lane ends keyed by itself
    /// again while its partner kept the node's keys, so the lanes stopped meeting there (the game's "Dead end", and no
    /// vehicle drives through). Such a node, with no car lanes and lane ends of both kinds, is marked Updated with its
    /// segments (and their far nodes), and the game builds it again as it should be. Checked again a little later.
    /// </summary>
    public class LaneJoinRepairSystem : GameSystemBase
    {
        private const int DelayFrames = 90;     // after the load's own rebuild (RoadTaperSystem) has settled
        private const int RecheckFrames = 60;

        private EntityQuery m_Nodes;
        private int m_DueFrame = -1;
        private int m_RecheckFrame = -1;
        private int m_Repaired;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Nodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>(), ComponentType.ReadOnly<SubLane>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        protected override void OnGameLoaded(Colossal.Serialization.Entities.Context serializationContext)
        {
            base.OnGameLoaded(serializationContext);
            m_DueFrame = UnityEngine.Time.frameCount + DelayFrames;
            m_RecheckFrame = -1;
        }

        protected override void OnUpdate()
        {
            int frame = UnityEngine.Time.frameCount;
            if (m_DueFrame >= 0 && frame >= m_DueFrame)
            {
                m_DueFrame = -1;
                List<Entity> broken = FindBroken();
                m_Repaired = broken.Count;
                if (broken.Count > 0)
                {
                    foreach (Entity node in broken)
                    {
                        RoadTaperSystem.MarkUpdatedWithEnds(EntityManager, node);
                        using (NativeArray<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true).ToNativeArray(Allocator.Temp))
                        {
                            foreach (ConnectedEdge edge in connected)
                            {
                                RoadTaperSystem.MarkUpdatedWithEnds(EntityManager, edge.m_Edge);
                            }
                        }
                    }
                    Mod.Log.Info($"Lane repair: {broken.Count} node(s) where two segments' lanes no longer met (left by versions before 1.22.0) are rebuilt: {List(broken)}.");
                    m_RecheckFrame = frame + RecheckFrames;
                }
                else
                {
                    Mod.Detail("Lane repair: every node joining two segments without lanes of its own has their lanes meeting.");
                }
            }
            if (m_RecheckFrame >= 0 && frame >= m_RecheckFrame)
            {
                m_RecheckFrame = -1;
                List<Entity> left = FindBroken();
                Mod.Log.Info(left.Count == 0
                    ? $"Lane repair: all {m_Repaired} node(s) rebuilt; the lanes meet there now."
                    : $"Lane repair: {left.Count} of {m_Repaired} node(s) still have lanes that do not meet: {List(left)}.");
                m_Watched.Clear();
                m_Watched.UnionWith(left);
            }
            // With the detailed log on: nodes that break while playing are logged (not repaired), to find any other cause.
            if (Mod.Detailed && m_DueFrame < 0 && m_RecheckFrame < 0 && ++m_WatchRound >= WatchEvery)
            {
                m_WatchRound = 0;
                List<Entity> now = FindBroken();
                var fresh = new List<Entity>();
                foreach (Entity node in now)
                {
                    if (!m_Watched.Contains(node))
                    {
                        fresh.Add(node);
                    }
                }
                if (fresh.Count > 0)
                {
                    Mod.Log.Info($"Lane repair watch: {fresh.Count} node(s) where two segments' lanes do not meet appeared: {List(fresh)}.");
                }
                m_Watched.Clear();
                m_Watched.UnionWith(now);
            }
        }

        private const int WatchEvery = 300;
        private int m_WatchRound;
        private readonly HashSet<Entity> m_Watched = new HashSet<Entity>();

        /// <summary>Nodes joining two segments, with no car lanes, where one segment's lane ends are keyed by the node and the other's by itself.</summary>
        private List<Entity> FindBroken()
        {
            var broken = new List<Entity>();
            using (NativeArray<Entity> nodes = m_Nodes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                    if (connected.Length != 2 || HasCarLanes(node))
                    {
                        continue;
                    }
                    int byNode = 0;
                    int bySegment = 0;
                    for (int i = 0; i < connected.Length; i++)
                    {
                        Count(connected[i].m_Edge, node, ref byNode, ref bySegment);
                    }
                    if (byNode > 0 && bySegment > 0)
                    {
                        broken.Add(node);
                    }
                }
            }
            return broken;
        }

        private bool HasCarLanes(Entity owner)
        {
            DynamicBuffer<SubLane> lanes = EntityManager.GetBuffer<SubLane>(owner, true);
            for (int i = 0; i < lanes.Length; i++)
            {
                if (EntityManager.HasComponent<CarLane>(lanes[i].m_SubLane))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>The segment's car lane ends at the node: keyed by the node, or by the segment itself.</summary>
        private void Count(Entity edge, Entity node, ref int byNode, ref int bySegment)
        {
            if (!EntityManager.Exists(edge) || EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge)
                || !EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasBuffer<SubLane>(edge))
            {
                return;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            DynamicBuffer<SubLane> lanes = EntityManager.GetBuffer<SubLane>(edge, true);
            for (int i = 0; i < lanes.Length; i++)
            {
                Entity lane = lanes[i].m_SubLane;
                if (!EntityManager.HasComponent<CarLane>(lane) || !EntityManager.HasComponent<Lane>(lane) || !EntityManager.HasComponent<EdgeLane>(lane))
                {
                    continue;
                }
                Lane data = EntityManager.GetComponentData<Lane>(lane);
                EdgeLane edgeLane = EntityManager.GetComponentData<EdgeLane>(lane);
                for (int side = 0; side < 2; side++)
                {
                    float delta = side == 0 ? edgeLane.m_EdgeDelta.x : edgeLane.m_EdgeDelta.y;
                    Entity at = delta == 0f ? ends.m_Start : delta == 1f ? ends.m_End : Entity.Null;
                    if (at != node)
                    {
                        continue;
                    }
                    PathNode end = side == 0 ? data.m_StartNode : data.m_EndNode;
                    int owner = end.GetOwnerIndex();
                    if (owner == node.Index)
                    {
                        byNode++;
                    }
                    else if (owner == edge.Index)
                    {
                        bySegment++;
                    }
                }
            }
        }

        private static string List(List<Entity> nodes)
        {
            var names = new List<string>();
            for (int i = 0; i < nodes.Count && i < 20; i++)
            {
                names.Add($"{nodes[i].Index}:{nodes[i].Version}");
            }
            return string.Join(", ", names) + (nodes.Count > 20 ? ", ..." : "");
        }
    }
}
