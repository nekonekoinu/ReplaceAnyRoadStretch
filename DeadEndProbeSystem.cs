using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

using Game;
using Game.Common;
using Game.Net;
using Game.Notifications;
using Game.Pathfind;
using Game.Prefabs;

using Unity.Collections;
using Unity.Entities;

using CarLane = Game.Net.CarLane;
using ConnectedEdge = Game.Net.ConnectedEdge;
using Edge = Game.Net.Edge;
using EdgeLane = Game.Net.EdgeLane;
using Lane = Game.Net.Lane;
using MasterLane = Game.Net.MasterLane;
using SlaveLane = Game.Net.SlaveLane;
using SubLane = Game.Net.SubLane;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Diagnostics, with the detailed log on only (1.21.1): each "Dead end" warning the game shows on a lane is logged
    /// once, with the node it ends at, whether this mod tapers that node, which other mods' data the node carries, and
    /// whether the node's lanes reach the lane's end now (if they do, the warning is a stale one: the game checks a node
    /// only when it is rebuilt, ConnectionWarningSystem at ModificationEnd). Seen on 12/17: warnings appeared on
    /// highways near a new merge and stayed; one went away when Traffic's lane connector selected its node.
    /// </summary>
    public partial class DeadEndProbeSystem : GameSystemBase
    {
        private const int Interval = 60;

        private static readonly FieldInfo s_SearchKey = typeof(PathNode).GetField("m_SearchKey", BindingFlags.NonPublic | BindingFlags.Instance);

        private EntityQuery m_Icons;
        private EntityQuery m_TrafficConfig;
        private RoadTaperSystem m_TaperSystem;
        private PrefabSystem m_PrefabSystem;
        private readonly HashSet<Entity> m_Seen = new HashSet<Entity>();
        private int m_Frame;
        private bool m_Watching;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Icons = GetEntityQuery(ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Owner>(), ComponentType.Exclude<Deleted>());
            m_TrafficConfig = GetEntityQuery(ComponentType.ReadOnly<TrafficConfigurationData>());
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
        }

        protected override void OnUpdate()
        {
            if (!Mod.Detailed)
            {
                m_Seen.Clear();
                m_Watching = false;
                return;
            }
            if (m_Watching && ++m_Frame < Interval)
            {
                return;
            }
            m_Frame = 0;
            bool first = !m_Watching;
            m_Watching = true;
            if (m_TrafficConfig.IsEmptyIgnoreFilter)
            {
                return;
            }
            Entity deadEnd;
            using (NativeArray<TrafficConfigurationData> configs = m_TrafficConfig.ToComponentDataArray<TrafficConfigurationData>(Allocator.Temp))
            {
                deadEnd = configs[0].m_DeadEndNotification;
            }
            var now = new HashSet<Entity>();
            using (NativeArray<Entity> icons = m_Icons.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity icon in icons)
                {
                    if (EntityManager.GetComponentData<PrefabRef>(icon).m_Prefab != deadEnd)
                    {
                        continue;
                    }
                    now.Add(icon);
                    if (m_Seen.Add(icon))
                    {
                        string text;
                        try
                        {
                            text = Describe(icon, first);
                        }
                        catch (Exception e)
                        {
                            text = $"Dead end check: warning {icon.Index}:{icon.Version}: could not be described ({e.GetType().Name}: {e.Message})";
                        }
                        Mod.Log.Info(text);
                    }
                }
            }
            var gone = new List<Entity>();
            foreach (Entity icon in m_Seen)
            {
                if (!now.Contains(icon))
                {
                    gone.Add(icon);
                }
            }
            foreach (Entity icon in gone)
            {
                m_Seen.Remove(icon);
                Mod.Log.Info($"Dead end check: warning {icon.Index}:{icon.Version} is gone.");
            }
        }

        private string Describe(Entity icon, bool first)
        {
            var text = new StringBuilder();
            Icon data = EntityManager.GetComponentData<Icon>(icon);
            bool atEnd = (data.m_Flags & IconFlags.SecondaryLocation) != 0;
            Entity lane = EntityManager.GetComponentData<Owner>(icon).m_Owner;
            text.Append($"Dead end check: warning {icon.Index}:{icon.Version}{(first ? " (already there)" : " (new)")} at ({data.m_Location.x:F1}, {data.m_Location.z:F1}) on the {(atEnd ? "end" : "start")} of lane {lane.Index}:{lane.Version}");
            if (!EntityManager.Exists(lane) || !EntityManager.HasComponent<Lane>(lane) || !EntityManager.HasComponent<EdgeLane>(lane) || !EntityManager.HasComponent<Owner>(lane))
            {
                text.Append(": not a lane of a road segment (").Append(Components(lane, false)).Append(')');
                return text.ToString();
            }
            Lane laneData = EntityManager.GetComponentData<Lane>(lane);
            EdgeLane edgeLane = EntityManager.GetComponentData<EdgeLane>(lane);
            Entity edge = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            float delta = atEnd ? edgeLane.m_EdgeDelta.y : edgeLane.m_EdgeDelta.x;
            Entity node = delta == 0f ? ends.m_Start : ends.m_End;
            Entity otherNode = delta == 0f ? ends.m_End : ends.m_Start;
            PathNode target = atEnd ? laneData.m_EndNode : laneData.m_StartNode;
            text.Append(EntityManager.HasComponent<MasterLane>(lane) ? " (master lane)" : EntityManager.HasComponent<SlaveLane>(lane) ? " (slave lane)" : "");
            text.Append($", segment {edge.Index}:{edge.Version} {Name(edge)}, at node {node.Index}:{node.Version} (lane end {Key(target)})");

            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            text.Append($". The node joins {connected.Length} segment(s):");
            for (int i = 0; i < connected.Length; i++)
            {
                Entity other = connected[i].m_Edge;
                text.Append(' ').Append(other == edge ? "[this]" : "").Append($"{other.Index}:{other.Version} {Name(other)}");
            }
            text.Append($"; tapered by this mod: {(m_TaperSystem.IsTapered(node) ? "yes" : "no")} (the segment's other end {otherNode.Index}:{otherNode.Version}: {(m_TaperSystem.IsTapered(otherNode) ? "yes" : "no")})");
            text.Append($"; node state: {Components(node, true)}");

            // The check the game makes (ConnectionWarningSystem.CheckNodeConnections): a car lane of the node that is
            // not a slave lane starts or ends at the lane's end, or a lane of another segment continues from it.
            bool covered = false;
            var near = new List<string>();
            int carLanes = 0;
            if (EntityManager.HasBuffer<SubLane>(node))
            {
                DynamicBuffer<SubLane> subLanes = EntityManager.GetBuffer<SubLane>(node, true);
                for (int i = 0; i < subLanes.Length; i++)
                {
                    Entity nodeLane = subLanes[i].m_SubLane;
                    if (!EntityManager.HasComponent<CarLane>(nodeLane) || !EntityManager.HasComponent<Lane>(nodeLane))
                    {
                        continue;
                    }
                    carLanes++;
                    Lane nl = EntityManager.GetComponentData<Lane>(nodeLane);
                    bool slave = EntityManager.HasComponent<SlaveLane>(nodeLane);
                    bool touches = nl.m_StartNode.OwnerEquals(target) || nl.m_EndNode.OwnerEquals(target);
                    if (!slave && (nl.m_StartNode.Equals(target) || nl.m_EndNode.Equals(target)))
                    {
                        covered = true;
                    }
                    if (touches && near.Count < 12)
                    {
                        string role = EntityManager.HasComponent<MasterLane>(nodeLane) ? "master" : slave ? "slave" : "lane";
                        string deleted = EntityManager.HasComponent<Deleted>(nodeLane) ? " deleted" : "";
                        near.Add($"{role}{deleted} {nodeLane.Index} {Key(nl.m_StartNode)}->{Key(nl.m_EndNode)}");
                    }
                }
            }
            else
            {
                text.Append("; the node has no lanes");
            }
            for (int i = 0; i < connected.Length && !covered; i++)
            {
                Entity other = connected[i].m_Edge;
                if (other == edge || !EntityManager.HasBuffer<SubLane>(other))
                {
                    continue;
                }
                DynamicBuffer<SubLane> otherLanes = EntityManager.GetBuffer<SubLane>(other, true);
                for (int j = 0; j < otherLanes.Length; j++)
                {
                    Entity otherLane = otherLanes[j].m_SubLane;
                    if (EntityManager.HasComponent<Lane>(otherLane))
                    {
                        Lane ol = EntityManager.GetComponentData<Lane>(otherLane);
                        if (ol.m_StartNode.Equals(target) || ol.m_EndNode.Equals(target))
                        {
                            covered = true;
                            break;
                        }
                    }
                }
            }
            text.Append($"; node car lanes: {carLanes}, reaching this segment: {(near.Count == 0 ? "none" : string.Join(", ", near))}");
            text.Append(covered
                ? ". Connected now: yes (the warning is stale)."
                : ". Connected now: no.");
            return text.ToString();
        }

        /// <summary>A lane end as the game keys it: owner index, lane index, curve position and the raw key.</summary>
        private static string Key(PathNode node)
        {
            string raw = "";
            try
            {
                if (s_SearchKey != null)
                {
                    raw = " #" + ((ulong)s_SearchKey.GetValue(node)).ToString("x");
                }
            }
            catch
            {
            }
            return $"[{node.GetOwnerIndex()}/{node.GetLaneIndex()} t{node.GetCurvePos():0.##}{raw}]";
        }

        private string Name(Entity entity)
        {
            try
            {
                if (EntityManager.HasComponent<PrefabRef>(entity)
                    && m_PrefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabRef>(entity), out PrefabBase prefab))
                {
                    return prefab.name;
                }
            }
            catch
            {
            }
            return "?";
        }

        /// <summary>The entity's components: all of them, or (onlyNotable) the state tags and those of other mods.</summary>
        private string Components(Entity entity, bool onlyNotable)
        {
            if (!EntityManager.Exists(entity))
            {
                return "does not exist";
            }
            var names = new List<string>();
            using (NativeArray<ComponentType> types = EntityManager.GetComponentTypes(entity, Allocator.Temp))
            {
                foreach (ComponentType type in types)
                {
                    Type managed = type.GetManagedType();
                    string name = managed != null ? managed.FullName : type.ToString();
                    if (!onlyNotable)
                    {
                        names.Add(managed != null ? managed.Name : name);
                        continue;
                    }
                    bool state = name == typeof(Updated).FullName || name == typeof(Created).FullName || name == typeof(Deleted).FullName
                        || name == typeof(Game.Tools.Temp).FullName || name == typeof(BatchesUpdated).FullName;
                    bool foreign = !name.StartsWith("Game.") && !name.StartsWith("Colossal.") && !name.StartsWith("Unity.");
                    if (state || foreign)
                    {
                        names.Add(managed != null ? (foreign ? managed.FullName : managed.Name) : name);
                    }
                }
            }
            return names.Count == 0 ? "nothing notable" : string.Join(", ", names);
        }
    }
}
