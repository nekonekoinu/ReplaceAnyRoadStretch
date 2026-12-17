using System;
using System.Collections.Generic;
using System.Reflection;

using Colossal.Mathematics;

using Game;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Tools;

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Where two road types meet at a node of just those two segments, the game makes it an intersection
    /// (CompositionSelectSystem sets General.Intersection where the two road types differ), and on roads whose
    /// directions are separate carriageways its lane builder (LaneSystem.CreateNodeCarLanes, or Traffic's copy
    /// TrafficLaneSystem) also connects each direction back into the other: a U-turn in the middle of the road.
    /// Those U-turn lanes (CarLaneFlags.UTurnLeft/UTurnRight) are removed, the way the lane builder itself
    /// removes lanes it no longer needs: marked Deleted, never destroyed outright.
    ///
    /// Runs at the start of Modification4B: ModificationBarrier4 has just built the lanes. Then, in this frame:
    /// LaneReferencesSystem takes Deleted lanes out of their owner's SubLane list and renumbers the owner's master
    /// and slave lanes (UpdateLaneIndicesJob, for updated owners); LaneOverlapSystem rebuilds the overlaps of the
    /// updated owner's lanes from that list; the pathfinding graph (LanesModifiedSystem, ModificationEnd) adds
    /// created lanes and then removes deleted ones; the entities go at the end of the frame.
    /// - Whole lane groups go together: a U-turn made of several lanes has a master lane and slave lanes that
    ///   find each other by their place in the owner's list (SlaveLane.m_MasterIndex). A group connects one
    ///   group of lanes to another, so a U-turn group holds only U-turns.
    /// - The owner is marked Updated if it is not already, so its list is renumbered.
    ///
    /// 1.10.0-1.10.3 destroyed lanes marked Created outright. Those include preview lanes the game has just
    /// turned into real ones (LaneSystem reuses a Temp lane: Temp off, Applied+Created+Updated on), which
    /// other data had pointed at through the preview; on 2026-12-10 the game crashed in its own Burst code
    /// writing to an entity that no longer existed, right after such a removal. 1.10.4 only forbade them.
    ///
    /// Which nodes: real nodes with exactly two road segments (a plain node of one road type gets no U-turns;
    /// dead ends and real intersections are left alone).
    ///
    /// Traffic: a node whose connections were edited with Traffic's lane connector carries its
    /// ModifiedLaneConnections buffer, one entry per source lane (edge, composition lane index) whose connections
    /// Traffic makes itself; TrafficLaneSystem skips the game's own connections for those lanes and builds the
    /// user's instead. The other lanes of the node still get the game's connections, U-turns included. When a
    /// segment of such a node is rebuilt (split by a partial replace, for one), Traffic drops the entries of the
    /// old segment, and the new segment's lanes get the game's U-turn back. 1.11.0 left every such node alone,
    /// and the U-turn stayed (2026-12-10). Now only U-turns from Traffic's lanes are kept: a node lane's start
    /// PathNode is (source edge index, segment index << 8 | composition lane index), the same pair Traffic keys
    /// its entries by (LaneEndKey: edge index and lane index).
    /// </summary>
    public class UTurnBlockSystem : GameSystemBase
    {
        private const string TrafficModifiedConnections = "Traffic.Components.LaneConnections.ModifiedLaneConnections";
        private const CarLaneFlags UTurn = CarLaneFlags.UTurnLeft | CarLaneFlags.UTurnRight;

        private RoadTaperSystem m_TaperSystem;
        private CityConfigurationSystem m_CityConfiguration;
        private EntityQuery m_ChangedLanes;
        private ComponentType m_TrafficEdited;
        private bool m_HasTraffic;
        private MethodInfo m_CollectTrafficLanes;   // CollectTrafficLanes<ModifiedLaneConnections>
        private FieldInfo m_TrafficLaneIndex;
        private FieldInfo m_TrafficEdge;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_CityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            m_ChangedLanes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<CarLane>(), ComponentType.ReadOnly<Owner>() },
                Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>() },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
            RequireForUpdate(m_ChangedLanes);
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_HasTraffic = false;
            try
            {
                foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type type = assembly.GetType(TrafficModifiedConnections, false);
                    if (type != null)
                    {
                        m_TrafficEdited = ComponentType.ReadOnly(type);
                        m_HasTraffic = true;
                        m_TrafficLaneIndex = type.GetField("laneIndex", BindingFlags.Public | BindingFlags.Instance);
                        m_TrafficEdge = type.GetField("edgeEntity", BindingFlags.Public | BindingFlags.Instance);
                        m_CollectTrafficLanes = null;
                        if (m_TrafficLaneIndex != null && m_TrafficLaneIndex.FieldType == typeof(int)
                            && m_TrafficEdge != null && m_TrafficEdge.FieldType == typeof(Entity))
                        {
                            m_CollectTrafficLanes = typeof(UTurnBlockSystem).GetMethod(nameof(CollectTrafficLanes), BindingFlags.NonPublic | BindingFlags.Static)
                                .MakeGenericMethod(type);
                        }
                        else
                        {
                            Mod.Log.Warn("Traffic's ModifiedLaneConnections has changed shape: U-turns at junctions edited with Traffic are left alone.");
                        }
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Looking for Traffic's lane connections failed: {e.Message}");
            }
        }

        /// <summary>The source lanes Traffic builds connections for at a node: (edge index << 32) | composition lane index.</summary>
        private static void CollectTrafficLanes<T>(EntityManager entityManager, Entity node, FieldInfo laneIndexField, FieldInfo edgeField, HashSet<long> output)
            where T : unmanaged, IBufferElementData
        {
            DynamicBuffer<T> buffer = entityManager.GetBuffer<T>(node, true);
            for (int i = 0; i < buffer.Length; i++)
            {
                object entry = buffer[i];
                int laneIndex = (int)laneIndexField.GetValue(entry);
                Entity edge = (Entity)edgeField.GetValue(entry);
                output.Add(SourceKey(edge.Index, laneIndex));
            }
        }

        private static long SourceKey(int edgeIndex, int laneIndex)
        {
            return ((long)edgeIndex << 32) | (uint)(laneIndex & 0xFF);
        }

        /// <summary>Null when the node was not edited with Traffic; an empty set when its entries cannot be read (keep everything).</summary>
        private HashSet<long> TrafficLanes(Entity node, Dictionary<Entity, HashSet<long>> cache)
        {
            if (!m_HasTraffic || !EntityManager.HasComponent(node, m_TrafficEdited))
            {
                return null;
            }
            if (cache.TryGetValue(node, out HashSet<long> lanes))
            {
                return lanes;
            }
            lanes = new HashSet<long>();
            if (m_CollectTrafficLanes != null)
            {
                try
                {
                    m_CollectTrafficLanes.Invoke(null, new object[] { EntityManager, node, m_TrafficLaneIndex, m_TrafficEdge, lanes });
                    lanes.Add(long.MinValue);   // marks a set that was read
                }
                catch (Exception e)
                {
                    Mod.Log.Warn($"Reading Traffic's lane connections at node {node.Index}:{node.Version} failed: {e.Message}");
                    lanes.Clear();
                }
            }
            cache[node] = lanes;
            return lanes;
        }

        /// <summary>A real node joining exactly two road segments (ConnectedEdge is up to date by Modification4B).</summary>
        private bool IsTwoRoadNode(Entity node)
        {
            return IsLiveNode(node) && CountRoads(node) == 2;
        }

        private bool IsLiveNode(Entity node)
        {
            return EntityManager.Exists(node) && !EntityManager.HasComponent<Temp>(node) && !EntityManager.HasComponent<Deleted>(node)
                && EntityManager.HasComponent<Node>(node) && EntityManager.HasBuffer<ConnectedEdge>(node);
        }

        /// <summary>The road segments at a node, or -1 if a segment that is not a road joins it.</summary>
        private int CountRoads(Entity node)
        {
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            int roads = 0;
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edge = connected[i].m_Edge;
                if (EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge))
                {
                    continue;
                }
                if (!EntityManager.HasComponent<Road>(edge))
                {
                    return -1;
                }
                roads++;
            }
            return roads;
        }

        protected override void OnUpdate()
        {
            if (Mod.Setting == null || Mod.Setting.Enabled)
            {
                LinkKerbLanes();
            }
            if (Mod.Setting != null && (!Mod.Setting.ForbidUTurns || !Mod.Setting.Enabled))
            {
                return;
            }
            var remove = new NativeParallelHashSet<Entity>(16, Allocator.Temp);
            var groups = new NativeParallelHashSet<long>(16, Allocator.Temp);      // (owner index << 32) | group
            var protectedGroups = new NativeParallelHashSet<long>(4, Allocator.Temp);
            var owners = new NativeParallelHashSet<Entity>(8, Allocator.Temp);
            var members = new List<(Entity Lane, long Group)>();
            Dictionary<Entity, HashSet<long>> trafficCache = null;
            int keptTraffic = 0;
            try
            {
                using (NativeArray<Entity> lanes = m_ChangedLanes.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity lane in lanes)
                    {
                        if ((EntityManager.GetComponentData<CarLane>(lane).m_Flags & UTurn) == 0)
                        {
                            continue;
                        }
                        Entity node = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                        if (!IsLiveNode(node))
                        {
                            Mod.Detail($"U-turn lane {lane.Index}:{lane.Version} left: its owner {node.Index}:{node.Version} is not a live node.");
                            continue;
                        }
                        if (CountRoads(node) != 2)
                        {
                            continue;
                        }
                        bool hasGroup = TryGetGroup(lane, out uint group);
                        if (IsTrafficManaged(lane, node, ref trafficCache, out string why))
                        {
                            keptTraffic++;
                            Mod.Detail($"U-turn lane {lane.Index}:{lane.Version} at node {node.Index}:{node.Version} left: {why}");
                            if (hasGroup)
                            {
                                protectedGroups.Add(GroupKey(node, group));
                            }
                            continue;
                        }
                        remove.Add(lane);
                        owners.Add(node);
                        if (hasGroup)
                        {
                            groups.Add(GroupKey(node, group));
                        }
                    }

                    if (remove.Count() == 0)
                    {
                        return;
                    }

                    // The rest of each U-turn group: among this frame's lanes and the owner's list. A group that also
                    // holds a lane Traffic makes is left whole: its master and slave lanes find each other by place.
                    if (groups.Count() > 0)
                    {
                        foreach (Entity lane in lanes)
                        {
                            CollectMember(lane, groups, protectedGroups, members, ref trafficCache);
                        }
                        foreach (Entity node in owners)
                        {
                            if (EntityManager.HasBuffer<SubLane>(node))
                            {
                                using (NativeArray<SubLane> subLanes = EntityManager.GetBuffer<SubLane>(node, true).ToNativeArray(Allocator.Temp))
                                {
                                    foreach (SubLane subLane in subLanes)
                                    {
                                        CollectMember(subLane.m_SubLane, groups, protectedGroups, members, ref trafficCache);
                                    }
                                }
                            }
                        }
                        foreach ((Entity lane, long group) in members)
                        {
                            if (!protectedGroups.Contains(group))
                            {
                                remove.Add(lane);
                            }
                        }
                        using (NativeArray<Entity> candidates = remove.ToNativeArray(Allocator.Temp))
                        {
                            foreach (Entity lane in candidates)
                            {
                                if (TryGetGroup(lane, out uint group) && protectedGroups.Contains(GroupKey(EntityManager.GetComponentData<Owner>(lane).m_Owner, group)))
                                {
                                    remove.Remove(lane);
                                    Mod.Detail($"U-turn lane {lane.Index}:{lane.Version} left: it shares its lane group with a connection Traffic makes.");
                                }
                            }
                        }
                        if (remove.Count() == 0)
                        {
                            return;
                        }
                    }
                }

                using (NativeArray<Entity> doomed = remove.ToNativeArray(Allocator.Temp))
                {
                    EntityManager.AddComponent<Deleted>(doomed);
                }
                int atTraffic = 0;
                foreach (Entity node in owners)
                {
                    if (m_HasTraffic && EntityManager.HasComponent(node, m_TrafficEdited))
                    {
                        atTraffic++;
                    }
                    if (!EntityManager.HasComponent<Updated>(node))
                    {
                        EntityManager.AddComponent<Updated>(node);
                    }
                }
                Mod.Detail($"Removed {remove.Count()} U-turn lane(s) at {owners.Count()} two-road junction(s)"
                    + (atTraffic > 0 ? $" ({atTraffic} of them edited with Traffic: only U-turns from lanes Traffic does not manage)" : string.Empty)
                    + (keptTraffic > 0 ? $"; {keptTraffic} made by Traffic left" : string.Empty) + ".");
            }
            finally
            {
                remove.Dispose();
                groups.Dispose();
                protectedGroups.Dispose();
                owners.Dispose();
            }
        }

        /// <summary>
        /// Whether Traffic makes this node lane: the node was edited with Traffic's lane connector and the lane starts
        /// at one of the source lanes listed there. If that list cannot be read, every lane there counts as Traffic's.
        /// </summary>
        private bool IsTrafficManaged(Entity lane, Entity node, ref Dictionary<Entity, HashSet<long>> cache, out string why)
        {
            why = null;
            if (!m_HasTraffic)
            {
                return false;
            }
            cache ??= new Dictionary<Entity, HashSet<long>>();
            HashSet<long> trafficLanes = TrafficLanes(node, cache);
            if (trafficLanes == null)
            {
                return false;
            }
            if (trafficLanes.Count == 0)
            {
                why = "Traffic's lane connections there could not be read.";
                return true;
            }
            PathNode start = EntityManager.GetComponentData<Lane>(lane).m_StartNode;
            if (trafficLanes.Contains(SourceKey(start.GetOwnerIndex(), start.GetLaneIndex())))
            {
                why = "Traffic makes the connections of its source lane (edited with the lane connector).";
                return true;
            }
            return false;
        }

        private void CollectMember(Entity lane, NativeParallelHashSet<long> groups, NativeParallelHashSet<long> protectedGroups, List<(Entity, long)> members,
            ref Dictionary<Entity, HashSet<long>> trafficCache)
        {
            if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) || EntityManager.HasComponent<Temp>(lane)
                || !EntityManager.HasComponent<CarLane>(lane) || !EntityManager.HasComponent<Owner>(lane) || !EntityManager.HasComponent<Lane>(lane)
                || !TryGetGroup(lane, out uint group))
            {
                return;
            }
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            long key = GroupKey(owner, group);
            if (!groups.Contains(key))
            {
                return;
            }
            members.Add((lane, key));
            if (IsTrafficManaged(lane, owner, ref trafficCache, out _))
            {
                protectedGroups.Add(key);
            }
        }

        // ---- turn lanes: the approaching lanes linked to the through lanes (1.16.0, 1.16.1) ----

        /// <summary>
        /// At a turn-lane junction where the approaching road would need moving more than RoadTaperSystem
        /// .MaxTurnLaneMove for its lanes to run on into the through lanes (RoadTaperSystem.TryGetKerbLink), the road is
        /// left where it is and the game's lane connections are changed instead (the user's request of 2026-12-16).
        ///
        /// The game connects one group of lanes to the next as slave lanes of one lane group (LaneSystem
        /// .CreateNodeCarLanes): where lanes are added, every onward lane gets one slave lane, from the approaching lane
        /// nearest it; those of the block of onward lanes that lines up best are the main ones, the others are marked
        /// as merging (SlaveLaneFlags.MergingLane) and unsafe (CarLaneFlags.Unsafe). Here the block is moved to the
        /// kerb: counting both from the kerb, onward lane i is reached from approaching lane i (the main connections,
        /// the through lanes), and the lanes added on the centre side (the turn lanes) from the approaching lane
        /// nearest the centre, as branches. A slave lane that then starts from another approaching lane gets that
        /// lane's start (Lane.m_StartNode) and a curve fitted again as the game fits it (NetUtils.FitCurve from the
        /// approaching lane's end to the onward lane's start, the same directions); 1.16.0 only swapped the marks,
        /// which is all a single approaching lane needs. The lane overlaps and shared counts are worked out later in
        /// the frame (LaneOverlapSystem), the pathfinding graph takes the lanes as they are at ModificationEnd.
        /// Done each time the game builds the junction's lanes (start of Modification4B). Lanes Traffic makes are left
        /// alone.
        /// </summary>
        private void LinkKerbLanes()
        {
            if (!m_TaperSystem.HasKerbLinks)
            {
                return;
            }
            var nodes = new HashSet<Entity>();
            using (NativeArray<Entity> lanes = m_ChangedLanes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity lane in lanes)
                {
                    Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (m_TaperSystem.TryGetKerbLink(owner, out _))
                    {
                        nodes.Add(owner);
                    }
                }
            }
            Dictionary<Entity, HashSet<long>> trafficCache = null;
            foreach (Entity node in nodes)
            {
                if (m_TaperSystem.TryGetKerbLink(node, out Entity approaching) && IsLiveNode(node) && EntityManager.HasBuffer<SubLane>(node))
                {
                    try
                    {
                        LinkKerbLane(node, approaching, ref trafficCache);
                    }
                    catch (Exception e)
                    {
                        Mod.Log.Warn($"Turn lane at node {node.Index}:{node.Version}: linking the lanes failed: {e.Message}");
                    }
                }
            }
        }

        private struct LinkLane
        {
            public Entity Lane;
            public PathNode Start;
            public float3 StartPosition;
            public float3 StartWay;    // the way driven, at the start
            public float3 EndPosition;
            public float3 EndWay;
            public bool Main;          // not merging
        }

        private void LinkKerbLane(Entity node, Entity approaching, ref Dictionary<Entity, HashSet<long>> trafficCache)
        {
            bool leftHand = m_CityConfiguration.leftHandTraffic;
            var groups = new Dictionary<uint, List<LinkLane>>();
            using (NativeArray<SubLane> subLanes = EntityManager.GetBuffer<SubLane>(node, true).ToNativeArray(Allocator.Temp))
            {
                foreach (SubLane subLane in subLanes)
                {
                    Entity lane = subLane.m_SubLane;
                    if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) || EntityManager.HasComponent<Temp>(lane)
                        || !EntityManager.HasComponent<CarLane>(lane) || !EntityManager.HasComponent<SlaveLane>(lane) || !EntityManager.HasComponent<Lane>(lane)
                        || !EntityManager.HasComponent<Curve>(lane)
                        || !(EntityManager.HasComponent<Created>(lane) || EntityManager.HasComponent<Updated>(lane)))
                    {
                        continue;
                    }
                    Lane data = EntityManager.GetComponentData<Lane>(lane);
                    if (data.m_StartNode.GetOwnerIndex() != approaching.Index || (EntityManager.GetComponentData<CarLane>(lane).m_Flags & (CarLaneFlags.Forbidden | UTurn)) != 0)
                    {
                        continue;
                    }
                    Bezier4x3 curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                    float3 startWay = MathUtils.StartTangent(curve);
                    float3 endWay = MathUtils.EndTangent(curve);
                    uint group = EntityManager.GetComponentData<SlaveLane>(lane).m_Group;
                    if (!groups.TryGetValue(group, out List<LinkLane> list))
                    {
                        groups[group] = list = new List<LinkLane>();
                    }
                    list.Add(new LinkLane
                    {
                        Lane = lane,
                        Start = data.m_StartNode,
                        StartPosition = curve.a,
                        StartWay = MathUtils.Normalize(startWay, startWay.xz),
                        EndPosition = curve.d,
                        EndWay = MathUtils.Normalize(endWay, endWay.xz),
                        Main = (EntityManager.GetComponentData<SlaveLane>(lane).m_Flags & SlaveLaneFlags.MergingLane) == 0,
                    });
                }
            }
            foreach (KeyValuePair<uint, List<LinkLane>> pair in groups)
            {
                List<LinkLane> targets = pair.Value;
                // The approaching lanes of the group, each with its end (where its connections start).
                var sources = new List<LinkLane>();
                float2 way = float2.zero;
                foreach (LinkLane lane in targets)
                {
                    way += lane.StartWay.xz;
                    if (!sources.Exists(s => s.Start.Equals(lane.Start)))
                    {
                        sources.Add(lane);
                    }
                }
                if (sources.Count < 1 || targets.Count <= sources.Count)
                {
                    continue;   // no lane added in this group
                }
                way = math.normalizesafe(way);
                float2 kerb = leftHand ? new float2(-way.y, way.x) : new float2(way.y, -way.x);
                sources.Sort((x, y) => math.dot(y.StartPosition.xz, kerb).CompareTo(math.dot(x.StartPosition.xz, kerb)));   // kerb first
                targets.Sort((x, y) => math.dot(y.EndPosition.xz, kerb).CompareTo(math.dot(x.EndPosition.xz, kerb)));
                int n = sources.Count;
                bool already = true;
                for (int i = 0; i < targets.Count; i++)
                {
                    LinkLane wanted = sources[math.min(i, n - 1)];
                    if (!targets[i].Start.Equals(wanted.Start) || targets[i].Main != (i < n))
                    {
                        already = false;
                        break;
                    }
                }
                if (already)
                {
                    continue;
                }
                bool traffic = false;
                foreach (LinkLane source in sources)
                {
                    if (IsTrafficManaged(source.Lane, node, ref trafficCache, out _))
                    {
                        traffic = true;
                        break;
                    }
                }
                if (traffic)
                {
                    continue;
                }
                int rerouted = 0;
                for (int i = 0; i < targets.Count; i++)
                {
                    LinkLane target = targets[i];
                    LinkLane from = sources[math.min(i, n - 1)];
                    bool main = i < n;
                    if (!target.Start.Equals(from.Start))
                    {
                        Lane data = EntityManager.GetComponentData<Lane>(target.Lane);
                        data.m_StartNode = from.Start;
                        EntityManager.SetComponentData(target.Lane, data);
                        Curve curve = EntityManager.GetComponentData<Curve>(target.Lane);
                        curve.m_Bezier = NetUtils.FitCurve(from.StartPosition, from.StartWay, target.EndWay, target.EndPosition);
                        curve.m_Length = MathUtils.Length(curve.m_Bezier);
                        EntityManager.SetComponentData(target.Lane, curve);
                        CarLane car = EntityManager.GetComponentData<CarLane>(target.Lane);
                        Entity prefab = EntityManager.HasComponent<Game.Prefabs.PrefabRef>(target.Lane) ? EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(target.Lane).m_Prefab : Entity.Null;
                        if (prefab != Entity.Null && EntityManager.HasComponent<Game.Prefabs.NetLaneData>(prefab))
                        {
                            car.m_Curviness = NetUtils.CalculateCurviness(curve, EntityManager.GetComponentData<Game.Prefabs.NetLaneData>(prefab).m_Width);
                        }
                        EntityManager.SetComponentData(target.Lane, car);
                        rerouted++;
                    }
                    if (target.Main != main)
                    {
                        SlaveLane slave = EntityManager.GetComponentData<SlaveLane>(target.Lane);
                        CarLane car = EntityManager.GetComponentData<CarLane>(target.Lane);
                        if (main)
                        {
                            slave.m_Flags &= ~SlaveLaneFlags.MergingLane;
                            car.m_Flags &= ~CarLaneFlags.Unsafe;
                        }
                        else
                        {
                            slave.m_Flags |= SlaveLaneFlags.MergingLane;
                            car.m_Flags |= CarLaneFlags.Unsafe;
                        }
                        EntityManager.SetComponentData(target.Lane, slave);
                        EntityManager.SetComponentData(target.Lane, car);
                    }
                }
                Mod.Detail($"Turn lane at node {node.Index}:{node.Version}: {n} approaching lane(s) linked to the through lanes of {targets.Count} ({rerouted} connection(s) now start from another lane).");
            }
        }

        private static long GroupKey(Entity owner, uint group)
        {
            return ((long)owner.Index << 32) | group;
        }

        private bool TryGetGroup(Entity lane, out uint group)
        {
            if (EntityManager.HasComponent<MasterLane>(lane))
            {
                group = EntityManager.GetComponentData<MasterLane>(lane).m_Group;
                return true;
            }
            if (EntityManager.HasComponent<SlaveLane>(lane))
            {
                group = EntityManager.GetComponentData<SlaveLane>(lane).m_Group;
                return true;
            }
            group = 0;
            return false;
        }
    }
}
