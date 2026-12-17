using System;
using System.Collections.Generic;

using Colossal.Mathematics;
using Colossal.Serialization.Entities;

using Game;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Runs right after Game.Net.GeometrySystem. Where two road segments meet at a plain node (exactly two
    /// segments, no crosswalk, traffic lights or roundabout) and the car lanes change in number or jump
    /// sideways, it cuts both segments back and stretches the node between them (see TaperGeometry).
    /// LaneSystem, the lane markings and the street furniture all run later in the same frame and are
    /// built from this geometry, so they follow the taper.
    ///
    /// Tool previews (Temp) are tapered too. Per-junction lengths come from the row this mod adds to the
    /// road tool's options: whatever the road tool builds or rebuilds gets the row's value. They are kept in
    /// the save (this system is IDefaultSerializable; a save loaded without the mod just skips the data).
    /// The geometry itself is never saved, so a city loaded without this mod looks as before.
    /// </summary>
    public class RoadTaperSystem : GameSystemBase, IDefaultSerializable, ISerializable
    {
        /// <summary>Tool row value: use the global length (and drop any per-junction length on apply).</summary>
        public const int ToolDefault = -1;

        /// <summary>Tool row / per-junction value: no taper here.</summary>
        public const int ToolOff = 0;

        public const int MaxLength = 300;

        /// <summary>Shortest length the road tool row sets (1.12.3): below 10 m a taper hardly shows. The options' sliders start there too.</summary>
        public const int MinLength = 10;

        private const int SaveVersion = 4;   // 2: turn-lane junctions after the lengths; 3: per-junction placements after those; 4: lane alignments after those (1.14.0)
        private const float TurnLaneMargin = 0.35f;
        // 1.16.0: a turn lane's approaching road is moved sideways only up to this; where more is needed (two lanes
        // gained, 1.8 m: the road dipped and came back, 2026-12-16), it is left where it is and its lanes are connected
        // to the through lanes instead (KerbLinks, UTurnBlockSystem.LinkKerbLanes; any number of lanes since 1.16.1).
        private const float MaxTurnLaneMove = 0.5f;   // metres the approaching lane must be nearer the through lane   // 2: turn-lane junctions after the lengths
        private const string ShltSystemType = "TransitionsAutoroute.TaperSystem";
        private const string ShltModType = "TransitionsAutoroute.Mod";

        private struct Leg
        {
            public Entity Edge;
            public bool AtStart;
            public Segment RoadBefore;
            public EdgeNodeGeometry NodeBefore;
            public Segment RoadAfter;
            public EdgeNodeGeometry NodeAfter;
            public float3 Held;   // the whole piece moved sideways by this (1.13.27; zero when it eases back instead)
            public float3 HeldMiddle;   // ...and by this at the segment's middle (1.14.4: the left of the way there)
            public bool OneSided;       // the stretch ends at a crossing or branch, where it eases back (1.14.6)
            public bool Extended;       // the split between the segment's halves moved away from the junction (1.17.0)
            public Segment NearOriginal; // ...the near half as the game made it (RoadBefore is then the longer one)
            public Segment FarBefore;    // ...the other half as the game made it
            public Segment FarAfter;     // ...and as written, shorter
        }

        private struct Junction
        {
            public Leg A;
            public Leg B;
        }

        private struct LegInfo
        {
            public Leg Leg;
            public bool Highway;
            public float Width;
            public float3 MouthLeft;
            public float3 MouthRight;
            public int TwoWay;
            public List<float> TowardOther;   // lanes driving from this leg into the other (fractions, then lateral positions)
            public List<float> FromOther;     // lanes driving from the other leg into this one
        }

        private static bool s_RebuildRequested;
        private static bool s_PreviewDirty;

        public static RoadTaperSystem Instance { get; private set; }

        public static int AppliedCount { get; private set; }

        /// <summary>SHLT's system was found in this session.</summary>
        public static bool ShltPresent { get; private set; }

        /// <summary>This mod tapers highway-to-highway junctions in the city loaded now (fixed when a city loads).</summary>
        public static bool OwnHighways { get; private set; } = true;

        // 1.20.1 (the user, 2026-12-17: 15 m chosen for a road was still 15 m with a highway selected): the row keeps
        // one value for highways and one for other roads, and shows the one of the road type the road tool places.
        private static int s_RoadToolValue = ToolDefault;
        private static int s_HighwayToolValue = ToolDefault;

        /// <summary>The road tool places a highway (RoadFlags.UseHighwayRules): the row shows the highways' value.</summary>
        public static bool ToolHighway { get; private set; }

        /// <summary>Value of the road tool row (ToolDefault, ToolOff or metres), for the road type the road tool places.</summary>
        public static int ToolValue => ToolHighway ? s_HighwayToolValue : s_RoadToolValue;

        public static void SetToolValue(int value)
        {
            if (value > ToolOff)
            {
                value = math.clamp(value, MinLength, MaxLength);
            }
            if (ToolValue != value)
            {
                if (ToolHighway)
                {
                    s_HighwayToolValue = value;
                }
                else
                {
                    s_RoadToolValue = value;
                }
                s_PreviewDirty = true;
            }
        }

        /// <summary>The road type the road tool places now (see ToolValue).</summary>
        public static void SetToolHighway(bool highway)
        {
            if (ToolHighway != highway)
            {
                ToolHighway = highway;
                s_PreviewDirty = true;
            }
        }

        /// <summary>
        /// The road tool row's turn-lane switch: where a two-way road gains lanes in one direction, keep that
        /// direction's kerb in line so the lane appears on the centre side (a right-turn lane in left-hand
        /// traffic, a left-turn lane in right-hand traffic) and the approaching lane runs on into the through
        /// lane, which the game then connects it to (it joins lanes that line up).
        /// </summary>
        public static bool ToolTurnLane { get; private set; }

        public static void SetToolTurnLane(bool value)
        {
            if (ToolTurnLane != value)
            {
                ToolTurnLane = value;
                s_PreviewDirty = true;
            }
        }

        /// <summary>
        /// The road tool row's lane alignment on one-way roads (1.14.0, the user's request of 2026-12-16): which road
        /// edge stays in line where lanes are added or dropped. ToolSideOption follows the option (OneWayLaneSide);
        /// otherwise a LaneSide (Left: lanes added on the left, the right edge in line; Right: the other way round;
        /// Even: both edges move). Stored per junction (m_LaneSides). Both ends of a stretch replaced take the same
        /// value, so a one-way stretch whose two ends mirror each other is moved as a whole (1.13.27), without a wave.
        /// </summary>
        public const int ToolSideOption = -1;

        public static int ToolLaneSide { get; private set; } = ToolSideOption;

        public static void SetToolLaneSide(int value)
        {
            value = value < 0 || value > (int)LaneSide.Even ? ToolSideOption : value;
            if (ToolLaneSide != value)
            {
                ToolLaneSide = value;
                s_PreviewDirty = true;
            }
        }

        /// <summary>
        /// The taper row's "outside" switch (1.13.4, kept in the settings): junctions the road tool replaces in Replace
        /// mode take the whole taper out of the road that was not replaced, so the stretch replaced keeps its full
        /// width end to end and the taper follows it. Stored per junction (m_Placements).
        /// </summary>
        public static bool ToolOutside => Mod.Setting == null || Mod.Setting.TaperOutsideReplaced;

        /// <summary>Redo the tool's preview tapers (a tool row switch changed).</summary>
        public static void RefreshPreview()
        {
            s_PreviewDirty = true;
        }

        /// <summary>The node pieces of a junction this mod tapers now, as written (TerrainRefreshSystem's spike check).</summary>
        internal bool TryGetJunctionPieces(Entity node, out EdgeNodeGeometry pieceA, out EdgeNodeGeometry pieceB)
        {
            if (m_Applied.TryGetValue(node, out Junction junction))
            {
                pieceA = junction.A.NodeAfter;
                pieceB = junction.B.NodeAfter;
                return true;
            }
            pieceA = default;
            pieceB = default;
            return false;
        }

        /// <summary>
        /// Leaves a junction with the game's own shape (no taper) until it is edited, and has the game rebuild it
        /// next frame (TaperSettleSystem): TerrainRefreshSystem, when the ground under its taper rises in a spike
        /// (1.13.16).
        /// </summary>
        internal void LeaveUntapered(Entity node)
        {
            m_Frozen.Add(node);
            m_LoopTrack.Remove(node);
            m_SettleNodes.Add(node);
            m_SettleDue = UnityEngine.Time.frameCount + 1;
        }

        /// <summary>Tapers a junction left untapered again (the spike was not the taper's).</summary>
        internal void TaperAgain(Entity node)
        {
            m_Frozen.Remove(node);
            m_SettleNodes.Add(node);
            m_SettleDue = UnityEngine.Time.frameCount + 1;
        }

        internal bool IsLeftUntapered(Entity node)
        {
            return m_Frozen.Contains(node);
        }


        /// <summary>The last taper of a real junction: what went in and what came out (1.13.20).</summary>
        private struct TaperMemo
        {
            public Segment InRoadA;
            public Segment InRoadB;
            public EdgeNodeGeometry InNodeA;
            public EdgeNodeGeometry InNodeB;
            public float Length;
            public float Share;
            public int Pull;
            public int KeepSide;
            public bool TurnLane;
            public int Hold;
            public Segment OutRoadA;
            public Segment OutRoadB;
            public EdgeNodeGeometry OutNodeA;
            public EdgeNodeGeometry OutNodeB;
            public float Achieved;
            public float3 Held;
            public float3 HeldMiddle;
            public TaperGeometry.Result Result;

            public bool Matches(Segment roadA, Segment roadB, EdgeNodeGeometry nodeA, EdgeNodeGeometry nodeB, float length, float share, int pull, int keepSide, bool turnLane, int hold)
            {
                return Length == length && Share == share && Pull == pull && KeepSide == keepSide && TurnLane == turnLane && Hold == hold
                    && Same(InRoadA, roadA) && Same(InRoadB, roadB) && Same(InNodeA, nodeA) && Same(InNodeB, nodeB);
            }
        }

        private readonly Dictionary<Entity, TaperMemo> m_Memo = new Dictionary<Entity, TaperMemo>();

        /// <summary>
        /// Before GeometrySystem (Modification4, TaperUnwindSystem), 1.13.20: the tapered junctions round anything about to
        /// be rebuilt get the game's own shape back first. GeometrySystem computes a node's pieces from its segments'
        /// geometry as it finds it; a segment cut back by a taper made it attach a fresh piece to the cut mouth
        /// (2026-12-14: one piece moved 11.3 m with its mouth, unstretched), and the next taper started from that
        /// mixture. Unwound, every rebuild starts from the game's own shapes, and the junctions are tapered again after
        /// it (marked Updated): the same input, the same taper (m_Memo).
        /// </summary>
        internal void UnwindBeforeGeometry()
        {
            if (m_Applied.Count == 0 || (m_ChangedNodes.IsEmptyIgnoreFilter && m_ChangedEdges.IsEmptyIgnoreFilter))
            {
                return;
            }
            var touched = new HashSet<Entity>();
            using (NativeArray<Entity> nodes = m_ChangedNodes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity n in nodes)
                {
                    touched.Add(n);
                }
            }
            var changedEdges = new HashSet<Entity>();
            using (NativeArray<Entity> edges = m_ChangedEdges.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in edges)
                {
                    changedEdges.Add(e);
                    Edge ends = EntityManager.GetComponentData<Edge>(e);
                    touched.Add(ends.m_Start);
                    touched.Add(ends.m_End);
                }
            }
            var unwind = new List<Entity>();
            foreach (KeyValuePair<Entity, Junction> pair in m_Applied)
            {
                Entity junction = pair.Key;
                if (!EntityManager.Exists(junction) || EntityManager.HasComponent<Temp>(junction))
                {
                    continue;
                }
                if (touched.Contains(junction) || Touches(pair.Value.A, junction, touched, changedEdges) || Touches(pair.Value.B, junction, touched, changedEdges))
                {
                    unwind.Add(junction);
                }
            }
            // Stretches moved as a whole over several segments (1.14.1): when anything along one is rebuilt, all its
            // pieces get the game's shape back, and the junctions at its ends too.
            if (m_StretchOfEdge.Count > 0)
            {
                var stretches = new HashSet<Stretch>();
                foreach (KeyValuePair<Entity, Stretch> pair in m_StretchOfEdge)
                {
                    Stretch st = pair.Value;
                    if (!stretches.Contains(st) && (changedEdges.Contains(pair.Key) || touched.Contains(st.JunctionA) || touched.Contains(st.JunctionB) || st.Nodes.Exists(touched.Contains)))
                    {
                        stretches.Add(st);
                    }
                }
                foreach (Stretch st in stretches)
                {
                    if (EntityManager.Exists(st.JunctionA) && EntityManager.HasComponent<Temp>(st.JunctionA))
                    {
                        continue;   // previews are made anew
                    }
                    foreach (Entity e in st.Edges)
                    {
                        UnwindPieces(e);
                        m_StretchOfEdge.Remove(e);
                    }
                    foreach (Entity end in new[] { st.JunctionA, st.JunctionB })
                    {
                        if (m_Applied.ContainsKey(end) && EntityManager.Exists(end) && !EntityManager.HasComponent<Temp>(end) && !unwind.Contains(end))
                        {
                            unwind.Add(end);
                        }
                    }
                }
            }
            // ...and the tapered junction at the far end of their segments, which shares a segment with them.
            int direct = unwind.Count;
            for (int i = 0; i < direct; i++)
            {
                Junction j = m_Applied[unwind[i]];
                foreach (Leg leg in new[] { j.A, j.B })
                {
                    Entity other = OtherEnd(leg.Edge, unwind[i]);
                    if (other != Entity.Null && m_Applied.ContainsKey(other) && !EntityManager.HasComponent<Temp>(other) && !unwind.Contains(other))
                    {
                        unwind.Add(other);
                    }
                }
            }
            foreach (Entity junction in unwind)
            {
                Forget(junction);   // the game's shape back, the junction marked Updated
            }
        }

        private bool Touches(Leg leg, Entity junction, HashSet<Entity> touched, HashSet<Entity> changedEdges)
        {
            if (leg.Edge == Entity.Null || !EntityManager.Exists(leg.Edge))
            {
                return false;
            }
            if (changedEdges.Contains(leg.Edge))
            {
                return true;
            }
            Entity other = OtherEnd(leg.Edge, junction);
            return other != Entity.Null && touched.Contains(other);
        }

        private Entity OtherEnd(Entity edge, Entity node)
        {
            if (edge == Entity.Null || !EntityManager.Exists(edge) || !EntityManager.HasComponent<Edge>(edge))
            {
                return Entity.Null;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            return ends.m_Start == node ? ends.m_End : ends.m_End == node ? ends.m_Start : Entity.Null;
        }

        /// <summary>
        /// Whether the segment of <paramref name="stretch"/> has, at its other end, the same junction seen from the other
        /// side (1.13.27): a node joining just it and a segment of the same type as <paramref name="other"/>, which the
        /// one-way traffic runs on into (or comes from), and which this mod may taper. That is a stretch put in the
        /// middle of a road (a partial replace): both its ends move it sideways alike, so it can be moved as a whole.
        /// </summary>
        private bool MirrorAtOtherEnd(Entity node, bool preview, LegInfo stretch, LegInfo other)
        {
            Entity edge = stretch.Leg.Edge;
            // Not on roads with zones: their blocks are laid out from the road's line, not its shape, and would no
            // longer meet the moved road's edge. Lanes, street furniture and the ground follow the shape (LaneSystem,
            // SecondaryObjectSystem, TerrainSystem all read EdgeGeometry).
            Entity stretchPrefab = PrefabOf(edge);
            if (stretchPrefab == Entity.Null || !EntityManager.HasComponent<RoadData>(stretchPrefab)
                || (EntityManager.GetComponentData<RoadData>(stretchPrefab).m_Flags & Game.Prefabs.RoadFlags.EnableZoning) != 0)
            {
                return false;
            }
            // Through nodes joining two segments of the stretch's type (1.14.1), to the node where another type starts.
            if (!WalkStretch(node, preview, edge, m_WalkEdges, m_WalkNodes, out Entity far))
            {
                return false;
            }
            edge = m_WalkEdges[m_WalkEdges.Count - 1];   // the stretch's segment at that node
            if (far == Entity.Null || far == node || !EntityManager.Exists(far) || EntityManager.HasComponent<Deleted>(far) || !EntityManager.HasBuffer<ConnectedEdge>(far)
                || EntityManager.HasComponent<Temp>(far) != preview || EntityManager.HasComponent<Roundabout>(far) || EntityManager.HasComponent<TrafficLights>(far)
                || m_Frozen.Contains(far) || JunctionValue(far, preview) == ToolOff)
            {
                return false;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(far, isReadOnly: true);
            if (connected.Length != 2)
            {
                return false;
            }
            Entity beyond = connected[0].m_Edge == edge ? connected[1].m_Edge : connected[1].m_Edge == edge ? connected[0].m_Edge : Entity.Null;
            if (beyond == Entity.Null || beyond == edge || beyond == other.Leg.Edge || PrefabOf(beyond) == Entity.Null || PrefabOf(beyond) != PrefabOf(other.Leg.Edge))
            {
                return false;
            }
            if (!ReadLeg(far, preview, edge, m_FarLanes1, m_FarLanes2, out LegInfo s, out _) || !ReadLeg(far, preview, beyond, m_FarLanes3, m_FarLanes4, out LegInfo t, out _))
            {
                return false;
            }
            if (s.TwoWay != 0 || t.TwoWay != 0 || (s.TowardOther.Count > 0) == (s.FromOther.Count > 0))
            {
                return false;   // not one-way through there
            }
            // The traffic that comes into the stretch from 'other' here leaves it into 'beyond' there, or the other way.
            bool intoStretchHere = other.TowardOther.Count > 0;
            bool outOfStretchThere = s.TowardOther.Count > 0;
            return intoStretchHere == outOfStretchThere;   // ('beyond' is of the type of 'other': the same lanes)
        }

        /// <summary>
        /// The segments of a stretch, from a junction (1.14.1): <paramref name="first"/>, then the segments of its type
        /// that follow it through nodes joining just two segments (no roundabout, traffic lights or taper of this mod),
        /// up to <paramref name="far"/>, the node where that stops. <paramref name="nodes"/> are the nodes in between.
        /// False when the stretch runs into a preview or a real node unlike <paramref name="node"/>, or on too far.
        /// </summary>
        private bool WalkStretch(Entity node, bool preview, Entity first, List<Entity> edges, List<Entity> nodes, out Entity far)
        {
            edges.Clear();
            nodes.Clear();
            far = Entity.Null;
            Entity prefab = PrefabOf(first);
            if (prefab == Entity.Null)
            {
                return false;
            }
            Entity edge = first;
            Entity at = node;
            for (int i = 0; i < MaxStretchSegments; i++)
            {
                edges.Add(edge);
                Entity next = OtherEnd(edge, at);
                if (next == Entity.Null || next == node || !EntityManager.Exists(next) || EntityManager.HasComponent<Deleted>(next)
                    || !EntityManager.HasBuffer<ConnectedEdge>(next) || EntityManager.HasComponent<Temp>(next) != preview)
                {
                    return false;
                }
                DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(next, isReadOnly: true);
                Entity beyond = connected.Length != 2 || Connections(next) != 2 ? Entity.Null
                    : connected[0].m_Edge == edge ? connected[1].m_Edge : connected[1].m_Edge == edge ? connected[0].m_Edge : Entity.Null;
                if (beyond == Entity.Null || beyond == edge || PrefabOf(beyond) != prefab || nodes.Contains(next) || edges.Contains(beyond)
                    || EntityManager.HasComponent<Roundabout>(next) || EntityManager.HasComponent<TrafficLights>(next) || m_Applied.ContainsKey(next))
                {
                    far = next;
                    return true;
                }
                nodes.Add(next);
                at = next;
                edge = beyond;
            }
            return false;
        }

        /// <summary>
        /// Segments joining a node; for a preview copy, those of its original too (a copy only lists the preview
        /// segments joining it, so a copy of a crossing can look like a plain two-segment node).
        /// </summary>
        private int Connections(Entity node)
        {
            int count = EntityManager.HasBuffer<ConnectedEdge>(node) ? EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true).Length : 0;
            if (EntityManager.HasComponent<Temp>(node))
            {
                Entity original = EntityManager.GetComponentData<Temp>(node).m_Original;
                if (original != Entity.Null && EntityManager.Exists(original) && EntityManager.HasBuffer<ConnectedEdge>(original))
                {
                    count = math.max(count, EntityManager.GetBuffer<ConnectedEdge>(original, isReadOnly: true).Length);
                }
            }
            return count;
        }

        /// <summary>
        /// Whether the stretch of <paramref name="stretch"/> (through nodes joining two segments of its type) ends at a
        /// junction this mod does not taper (1.14.6): a crossing or branch (other than two segments), a roundabout or
        /// traffic lights. Not on roads with zones (see MirrorAtOtherEnd).
        /// </summary>
        private bool EndsAtJunction(Entity node, bool preview, LegInfo stretch)
        {
            Entity edge = stretch.Leg.Edge;
            Entity prefab = PrefabOf(edge);
            if (prefab == Entity.Null || !EntityManager.HasComponent<RoadData>(prefab)
                || (EntityManager.GetComponentData<RoadData>(prefab).m_Flags & Game.Prefabs.RoadFlags.EnableZoning) != 0)
            {
                return false;
            }
            if (!WalkStretch(node, preview, edge, m_WalkEdges, m_WalkNodes, out Entity far) || far == Entity.Null || far == node
                || !EntityManager.Exists(far) || EntityManager.HasComponent<Deleted>(far) || m_Applied.ContainsKey(far))
            {
                return false;
            }
            return Connections(far) != 2 || EntityManager.HasComponent<Roundabout>(far) || EntityManager.HasComponent<TrafficLights>(far);
        }

        /// <summary>
        /// Whether the lane alignment at a junction was chosen (1.14.6): left- or right-aligned in the tool row for the
        /// road tool's previews in Replace mode (with snapping on), else stored for the junction (or its original).
        /// </summary>
        private bool ExplicitSide(Entity node, bool preview)
        {
            if (preview && m_RoadToolActive)
            {
                return !m_ReplaceSnapOff && (ToolLaneSide == (int)LaneSide.Left || ToolLaneSide == (int)LaneSide.Right);
            }
            Entity key = preview ? EntityManager.GetComponentData<Temp>(node).m_Original : node;
            return key != Entity.Null && m_LaneSides.TryGetValue(key, out LaneSide side) && (side == LaneSide.Left || side == LaneSide.Right);
        }

        /// <summary>
        /// The sideways move of a held leg, along the left of the way into the stretch from its junction (1.14.1): the
        /// junctions at both ends of a stretch moved alike give opposite values (they look into it from either end).
        /// </summary>
        private float LateralMove(Leg leg)
        {
            if (leg.Edge == Entity.Null || !EntityManager.Exists(leg.Edge) || !EntityManager.HasComponent<Curve>(leg.Edge))
            {
                return 0f;
            }
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(leg.Edge).m_Bezier;
            float3 into = leg.AtStart ? MathUtils.StartTangent(curve) : -MathUtils.EndTangent(curve);
            return math.dot(leg.Held.xz, LeftOf(into).xz);
        }

        /// <summary>Unit vector to the left of a direction, in the ground plane.</summary>
        private static float3 LeftOf(float3 direction)
        {
            float2 left = math.normalizesafe(new float2(-direction.z, direction.x));
            return new float3(left.x, 0f, left.y);
        }

        /// <summary>
        /// After the junctions of an update are tapered (1.13.27): a stretch moved as a whole by the junction at one end
        /// must be moved alike by the junction at its other end, or its two halves would not meet. Where they differ (the
        /// other end not tapered, tapered without holding, or by another amount), the holding ends are tapered again
        /// without holding, easing back as before.
        /// </summary>
        private void CheckHolds(bool rebuild)
        {
            var redo = new HashSet<Entity>();
            foreach (Entity node in m_Pending)
            {
                if (m_Applied.TryGetValue(node, out Junction junction))
                {
                    CheckHeld(node, junction.A, redo);
                    CheckHeld(node, junction.B, redo);
                }
            }
            if (redo.Count == 0)
            {
                return;
            }
            foreach (Entity node in redo)
            {
                m_NoHold.Add(node);
                if (EntityManager.Exists(node) && !EntityManager.HasComponent<Temp>(node))
                {
                    m_HoldRefused.Add(node);
                }
            }
            foreach (Entity node in redo)
            {
                Mod.Detail($"Junction {node.Index}:{node.Version}: tapered again without moving the stretch as a whole (its other end does not move it alike).");
                Refresh(node, rebuild);
            }
            m_NoHold.Clear();
        }

        private void CheckHeld(Entity node, Leg leg, HashSet<Entity> redo)
        {
            if (leg.OneSided && math.lengthsq(leg.Held) > 0f)
            {
                return;   // ends at a crossing or branch, which does not move it (1.14.6)
            }
            Entity far = OtherEnd(leg.Edge, node);
            Entity farEdge = leg.Edge;
            if (math.lengthsq(leg.Held) > 0f && EntityManager.Exists(node)
                && WalkStretch(node, EntityManager.HasComponent<Temp>(node), leg.Edge, m_WalkEdges, m_WalkNodes, out Entity walked) && m_WalkEdges.Count > 1)
            {
                far = walked;   // over several segments (1.14.1)
                farEdge = m_WalkEdges[m_WalkEdges.Count - 1];
            }
            Leg farLeg = default;
            if (far != Entity.Null && m_Applied.TryGetValue(far, out Junction other))
            {
                farLeg = other.A.Edge == farEdge ? other.A : other.B.Edge == farEdge ? other.B : default;
            }
            float3 farHeld = farLeg.Held;
            // Compared by the distance to the side along each end's way into the stretch (1.14.4): the moves' directions
            // differ on a curved road (2026-12-16: a short stretch on a gentle curve was not moved as a whole and waved).
            bool heldHere = math.lengthsq(leg.Held) > 0f;
            bool heldThere = math.lengthsq(farHeld) > 0f;
            bool alike = heldHere == heldThere && (!heldHere || math.abs(LateralMove(leg) + LateralMove(farLeg)) <= 0.05f);
            if (alike)
            {
                return;   // both alike, or neither holding
            }
            if (math.lengthsq(leg.Held) > 0f)
            {
                redo.Add(node);
            }
            if (far != Entity.Null && math.lengthsq(farHeld) > 0f)
            {
                redo.Add(far);
            }
        }

        /// <summary>
        /// After CheckHolds (1.14.1): the pieces between the two ends of each stretch moved as a whole over several
        /// segments are moved by the same distance to the side as its ends, along the stretch's own way (each segment
        /// half by one move at its node and one at its middle, each node piece as a whole). Pieces of stretches no
        /// longer moved get the game's shape back.
        /// </summary>
        private void ShiftStretches()
        {
            if (m_Applied.Count == 0 && m_StretchStarts.Count == 0 && m_StretchEnds.Count == 0)
            {
                return;
            }
            m_StretchOfEdge.Clear();
            // The branches one-sided stretches run into (1.14.7): one reached by two of them is moved by neither.
            m_BranchReach.Clear();
            foreach (KeyValuePair<Entity, Junction> pair in m_Applied)
            {
                CountBranch(pair.Key, pair.Value.A);
                CountBranch(pair.Key, pair.Value.B);
            }
            var seen = new HashSet<Entity>();
            var keepStarts = new HashSet<Entity>();
            var keepEnds = new HashSet<Entity>();
            foreach (KeyValuePair<Entity, Junction> pair in m_Applied)
            {
                ShiftStretch(pair.Key, pair.Value.A, seen, keepStarts, keepEnds);
                ShiftStretch(pair.Key, pair.Value.B, seen, keepStarts, keepEnds);
            }
            DropPieces(m_StretchStarts, keepStarts);
            DropPieces(m_StretchEnds, keepEnds);
        }

        private void CountBranch(Entity junction, Leg leg)
        {
            if (!leg.OneSided || math.lengthsq(leg.Held) == 0f || !EntityManager.Exists(junction) || EntityManager.HasComponent<Deleted>(junction))
            {
                return;
            }
            if (WalkStretch(junction, EntityManager.HasComponent<Temp>(junction), leg.Edge, m_WalkEdges, m_WalkNodes, out Entity far) && far != Entity.Null)
            {
                m_BranchReach.TryGetValue(far, out int n);
                m_BranchReach[far] = n + 1;
            }
        }

        /// <summary>
        /// Whether the branch at the end of a one-sided stretch can be moved sideways with the stretch (1.14.7, the user's
        /// request of 2026-12-16: a stretch replaced up to a ramp leaving, right-aligned, eased back just before the ramp,
        /// so its right edge was not in line there). Then the stretch runs straight into it, its node pieces all move as
        /// one, and its other segments ease back to their line over their half next to it. The node itself (its position,
        /// which is saved) is not moved: only the shapes, as everywhere else in this mod.
        /// Only a plain branch or crossing of one-way roads without zones: three or four segments, no roundabout or traffic
        /// lights, none of them part of a building, each other one long enough to ease back. <paramref name="others"/>: the
        /// segment ends to move; for a preview copy only its preview segments (the real ones joining it are not touched
        /// while previewing; they are moved once the replacement is built).
        /// </summary>
        private bool BranchMovable(Entity branch, Entity stretchEdge, bool preview, float move, List<BranchEnd> others, out string why)
        {
            others.Clear();
            why = null;
            if (!EntityManager.Exists(branch) || EntityManager.HasComponent<Deleted>(branch) || !EntityManager.HasComponent<NodeGeometry>(branch)
                || EntityManager.HasComponent<Roundabout>(branch) || EntityManager.HasComponent<TrafficLights>(branch) || EntityManager.HasComponent<Owner>(branch))
            {
                why = "a roundabout, traffic lights or part of a building";
                return false;
            }
            m_BranchEnds.Clear();
            if (!AddBranchEnds(branch, m_BranchEnds))
            {
                why = "a segment joins it at both ends";
                return false;
            }
            if (preview && EntityManager.HasComponent<Temp>(branch))
            {
                // The real segments joining the original (not those hidden, being replaced), as the game shapes the copy.
                Entity original = EntityManager.GetComponentData<Temp>(branch).m_Original;
                if (original != Entity.Null && EntityManager.Exists(original) && !AddBranchEnds(original, m_BranchEnds))
                {
                    why = "a segment joins it at both ends";
                    return false;
                }
            }
            if (m_BranchEnds.Count < 3 || m_BranchEnds.Count > 4)
            {
                why = $"{m_BranchEnds.Count} segments join it";
                return false;
            }
            bool found = false;
            foreach (BranchEnd end in m_BranchEnds)
            {
                if (!MovableOneWay(end.Edge))
                {
                    why = $"segment {end.Edge.Index}:{end.Edge.Version} is not a one-way road without zones";
                    return false;
                }
                if (end.Edge == stretchEdge)
                {
                    found = true;
                    continue;
                }
                if (!ReadEnd(end.Edge, end.AtStart, out Segment road, out _) || math.csum(road.m_Length) * 0.5f < 3f * move)
                {
                    why = $"segment {end.Edge.Index}:{end.Edge.Version} is too short to ease back";
                    return false;
                }
                if (!preview || EntityManager.HasComponent<Temp>(end.Edge))
                {
                    others.Add(end);
                }
            }
            if (!found)
            {
                why = "the stretch does not join it";
                return false;
            }
            return true;
        }

        /// <summary>The segments ending at a node (not hidden or being deleted); false when one ends there at both ends.</summary>
        private bool AddBranchEnds(Entity node, List<BranchEnd> list)
        {
            if (!EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return true;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity e = connected[i].m_Edge;
                if (!EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e) || EntityManager.HasComponent<Game.Tools.Hidden>(e) || !EntityManager.HasComponent<Edge>(e)
                    || (EntityManager.HasComponent<Temp>(e) && (EntityManager.GetComponentData<Temp>(e).m_Flags & TempFlags.Delete) != 0))
                {
                    continue;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(e);
                if (ends.m_Start == node && ends.m_End == node)
                {
                    return false;
                }
                if (ends.m_Start == node || ends.m_End == node)
                {
                    list.Add(new BranchEnd { Edge = e, AtStart = ends.m_Start == node });
                }
            }
            return true;
        }

        /// <summary>A one-way road (car lanes one way only) without zones, not part of a building, with its geometry.</summary>
        private bool MovableOneWay(Entity edge)
        {
            Entity prefab = PrefabOf(edge);
            if (prefab == Entity.Null || !EntityManager.HasComponent<Road>(edge) || !EntityManager.HasComponent<RoadData>(prefab)
                || (EntityManager.GetComponentData<RoadData>(prefab).m_Flags & Game.Prefabs.RoadFlags.EnableZoning) != 0
                || EntityManager.HasComponent<Owner>(edge) || !EntityManager.HasComponent<EdgeGeometry>(edge)
                || !EntityManager.HasComponent<StartNodeGeometry>(edge) || !EntityManager.HasComponent<EndNodeGeometry>(edge)
                || !EntityManager.HasComponent<Composition>(edge))
            {
                return false;
            }
            Entity composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
            if (composition == Entity.Null || !EntityManager.HasComponent<NetCompositionData>(composition))
            {
                return false;
            }
            CompositionState state = EntityManager.GetComponentData<NetCompositionData>(composition).m_State;
            bool forward = (state & CompositionState.HasForwardRoadLanes) != 0;
            bool backward = (state & CompositionState.HasBackwardRoadLanes) != 0;
            return forward != backward;
        }

        private void ShiftStretch(Entity junction, Leg leg, HashSet<Entity> seen, HashSet<Entity> keepStarts, HashSet<Entity> keepEnds)
        {
            if (math.lengthsq(leg.Held) == 0f || !EntityManager.Exists(junction) || EntityManager.HasComponent<Deleted>(junction))
            {
                return;
            }
            bool preview = EntityManager.HasComponent<Temp>(junction);
            if (!WalkStretch(junction, preview, leg.Edge, m_WalkEdges, m_WalkNodes, out Entity far) || (m_WalkEdges.Count < 2 && !leg.OneSided))
            {
                return;
            }
            int k = m_WalkEdges.Count;
            bool oneSided = leg.OneSided;
            Entity lastEdge = m_WalkEdges[k - 1];
            if (seen.Contains(m_WalkEdges[0]) || seen.Contains(lastEdge))
            {
                return;
            }
            Leg farLeg = default;
            if (!oneSided)
            {
                if (!m_Applied.TryGetValue(far, out Junction other))
                {
                    return;
                }
                farLeg = other.A.Edge == lastEdge ? other.A : other.B.Edge == lastEdge ? other.B : default;
                if (math.lengthsq(farLeg.Held) == 0f)
                {
                    return;   // CheckHolds has made both ends ease back instead
                }
            }
            seen.Add(m_WalkEdges[0]);
            seen.Add(lastEdge);
            var stretch = new Stretch { JunctionA = junction, JunctionB = far };
            stretch.Edges.AddRange(m_WalkEdges);
            stretch.Nodes.AddRange(m_WalkNodes);

            float d = LateralMove(leg);
            var atNode = new float3[k - 1];
            for (int j = 0; j < k - 1; j++)
            {
                Entity n = stretch.Nodes[j];
                atNode[j] = LeftOf(math.normalizesafe(Way(stretch.Edges[j], n, true)) + math.normalizesafe(Way(stretch.Edges[j + 1], n, false))) * d;
            }
            // 1.14.7: the branch or crossing a one-sided stretch runs into moves with it, when it can (BranchMovable).
            float3 atBranch = float3.zero;
            string branchWhy = null;
            if (oneSided)
            {
                float3 move = LeftOf(math.normalizesafe(Way(lastEdge, far, true))) * d;
                if (!m_BranchReach.TryGetValue(far, out int reach) || reach != 1)
                {
                    branchWhy = "another stretch runs into it too";
                }
                else if (BranchMovable(far, lastEdge, preview, math.length(move), m_BranchOthers, out branchWhy))
                {
                    atBranch = move;
                }
            }
            for (int i = 0; i < k; i++)
            {
                Entity edge = stretch.Edges[i];
                m_StretchOfEdge[edge] = stretch;
                Entity from = i == 0 ? junction : stretch.Nodes[i - 1];
                bool forward = EntityManager.GetComponentData<Edge>(edge).m_Start == from;
                float3 atMiddle;
                if (i == 0)
                {
                    atMiddle = math.lengthsq(leg.HeldMiddle) > 0f ? leg.HeldMiddle : leg.Held;   // as the junction at this end moved its half there
                }
                else if (i == k - 1 && !oneSided)
                {
                    atMiddle = math.lengthsq(farLeg.HeldMiddle) > 0f ? farLeg.HeldMiddle : farLeg.Held;
                }
                else
                {
                    float3 way = MathUtils.Tangent(EntityManager.GetComponentData<Curve>(edge).m_Bezier, 0.5f);
                    atMiddle = LeftOf(forward ? way : -way) * d;
                }
                if (i > 0)
                {
                    ShiftPiece(edge, forward, atNode[i - 1], atMiddle, keepStarts, keepEnds);
                }
                if (i < k - 1)
                {
                    ShiftPiece(edge, !forward, atNode[i], atMiddle, keepStarts, keepEnds);
                }
                else if (oneSided)
                {
                    // The half next to the crossing or branch: moved up to it, which moves with it (1.14.7); or, where it
                    // cannot, easing back to it, left as it is (1.14.6).
                    ShiftPiece(edge, !forward, atBranch, atMiddle, keepStarts, keepEnds);
                }
            }
            if (math.lengthsq(atBranch) > 0f)
            {
                // The branch's other segments: moved with it at their end there, back on their line at their middle.
                foreach (BranchEnd end in m_BranchOthers)
                {
                    ShiftPiece(end.Edge, end.AtStart, atBranch, float3.zero, keepStarts, keepEnds);
                    m_StretchOfEdge[end.Edge] = stretch;
                    stretch.Edges.Add(end.Edge);   // unwound with the stretch (UnwindBeforeGeometry)
                    seen.Add(end.Edge);
                }
            }
            string tail = !oneSided ? string.Empty
                : math.lengthsq(atBranch) > 0f ? $", that junction (a branch or crossing) moved with it, its {m_BranchOthers.Count} other segment(s){(preview ? " in the preview" : string.Empty)} easing back"
                : $", easing back next to that junction (a branch or crossing, not moved: {branchWhy})";
            Mod.Detail($"Stretch of {k} segments from junction {junction.Index}:{junction.Version} to {far.Index}:{far.Version}{(preview ? " (preview)" : string.Empty)} moved {math.abs(d):F2} m sideways as a whole{tail}.");
        }

        /// <summary>The way along a segment at one of its nodes, arriving at it or leaving it (1.14.1).</summary>
        private float3 Way(Entity edge, Entity node, bool arriving)
        {
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
            bool startsHere = EntityManager.GetComponentData<Edge>(edge).m_Start == node;
            float3 along = startsHere ? MathUtils.StartTangent(curve) : MathUtils.EndTangent(curve);   // start to end
            return (arriving ? !startsHere : startsHere) ? along : -along;
        }

        /// <summary>Moves one segment end of a stretch (its half and its node piece), unless it is so already (1.14.1).</summary>
        private void ShiftPiece(Entity edge, bool atStart, float3 atNode, float3 atMiddle, HashSet<Entity> keepStarts, HashSet<Entity> keepEnds)
        {
            if (!EntityManager.Exists(edge) || EntityManager.HasComponent<Deleted>(edge) || !ReadEnd(edge, atStart, out Segment road, out EdgeNodeGeometry piece))
            {
                return;
            }
            Dictionary<Entity, StretchPiece> pieces = atStart ? m_StretchStarts : m_StretchEnds;
            (atStart ? keepStarts : keepEnds).Add(edge);
            if (pieces.TryGetValue(edge, out StretchPiece stored))
            {
                bool sameRoad = Same(road, stored.Leg.RoadAfter);
                bool sameNode = Same(piece, stored.Leg.NodeAfter);
                if (sameRoad && sameNode && math.distancesq(stored.AtNode, atNode) < 1e-6f && math.distancesq(stored.AtMiddle, atMiddle) < 1e-6f)
                {
                    return;   // moved so already
                }
                if (sameRoad)
                {
                    road = stored.Leg.RoadBefore;
                }
                if (sameNode)
                {
                    piece = stored.Leg.NodeBefore;
                }
            }
            Segment moved = atStart ? TaperGeometry.ShiftEnds(road, atNode, atMiddle) : TaperGeometry.ShiftEnds(road, atMiddle, atNode);
            EdgeNodeGeometry movedPiece = TaperGeometry.ShiftNodePiece(piece, atNode);
            WriteEnd(edge, atStart, moved, movedPiece);
            pieces[edge] = new StretchPiece
            {
                Leg = new Leg { Edge = edge, AtStart = atStart, RoadBefore = road, NodeBefore = piece, RoadAfter = moved, NodeAfter = movedPiece },
                AtNode = atNode,
                AtMiddle = atMiddle,
            };
            MarkUpdated(edge);
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            Entity node = atStart ? ends.m_Start : ends.m_End;
            if (math.lengthsq(atNode) > 0f && EntityManager.Exists(node) && EntityManager.HasComponent<NodeGeometry>(node))
            {
                NodeGeometry nodeGeometry = EntityManager.GetComponentData<NodeGeometry>(node);
                nodeGeometry.m_Bounds.min = math.min(nodeGeometry.m_Bounds.min, movedPiece.m_Bounds.min);
                nodeGeometry.m_Bounds.max = math.max(nodeGeometry.m_Bounds.max, movedPiece.m_Bounds.max);
                EntityManager.SetComponentData(node, nodeGeometry);
                MarkUpdated(node);
            }
        }

        /// <summary>The game's shape back on stretch pieces no longer moved (1.14.1).</summary>
        private void DropPieces(Dictionary<Entity, StretchPiece> pieces, HashSet<Entity> keep)
        {
            if (pieces.Count == 0)
            {
                return;
            }
            var drop = new List<Entity>();
            foreach (KeyValuePair<Entity, StretchPiece> pair in pieces)
            {
                if (!keep.Contains(pair.Key))
                {
                    drop.Add(pair.Key);
                }
            }
            foreach (Entity edge in drop)
            {
                Restore(pieces[edge].Leg);
                pieces.Remove(edge);
            }
        }

        /// <summary>The game's shape back on both ends of a stretch segment, and forgotten (1.14.1).</summary>
        private void UnwindPieces(Entity edge)
        {
            if (m_StretchStarts.TryGetValue(edge, out StretchPiece start))
            {
                Restore(start.Leg);
                m_StretchStarts.Remove(edge);
            }
            if (m_StretchEnds.TryGetValue(edge, out StretchPiece end))
            {
                Restore(end.Leg);
                m_StretchEnds.Remove(edge);
            }
        }

        /// <summary>The real junctions this mod tapers now (JunctionProbeSystem).</summary>
        internal void CollectRealJunctions(List<Entity> output)
        {
            foreach (Entity node in m_Applied.Keys)
            {
                if (EntityManager.Exists(node) && !EntityManager.HasComponent<Temp>(node) && !EntityManager.HasComponent<Deleted>(node))
                {
                    output.Add(node);
                }
            }
        }

        /// <summary>Whether this mod tapers this (real) junction now.</summary>
        public bool IsTaperedJunction(Entity node)
        {
            return m_Applied.ContainsKey(node) && !EntityManager.HasComponent<Temp>(node);
        }

        public static void RequestRebuild()
        {
            s_RebuildRequested = true;
        }

        public int OverrideCount => m_Overrides.Count;

        private EntityQuery m_Nodes;
        private EntityQuery m_PreviewNodes;
        private EntityQuery m_ChangedNodes;
        private EntityQuery m_ChangedEdges;
        private EntityQuery m_RemovedNodes;

        private ToolSystem m_ToolSystem;
        private NetToolSystem m_NetTool;
        private PrefabSystem m_PrefabSystem;
        private CityConfigurationSystem m_CityConfiguration;

        private readonly HashSet<Entity> m_Pending = new HashSet<Entity>();
        private readonly Dictionary<Entity, Junction> m_Applied = new Dictionary<Entity, Junction>();
        private readonly Dictionary<Entity, int> m_Overrides = new Dictionary<Entity, int>();
        private readonly HashSet<Entity> m_TurnLanes = new HashSet<Entity>();
        private readonly Dictionary<Entity, TaperPlacement> m_Placements = new Dictionary<Entity, TaperPlacement>();   // per-junction placement (1.13.4)
        private readonly Dictionary<Entity, LaneSide> m_LaneSides = new Dictionary<Entity, LaneSide>();   // per-junction lane alignment (1.14.0)
        private readonly Dictionary<Entity, PreviewTaper> m_PreviewTapers = new Dictionary<Entity, PreviewTaper>();   // preview junctions tapered

        /// <summary>A preview junction this mod tapered: the length achieved, and the lines across the road where the taper begins on each side.</summary>
        internal struct PreviewTaper
        {
            public Entity Node;
            public float Length;
            public float Inside;   // the part inside the stretch replaced, where the road outside had no room (1.17.0)
            public float Asked;    // the length asked for (1.18.3: the preview's taper may be shorter, both roads having run out of room)
            public bool GameShape; // 1.20.2: the game's own transition, already longer than asked for, left as it is (shown all the same)
            public float3 EndA1;
            public float3 EndA2;
            public float3 EndB1;
            public float3 EndB2;
        }
        private readonly Dictionary<string, int> m_Stats = new Dictionary<string, int>();
        private readonly List<float> m_LanesA1 = new List<float>();
        private readonly List<float> m_LanesA2 = new List<float>();
        private readonly List<float> m_LanesB1 = new List<float>();
        private readonly List<float> m_LanesB2 = new List<float>();
        private readonly List<float> m_FarLanes1 = new List<float>();   // the junction at a stretch's other end (1.13.27)
        private readonly List<float> m_FarLanes2 = new List<float>();
        private readonly List<float> m_FarLanes3 = new List<float>();
        private readonly List<float> m_FarLanes4 = new List<float>();
        private readonly HashSet<Entity> m_NoHold = new HashSet<Entity>();   // junctions redone without holding (this update)
        // Real junctions where holding did not work out: not tried again until edited, so that a junction the game keeps
        // rebuilding gets the same taper each time (the memo, 1.13.20) instead of holding and undoing it every time.
        private readonly HashSet<Entity> m_HoldRefused = new HashSet<Entity>();

        // Real turn-lane junctions whose single approaching lane is to be linked to the through lane (1.16.0): the node
        // and the approaching segment.
        private readonly Dictionary<Entity, Entity> m_KerbLinks = new Dictionary<Entity, Entity>();

        internal bool HasKerbLinks => m_KerbLinks.Count > 0;

        internal bool TryGetKerbLink(Entity node, out Entity approachingEdge)
        {
            return m_KerbLinks.TryGetValue(node, out approachingEdge);
        }

        /// <summary>Whether the node is tapered now (DeadEndProbeSystem, 1.21.1).</summary>
        internal bool IsTapered(Entity node)
        {
            return m_Applied.ContainsKey(node);
        }

        // ---- stretches over several segments (1.14.1) ----
        // A stretch moved as a whole may run through nodes joining two segments of its own type (a drag over several
        // segments, 2026-12-16): its ends are moved by the junctions at either end (hold), the pieces in between by
        // ShiftStretches, each with what it was before and after (as Leg), so that nothing is moved twice.
        private const int MaxStretchSegments = 32;

        private struct StretchPiece
        {
            public Leg Leg;          // RoadBefore/NodeBefore: the game's; RoadAfter/NodeAfter: as moved
            public float3 AtNode;    // the move at the segment's node
            public float3 AtMiddle;  // the move at the segment's middle
        }

        private sealed class Stretch
        {
            public Entity JunctionA;
            public Entity JunctionB;
            public readonly List<Entity> Edges = new List<Entity>();
            public readonly List<Entity> Nodes = new List<Entity>();
        }

        private readonly Dictionary<Entity, StretchPiece> m_StretchStarts = new Dictionary<Entity, StretchPiece>();
        private readonly Dictionary<Entity, StretchPiece> m_StretchEnds = new Dictionary<Entity, StretchPiece>();
        private readonly Dictionary<Entity, Stretch> m_StretchOfEdge = new Dictionary<Entity, Stretch>();
        private readonly List<Entity> m_WalkEdges = new List<Entity>();
        private readonly List<Entity> m_WalkNodes = new List<Entity>();

        // ---- branches moved with a one-sided stretch (1.14.7) ----
        private struct BranchEnd
        {
            public Entity Edge;
            public bool AtStart;   // the segment starts at the branch
        }

        private readonly Dictionary<Entity, int> m_BranchReach = new Dictionary<Entity, int>();   // one-sided stretches running into each branch
        private readonly List<BranchEnd> m_BranchEnds = new List<BranchEnd>();
        private readonly List<BranchEnd> m_BranchOthers = new List<BranchEnd>();

        private bool m_Rebuild;
        private int m_PurgeAt = 256;
        private bool m_RoadToolActive;
        private bool m_ReplaceSnapOff;   // Replace mode with snapping to existing roads off (1.14.2)

        // ---- settling (1.12.1) ----
        // After an edit has tapered real junctions, those junctions and their segments are rebuilt once more by the
        // game a little later (TaperSettleSystem marks them Updated before GeometrySystem), and tapered again. On
        // 2026-12-10 the half of a turn-lane junction that was tapered three times within two frames of a partial
        // replace showed the ground through the road (brown, with a jagged edge) until the city was saved and
        // loaded again; the shape logged at each taper was sound. Rebuilding it once the edit is over does what
        // loading did, for those junctions only.
        private const int SettleFrames = 30;

        /// <summary>The last frame a real junction was tapered outside a whole-city rebuild (TerrainRefreshSystem waits for it to settle).</summary>
        internal int LastTaperFrame { get; private set; } = -1;

        private readonly HashSet<Entity> m_SettleNodes = new HashSet<Entity>();
        private int m_SettleDue = -1;
        private int m_SettleFrame = -1;

        protected override void OnCreate()
        {
            base.OnCreate();
            Instance = this;
            m_Nodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_PreviewNodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Temp>(), ComponentType.Exclude<Deleted>());
            // Changed nodes and segments include tool previews (Temp), so the preview shows the taper too.
            m_ChangedNodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Updated>(), ComponentType.Exclude<Deleted>());
            m_ChangedEdges = GetEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Updated>(), ComponentType.Exclude<Deleted>());
            m_RemovedNodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Deleted>());
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_NetTool = World.GetOrCreateSystemManaged<NetToolSystem>();
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_CityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            m_Rebuild = true;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            ResolveHighwayOwnership();
        }

        protected override void OnGameLoaded(Context serializationContext)
        {
            base.OnGameLoaded(serializationContext);
            m_Applied.Clear();
            m_LoopTrack.Clear();
            m_Frozen.Clear();
            m_Memo.Clear();
            m_SettleNodes.Clear();
            m_SettleDue = -1;
            m_StretchStarts.Clear();
            m_StretchEnds.Clear();
            m_StretchOfEdge.Clear();
            m_KerbLinks.Clear();
            AppliedCount = 0;
            s_RoadToolValue = ToolDefault;
            s_HighwayToolValue = ToolDefault;
            ToolTurnLane = false;
            ToolLaneSide = ToolSideOption;
            m_Rebuild = true;
            Mod.Log.Info($"City loaded: {m_Overrides.Count} junction lengths, {m_TurnLanes.Count} turn-lane junctions, {m_Placements.Count} taper placements and {m_LaneSides.Count} lane alignments from the save. Highways: {(OwnHighways ? "this mod" : "left alone")}{(ShltPresent ? " (Smooth Highway Lane Transitions found)" : string.Empty)}.");
        }

        // ---- highways and Smooth Highway Lane Transitions ----

        /// <summary>
        /// Decides, before a city loads, who tapers highway-to-highway junctions. Both mods reshaping the same
        /// junction would cut it twice, so when this mod takes highways over, SHLT's system is paused.
        /// </summary>
        private void ResolveHighwayOwnership()
        {
            // 1.20.5 (the user, 2026-12-17): no option. Smooth Highway Lane Transitions 1.0.1 and later cannot be paused
            // from here (they reshape at rendering), so while it is installed, junctions between two highways are left to
            // it; otherwise this mod tapers them too. Players choose by enabling or disabling it.
            bool installed = false;
            try
            {
                foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.GetType(ShltModType, false) != null || assembly.GetType(ShltSystemType, false) != null)
                    {
                        installed = true;
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Looking for Smooth Highway Lane Transitions failed: {e.Message}");
            }
            ShltPresent = installed;
            OwnHighways = !installed;
        }

        // ---- per-junction lengths ----

        public void ClearOverrides()
        {
            int count = m_Overrides.Count;
            int turnLanes = m_TurnLanes.Count;
            int placements = m_Placements.Count;
            int laneSides = m_LaneSides.Count;
            m_Overrides.Clear();
            m_TurnLanes.Clear();
            m_Placements.Clear();
            m_LaneSides.Clear();
            RequestRebuild();
            Mod.Log.Info($"Cleared {count} junction lengths, {turnLanes} turn-lane junctions, {placements} taper placements and {laneSides} lane alignments.");
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(SaveVersion);
            writer.Write(m_Overrides.Count);
            foreach (KeyValuePair<Entity, int> pair in m_Overrides)
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value);
            }
            writer.Write(m_TurnLanes.Count);
            foreach (Entity node in m_TurnLanes)
            {
                writer.Write(node);
            }
            writer.Write(m_Placements.Count);
            foreach (KeyValuePair<Entity, TaperPlacement> pair in m_Placements)
            {
                writer.Write(pair.Key);
                writer.Write((int)pair.Value);
            }
            writer.Write(m_LaneSides.Count);
            foreach (KeyValuePair<Entity, LaneSide> pair in m_LaneSides)
            {
                writer.Write(pair.Key);
                writer.Write((int)pair.Value);
            }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            m_Overrides.Clear();
            reader.Read(out int version);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity node);
                reader.Read(out int value);
                if (node != Entity.Null)
                {
                    m_Overrides[node] = value;
                }
            }
            m_TurnLanes.Clear();
            if (version >= 2)
            {
                reader.Read(out int turnLanes);
                for (int i = 0; i < turnLanes; i++)
                {
                    reader.Read(out Entity node);
                    if (node != Entity.Null)
                    {
                        m_TurnLanes.Add(node);
                    }
                }
            }
            m_Placements.Clear();
            if (version >= 3)
            {
                reader.Read(out int placements);
                for (int i = 0; i < placements; i++)
                {
                    reader.Read(out Entity node);
                    reader.Read(out int placement);
                    if (node != Entity.Null)
                    {
                        m_Placements[node] = (TaperPlacement)placement;
                    }
                }
            }
            m_LaneSides.Clear();
            if (version >= 4)
            {
                reader.Read(out int laneSides);
                for (int i = 0; i < laneSides; i++)
                {
                    reader.Read(out Entity node);
                    reader.Read(out int side);
                    if (node != Entity.Null && side >= (int)LaneSide.Auto && side <= (int)LaneSide.Even)
                    {
                        m_LaneSides[node] = (LaneSide)side;
                    }
                }
            }
        }

        public void SetDefaults(Context context)
        {
            m_Overrides.Clear();
            m_TurnLanes.Clear();
            m_Placements.Clear();
            m_LaneSides.Clear();
        }

        /// <summary>Whether the road tool is open with a road (the tool row is shown); and whether it is a highway.</summary>
        /// <summary>
        /// Whether the road tool's snapping to existing roads is off (1.14.2). In Replace mode the replacement can then
        /// be moved sideways freely (NetToolSystem.CreateReplacement: the offset is no longer snapped to the edges or the
        /// centre), which is how roads are fine-tuned (the user, 2026-12-16); this mod's lane alignment would move it
        /// again, so it is left out then: the junctions replaced keep the road where it was put (LaneSide.Even, stored).
        /// </summary>
        public bool IsSnapOff()
        {
            try
            {
                m_NetTool.GetAvailableSnapMask(out Snap onMask, out Snap offMask);
                Snap actual = ToolBaseSystem.GetActualSnap(m_NetTool.selectedSnap, onMask, offMask);
                return (actual & Snap.ExistingGeometry) == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The road tool's snapping as it applies now (1.15.2: this mod's partial replace moves the road sideways by it, as the game).</summary>
        public Snap ActualSnap()
        {
            try
            {
                m_NetTool.GetAvailableSnapMask(out Snap onMask, out Snap offMask);
                return ToolBaseSystem.GetActualSnap(m_NetTool.selectedSnap, onMask, offMask);
            }
            catch
            {
                return Snap.ExistingGeometry;
            }
        }

        public bool IsRoadToolActive(out bool highway)
        {
            highway = false;
            if (m_ToolSystem.activeTool != m_NetTool)
            {
                return false;
            }
            NetPrefab prefab = m_NetTool.prefab;
            if (prefab == null || !m_PrefabSystem.TryGetEntity(prefab, out Entity entity) || !EntityManager.HasComponent<RoadData>(entity))
            {
                return false;
            }
            highway = (EntityManager.GetComponentData<RoadData>(entity).m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0;
            return true;
        }

        // ---- main loop ----

        protected override void OnUpdate()
        {
            bool enabled = Mod.Setting == null || Mod.Setting.Enabled;
            // The road tool's junction length and turn lane apply only in its replace mode, where their rows are
            // shown (1.12.0). Roads built in the other modes get the defaults; junctions they rebuild keep what
            // was stored for them.
            bool roadTool = IsRoadToolActive(out bool highwayTool);
            if (roadTool)
            {
                SetToolHighway(highwayTool);
            }
            m_RoadToolActive = roadTool && m_NetTool.actualMode == NetToolSystem.Mode.Replace;
            bool snapOff = m_RoadToolActive && IsSnapOff();
            if (snapOff != m_ReplaceSnapOff && m_RoadToolActive)
            {
                s_PreviewDirty = true;   // snapping switched: the preview's junctions aligned again, or no longer (1.14.3)
            }
            m_ReplaceSnapOff = snapOff;

            if (s_RebuildRequested)
            {
                s_RebuildRequested = false;
                ForgetAll();
                m_Rebuild = true;
            }

            if (!m_RemovedNodes.IsEmptyIgnoreFilter && (m_Applied.Count > 0 || m_Overrides.Count > 0 || m_TurnLanes.Count > 0 || m_Placements.Count > 0 || m_LaneSides.Count > 0))
            {
                using (NativeArray<Entity> removed = m_RemovedNodes.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity node in removed)
                    {
                        Forget(node);
                        m_KerbLinks.Remove(node);
                        m_Overrides.Remove(node);
                        m_TurnLanes.Remove(node);
                        m_Placements.Remove(node);
                        m_LaneSides.Remove(node);
                        m_Memo.Remove(node);
                        m_HoldRefused.Remove(node);
                    }
                }
            }

            if (!enabled)
            {
                if (m_Applied.Count > 0)
                {
                    ForgetAll();
                }
                m_Rebuild = true;   // re-scan everything once switched back on
                return;
            }

            if (m_Applied.Count > m_PurgeAt)
            {
                PurgeVanished();
            }

            bool previewDirty = s_PreviewDirty;
            s_PreviewDirty = false;
            List<Entity> missed = m_Rebuild ? null : MissedPreviewJunctions();
            if (!m_Rebuild && !previewDirty && m_ChangedNodes.IsEmptyIgnoreFilter && m_ChangedEdges.IsEmptyIgnoreFilter && missed == null)
            {
                return;
            }

            bool rebuild = m_Rebuild;
            m_Rebuild = false;
            if (rebuild)
            {
                m_HoldRefused.Clear();   // every junction is tapered again together: both ends of each stretch at once
            }
            m_Pending.Clear();
            AddAll(rebuild ? m_Nodes : m_ChangedNodes);
            if (previewDirty)
            {
                AddAll(m_PreviewNodes);   // the tool row changed: redo the preview with the new length
            }
            if (missed != null)
            {
                foreach (Entity node in missed)
                {
                    m_Pending.Add(node);
                }
            }
            if (!rebuild)
            {
                using (NativeArray<Entity> edges = m_ChangedEdges.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity edge in edges)
                    {
                        Edge e = EntityManager.GetComponentData<Edge>(edge);
                        m_Pending.Add(e.m_Start);
                        m_Pending.Add(e.m_End);
                    }
                }
            }

            if (rebuild)
            {
                m_Stats.Clear();
            }
            foreach (Entity node in m_Pending)
            {
                Refresh(node, rebuild);
            }
            CheckHolds(rebuild);
            ShiftStretches();
            AppliedCount = m_Applied.Count;

            if (rebuild)
            {
                var parts = new List<string>();
                foreach (KeyValuePair<string, int> pair in m_Stats)
                {
                    parts.Add($"{pair.Key}={pair.Value}");
                }
                parts.Sort();
                Mod.Log.Info($"Rebuild: {m_Pending.Count} nodes checked, {m_Applied.Count} tapered, {m_Overrides.Count} junction lengths set. {string.Join(", ", parts)}");
            }
        }

        private void AddAll(EntityQuery query)
        {
            using (NativeArray<Entity> nodes = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    m_Pending.Add(node);
                }
            }
        }

        private void Count(bool rebuild, string key)
        {
            if (rebuild)
            {
                m_Stats.TryGetValue(key, out int n);
                m_Stats[key] = n + 1;
            }
        }

        // ---- reading and writing the geometry of one segment end ----

        private bool ReadEnd(Entity edge, bool atStart, out Segment road, out EdgeNodeGeometry node)
        {
            road = default;
            node = default;
            if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<EdgeGeometry>(edge))
            {
                return false;
            }
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            if (atStart)
            {
                if (!EntityManager.HasComponent<StartNodeGeometry>(edge))
                {
                    return false;
                }
                road = geometry.m_Start;
                node = EntityManager.GetComponentData<StartNodeGeometry>(edge).m_Geometry;
            }
            else
            {
                if (!EntityManager.HasComponent<EndNodeGeometry>(edge))
                {
                    return false;
                }
                road = geometry.m_End;
                node = EntityManager.GetComponentData<EndNodeGeometry>(edge).m_Geometry;
            }
            return true;
        }

        private void WriteEnd(Entity edge, bool atStart, Segment road, EdgeNodeGeometry node)
        {
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            if (atStart)
            {
                geometry.m_Start = road;
                EntityManager.SetComponentData(edge, new StartNodeGeometry { m_Geometry = node });
            }
            else
            {
                geometry.m_End = road;
                EntityManager.SetComponentData(edge, new EndNodeGeometry { m_Geometry = node });
            }
            TaperGeometry.Include(ref geometry.m_Bounds, road);
            EntityManager.SetComponentData(edge, geometry);
        }

        /// <summary>The half of a segment away from the junction at the given end (edge-oriented, as stored).</summary>
        private bool ReadFar(Entity edge, bool atStart, out Segment far)
        {
            far = default;
            if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<EdgeGeometry>(edge))
            {
                return false;
            }
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            far = atStart ? geometry.m_End : geometry.m_Start;
            return true;
        }

        private void WriteFar(Entity edge, bool atStart, Segment far)
        {
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            if (atStart)
            {
                geometry.m_End = far;
            }
            else
            {
                geometry.m_Start = far;
            }
            TaperGeometry.Include(ref geometry.m_Bounds, far);
            EntityManager.SetComponentData(edge, geometry);
        }

        private void MarkUpdated(Entity entity)
        {
            MarkUpdatedWithEnds(EntityManager, entity);
        }

        /// <summary>
        /// Marks an entity Updated; a segment also gets both its end nodes marked, as the game itself always does
        /// (UpdateHeightsJob, DeleteSubElementsJob, ...). A node joining two segments that need no lanes of their own
        /// (LaneSystem skips them) has both segments' lane ends keyed by itself (LaneReferencesSystem.FixSkippedLanesJob),
        /// and that is redone only when the node is Updated. A segment rebuilt alone gets lane ends keyed by itself
        /// again while its partner keeps the node's keys: the lanes no longer meet, the game shows a "Dead end" and no
        /// vehicle drives through (seen 12/17 at nodes next to tapered junctions; 1.22.0).
        /// </summary>
        internal static void MarkUpdatedWithEnds(EntityManager entityManager, Entity entity)
        {
            if (!MarkOne(entityManager, entity) || !entityManager.HasComponent<Edge>(entity))
            {
                return;
            }
            // A preview segment (Temp) gets its preview nodes marked, a real one its real nodes: a real node is never
            // rebuilt for a preview.
            bool temp = entityManager.HasComponent<Game.Tools.Temp>(entity);
            Edge ends = entityManager.GetComponentData<Edge>(entity);
            foreach (Entity node in new[] { ends.m_Start, ends.m_End })
            {
                if (node != Entity.Null && entityManager.Exists(node) && entityManager.HasComponent<Game.Tools.Temp>(node) == temp)
                {
                    MarkOne(entityManager, node);
                }
            }
        }

        /// <summary>Marks a live entity Updated; false if it does not exist or is deleted.</summary>
        private static bool MarkOne(EntityManager entityManager, Entity entity)
        {
            if (entity == Entity.Null || !entityManager.Exists(entity) || entityManager.HasComponent<Deleted>(entity))
            {
                return false;
            }
            if (!entityManager.HasComponent<Updated>(entity))
            {
                entityManager.AddComponent<Updated>(entity);
            }
            return true;
        }

        private static bool Same(Bezier4x3 x, Bezier4x3 y)
        {
            return math.all(x.a == y.a) && math.all(x.b == y.b) && math.all(x.c == y.c) && math.all(x.d == y.d);
        }

        private static bool Same(Segment x, Segment y)
        {
            return Same(x.m_Left, y.m_Left) && Same(x.m_Right, y.m_Right);
        }

        private static bool Same(EdgeNodeGeometry x, EdgeNodeGeometry y)
        {
            return Same(x.m_Left, y.m_Left) && Same(x.m_Right, y.m_Right) && Same(x.m_Middle, y.m_Middle);
        }

        /// <summary>Puts the original geometry back on a leg, unless the game has recomputed it since.</summary>
        private void Restore(Leg leg)
        {
            if (leg.Edge == Entity.Null || !EntityManager.Exists(leg.Edge) || EntityManager.HasComponent<Deleted>(leg.Edge) || !ReadEnd(leg.Edge, leg.AtStart, out Segment road, out EdgeNodeGeometry node))
            {
                return;
            }
            bool sameRoad = Same(road, leg.RoadAfter);
            bool sameNode = Same(node, leg.NodeAfter);
            if (!sameRoad && !sameNode)
            {
                return;
            }
            if (sameRoad != sameNode && !EntityManager.HasComponent<Temp>(leg.Edge))
            {
                // Only one half was rebuilt by the game since the taper: the other is put back as it was.
                Mod.Detail($"Restoring segment {leg.Edge.Index}:{leg.Edge.Version}: the game rebuilt only its {(sameRoad ? "node piece" : "road")}. "
                    + $"Kept from the game: {TaperGeometry.Describe(sameRoad ? leg.RoadBefore : road, sameNode ? leg.NodeBefore : node)}");
            }
            WriteEnd(leg.Edge, leg.AtStart, sameRoad ? (leg.Extended ? leg.NearOriginal : leg.RoadBefore) : road, sameNode ? leg.NodeBefore : node);
            if (leg.Extended && ReadFar(leg.Edge, leg.AtStart, out Segment far) && Same(far, leg.FarAfter))
            {
                WriteFar(leg.Edge, leg.AtStart, leg.FarBefore);
            }
            MarkUpdated(leg.Edge);
        }

        private void Forget(Entity node)
        {
            if (m_Applied.TryGetValue(node, out Junction junction))
            {
                Restore(junction.A);
                Restore(junction.B);
                m_Applied.Remove(node);
                MarkUpdated(node);
            }
        }

        /// <summary>Drops entries of nodes that no longer exist (preview nodes are created and destroyed all the time).</summary>
        private void PurgeVanished()
        {
            var gone = new List<Entity>();
            foreach (Entity node in m_Applied.Keys)
            {
                if (!EntityManager.Exists(node))
                {
                    gone.Add(node);
                }
            }
            foreach (Entity node in gone)
            {
                m_Applied.Remove(node);
            }
            m_PurgeAt = math.max(256, m_Applied.Count * 2);
        }

        private void ForgetAll()
        {
            foreach (StretchPiece piece in m_StretchStarts.Values)
            {
                Restore(piece.Leg);
            }
            foreach (StretchPiece piece in m_StretchEnds.Values)
            {
                Restore(piece.Leg);
            }
            m_StretchStarts.Clear();
            m_StretchEnds.Clear();
            m_StretchOfEdge.Clear();
            if (m_Applied.Count == 0)
            {
                return;
            }
            var nodes = new List<Entity>(m_Applied.Keys);
            foreach (Entity node in nodes)
            {
                Forget(node);
            }
            AppliedCount = 0;
            Mod.Log.Info($"Restored {nodes.Count} junctions.");
        }

        // ---- deciding where to taper ----

        private bool ReadLeg(Entity node, bool nodeIsPreview, Entity edge, List<float> toward, List<float> from, out LegInfo info, out string reason)
        {
            info = default;
            reason = null;
            if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Road>(edge) || !EntityManager.HasComponent<Composition>(edge) || !EntityManager.HasComponent<PrefabRef>(edge) || EntityManager.HasComponent<Deleted>(edge))
            {
                reason = "not-road";
                return false;
            }
            // A preview node only ever joins preview segments and a real node real ones; never let a
            // preview reshape a real segment.
            if (EntityManager.HasComponent<Temp>(edge) != nodeIsPreview)
            {
                reason = "preview-mix";
                return false;
            }
            if (EntityManager.HasComponent<Owner>(edge))
            {
                reason = "owned";
                return false;
            }
            Edge e = EntityManager.GetComponentData<Edge>(edge);
            if ((e.m_Start == node) == (e.m_End == node))
            {
                reason = "loop";
                return false;
            }
            bool atStart = e.m_Start == node;

            Entity prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
            if (!EntityManager.HasComponent<RoadData>(prefab))
            {
                reason = "not-road";
                return false;
            }
            bool highway = (EntityManager.GetComponentData<RoadData>(prefab).m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0;

            Composition composition = EntityManager.GetComponentData<Composition>(edge);
            if (!EntityManager.HasComponent<NetCompositionData>(composition.m_Edge) || !EntityManager.HasBuffer<NetCompositionLane>(composition.m_Edge))
            {
                reason = "no-composition";
                return false;
            }

            // The node piece of this segment end: leave crossings, signals and the like alone.
            // (Not Intersection: CompositionSelectSystem sets it on every two-segment node where the two
            // segments are different road prefabs, which is exactly where lane counts change. A crosswalk
            // there is flagged separately: added by hand, or a footpath joining the node.)
            Entity nodeComposition = atStart ? composition.m_StartNode : composition.m_EndNode;
            if (EntityManager.HasComponent<NetCompositionData>(nodeComposition))
            {
                CompositionFlags flags = EntityManager.GetComponentData<NetCompositionData>(nodeComposition).m_Flags;
                const CompositionFlags.General blockedGeneral = CompositionFlags.General.Crosswalk | CompositionFlags.General.TrafficLights | CompositionFlags.General.Roundabout | CompositionFlags.General.LevelCrossing | CompositionFlags.General.AllWayStop | CompositionFlags.General.DeadEnd;
                const CompositionFlags.Side blockedSide = CompositionFlags.Side.AddCrosswalk;
                if ((flags.m_General & blockedGeneral) != 0 || ((flags.m_Left | flags.m_Right) & blockedSide) != 0)
                {
                    reason = "crossing-or-signal";
                    return false;
                }
            }

            NetCompositionData compositionData = EntityManager.GetComponentData<NetCompositionData>(composition.m_Edge);
            if (!ReadEnd(edge, atStart, out Segment road, out EdgeNodeGeometry nodeGeometry))
            {
                reason = "no-geometry";
                return false;
            }

            float3 mouthLeft = atStart ? road.m_Left.a : road.m_Left.d;
            float3 mouthRight = atStart ? road.m_Right.a : road.m_Right.d;
            float width = math.max(1f, compositionData.m_Width);

            toward.Clear();
            from.Clear();
            int twoWay = 0;
            DynamicBuffer<NetCompositionLane> lanes = EntityManager.GetBuffer<NetCompositionLane>(composition.m_Edge, isReadOnly: true);
            for (int i = 0; i < lanes.Length; i++)
            {
                NetCompositionLane lane = lanes[i];
                if ((lane.m_Flags & (LaneFlags.Master | LaneFlags.Road | LaneFlags.Parking | LaneFlags.Virtual)) != LaneFlags.Road)
                {
                    continue;
                }
                if ((lane.m_Flags & LaneFlags.Twoway) != 0)
                {
                    twoWay++;
                    continue;
                }
                // Lanes run from the start to the end of the segment unless inverted.
                bool forward = (lane.m_Flags & LaneFlags.Invert) == 0;
                bool entersNode = atStart ? !forward : forward;
                // Where LaneSystem puts the lane end across the mouth (a fraction for now; turned into a
                // lateral position once the junction axis is known).
                float t = lane.m_Position.x / width + 0.5f;
                (entersNode ? toward : from).Add(t);
            }

            info = new LegInfo
            {
                Leg = new Leg
                {
                    Edge = edge,
                    AtStart = atStart,
                    RoadBefore = road,
                    NodeBefore = nodeGeometry,
                },
                Highway = highway,
                Width = compositionData.m_Width,
                MouthLeft = mouthLeft,
                MouthRight = mouthRight,
                TwoWay = twoWay,
                TowardOther = toward,
                FromOther = from,
            };
            return true;
        }

        /// <summary>Lane fractions across a mouth turned into sorted positions along the lateral axis.</summary>
        private static void Project(List<float> fractions, float3 left, float3 right, float2 lateral)
        {
            for (int i = 0; i < fractions.Count; i++)
            {
                fractions[i] = math.dot(math.lerp(left, right, fractions[i]).xz, lateral);
            }
            fractions.Sort();
        }

        private static float MaxShift(List<float> x, List<float> y)
        {
            float shift = 0f;
            for (int i = 0; i < x.Count; i++)
            {
                shift = math.max(shift, math.abs(x[i] - y[i]));
            }
            return shift;
        }

        /// <summary>Per-junction value for a node: the tool row for previews of the road tool, else what is stored.</summary>
        private int JunctionValue(Entity node, bool preview)
        {
            if (preview)
            {
                if (m_RoadToolActive)
                {
                    return ToolValue;
                }
                Entity original = EntityManager.GetComponentData<Temp>(node).m_Original;
                return original != Entity.Null && m_Overrides.TryGetValue(original, out int stored) ? stored : ToolDefault;
            }
            return m_Overrides.TryGetValue(node, out int value) ? value : ToolDefault;
        }

        /// <summary>Lateral position of the lane nearest the kerb: the leftmost or rightmost of the junction's left.</summary>
        private static float Kerbmost(List<float> lanes, float flip, bool kerbIsLeft)
        {
            float best = kerbIsLeft ? float.MinValue : float.MaxValue;
            foreach (float lane in lanes)
            {
                float p = lane * flip;
                best = kerbIsLeft ? math.max(best, p) : math.min(best, p);
            }
            return best;
        }

        /// <summary>Distance from the kerb-side lane to the nearest other lane of the same direction.</summary>
        private static float NextLaneSpacing(List<float> lanes, float flip, float kerb)
        {
            float best = float.MaxValue;
            foreach (float lane in lanes)
            {
                float d = math.abs(lane * flip - kerb);
                if (d > 0.1f)
                {
                    best = math.min(best, d);
                }
            }
            return best == float.MaxValue ? 0f : best;
        }

        /// <summary>Per-junction turn-lane switch: the tool row's for previews of the road tool, else what is stored.</summary>
        private bool JunctionTurnLane(Entity node, bool preview)
        {
            if (preview)
            {
                if (m_RoadToolActive)
                {
                    return ToolTurnLane;
                }
                Entity original = EntityManager.GetComponentData<Temp>(node).m_Original;
                return original != Entity.Null && m_TurnLanes.Contains(original);
            }
            return m_TurnLanes.Contains(node);
        }

        /// <summary>
        /// Per-junction placement of the taper (1.13.4): "outside the stretch replaced". The road tool's previews in
        /// Replace mode, and junctions it has just applied there, follow the taper row's switch (ToolOutside); an
        /// applied junction stores the result, or drops what it had when the switch is off. Other previews take the
        /// original's, real junctions what is stored. False: the option's placement applies.
        /// </summary>
        private bool JunctionPlacement(Entity node, bool preview, bool applied, LegInfo narrow, LegInfo wide, out TaperPlacement placement)
        {
            placement = TaperPlacement.Centered;
            if (preview && !m_RoadToolActive && ToolOutside && m_ToolSystem.activeTool == m_NetTool)
            {
                NotePreviewPlacement(node, $"stays as the option has it: the road tool is not in Replace mode for this ({m_NetTool.actualMode})", narrow, wide);
            }
            if ((preview && m_RoadToolActive) || applied)
            {
                bool outside = ToolOutside && OutsidePlacement(narrow, wide, out placement);
                if (preview)
                {
                    NotePreviewPlacement(node, outside ? $"goes outside the stretch ({placement})"
                        : !ToolOutside ? "stays as the option has it: the outside switch is off"
                        : "stays as the option has it: the road being placed is on neither side, or on both", narrow, wide);
                }
                if (applied)
                {
                    if (outside)
                    {
                        if (!m_Placements.TryGetValue(node, out TaperPlacement old) || old != placement)
                        {
                            m_Placements[node] = placement;
                            Mod.Detail($"Taper at node {node.Index}:{node.Version} goes outside the stretch replaced ({(placement == TaperPlacement.WiderRoad ? "into the wider road" : "into the narrower road")})");
                        }
                    }
                    else if (m_Placements.Remove(node))
                    {
                        Mod.Detail($"Taper at node {node.Index}:{node.Version} back to the option's placement");
                    }
                }
                return outside;
            }
            if (preview)
            {
                Entity original = EntityManager.GetComponentData<Temp>(node).m_Original;
                return original != Entity.Null && m_Placements.TryGetValue(original, out placement);
            }
            return m_Placements.TryGetValue(node, out placement);
        }

        private string m_PreviewPlacementNote;

        /// <summary>
        /// The half of a leg's segment next to the junction as its curve makes it (1.17.9), node-oriented: from the curve's
        /// end at the junction to its middle, as wide as the half is there and as far to the side of the curve. For the
        /// side of a taper outside the stretch replaced that is pulled to the node (TaperGeometry.Apply, pullIdeal).
        /// </summary>
        private Segment? IdealNearHalf(Leg leg)
        {
            if (leg.Edge == Entity.Null || !EntityManager.HasComponent<Curve>(leg.Edge))
            {
                return null;
            }
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(leg.Edge).m_Bezier;
            Segment half = leg.Extended ? leg.NearOriginal : leg.RoadBefore;   // edge-oriented
            float3 farLeft = leg.AtStart ? half.m_Left.d : half.m_Left.a;
            float3 farRight = leg.AtStart ? half.m_Right.d : half.m_Right.a;
            float3 middle = MathUtils.Position(curve, 0.5f);
            float3 way = MathUtils.Tangent(curve, 0.5f);
            float2 leftOf = math.normalizesafe(new float2(-way.z, way.x));
            if (math.all(leftOf == 0f))
            {
                return null;
            }
            float offsetLeft = math.dot((farLeft - middle).xz, leftOf);
            float offsetRight = math.dot((farRight - middle).xz, leftOf);
            Bezier4x3 part = MathUtils.Cut(curve, leg.AtStart ? new Bounds1(0f, 0.5f) : new Bounds1(0.5f, 1f));
            var ideal = new Segment
            {
                m_Left = NetUtils.OffsetCurveLeftSmooth(part, new float2(offsetLeft)),
                m_Right = NetUtils.OffsetCurveLeftSmooth(part, new float2(offsetRight)),
            };
            ideal.m_Length = new float2(MathUtils.Length(ideal.m_Left), MathUtils.Length(ideal.m_Right));
            return leg.AtStart ? ideal : TaperGeometry.Reverse(ideal);
        }

        /// <summary>
        /// 1.17.0: lets the road taking a taper outside the stretch replaced give most of its length. The split between
        /// its two halves moves away from the junction (TaperGeometry.Resplit) when its own half is too short for the
        /// taper and nothing at its other end needs the other half: a dead end, a crossing, or a plain node into the same
        /// road type (no taper there). Its far end is left exactly as it was.
        /// </summary>
        private void TryExtend(Entity node, ref Leg leg, float length, bool preview)
        {
            if (leg.Edge == Entity.Null || !EntityManager.HasComponent<Edge>(leg.Edge) || m_StretchOfEdge.ContainsKey(leg.Edge))
            {
                return;
            }
            float nearLength = TaperGeometry.CenterLength(leg.RoadBefore);
            if (length <= nearLength * 0.78f - 0.5f || !ReadFar(leg.Edge, leg.AtStart, out Segment far))
            {
                m_DiagExtend = $"; outside road not extended (its half {nearLength:F0} m is enough)";
                return;
            }
            Edge edge = EntityManager.GetComponentData<Edge>(leg.Edge);
            Entity farNode = leg.AtStart ? edge.m_End : edge.m_Start;
            if (farNode == node || !FarEndFree(leg.Edge, farNode))
            {
                m_DiagExtend = $"; outside road not extended: its other end {farNode.Index}:{farNode.Version} needs its half ({(m_Applied.ContainsKey(farNode) ? "tapered" : "another road type or a stretch")})";
                return;
            }
            float farLength = TaperGeometry.CenterLength(far);
            float total = nearLength + farLength;
            float target = math.min(length / 0.78f + 1f, total - math.max(3f, total * 0.1f));
            if (target <= nearLength + 0.5f || !TaperGeometry.Resplit(leg.RoadBefore, far, leg.AtStart, target, out Segment newNear, out Segment newFar))
            {
                m_DiagExtend = $"; outside road not extended: too short ({total:F0} m)";
                return;
            }
            m_DiagExtend = $"; outside road {leg.Edge.Index} extended: half {nearLength:F0} -> {target:F0} m of {total:F0} m";
            leg.Extended = true;
            leg.NearOriginal = leg.RoadBefore;
            leg.FarBefore = far;
            leg.FarAfter = newFar;
            leg.RoadBefore = newNear;
            if (!preview)
            {
                Mod.Detail($"Junction {node.Index}:{node.Version}: segment {leg.Edge.Index} gives the taper {target:F0} m of its {total:F0} m (its half next to the junction is {nearLength:F0} m)");
            }
        }

        /// <summary>Nothing at the segment's other end tapers into that half: no taper there now, and none can come (same road type, or not two segments).</summary>
        private bool FarEndFree(Entity edge, Entity farNode)
        {
            if (farNode == Entity.Null || !EntityManager.Exists(farNode) || !EntityManager.HasBuffer<ConnectedEdge>(farNode) || m_Applied.ContainsKey(farNode))
            {
                return false;
            }
            if (EntityManager.HasComponent<Temp>(farNode))
            {
                Entity original = EntityManager.GetComponentData<Temp>(farNode).m_Original;
                if (original != Entity.Null && m_Applied.ContainsKey(original))
                {
                    return false;
                }
            }
            Entity prefab = PrefabOf(edge);
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(farNode, true);
            int count = 0;
            Entity other = Entity.Null;
            for (int i = 0; i < connected.Length; i++)
            {
                Entity e = connected[i].m_Edge;
                if (EntityManager.HasComponent<Deleted>(e))
                {
                    continue;
                }
                count++;
                if (e != edge)
                {
                    other = e;
                }
            }
            if (count == 2)
            {
                return other != Entity.Null && PrefabOf(other) == prefab && !m_StretchOfEdge.ContainsKey(other);
            }
            return true;   // a dead end or a crossing
        }

        /// <summary>
        /// Diagnostics (1.16.2): how a preview junction's taper was placed, logged when it changes. On 2026-12-16 a
        /// preview showed the taper centred on the new nodes with the outside switch on, while the junctions applied
        /// just before had gone outside.
        /// </summary>
        private void NotePreviewPlacement(Entity node, string what, LegInfo narrow, LegInfo wide)
        {
            NetPrefab tool = m_NetTool.prefab;
            string note = $"Preview taper {what}. Narrower road {PrefabName(narrow.Leg.Edge)} (segment {narrow.Leg.Edge.Index}), "
                + $"wider road {PrefabName(wide.Leg.Edge)} (segment {wide.Leg.Edge.Index}), road being placed {(tool != null ? tool.name : "none")}";
            string key = $"{what}|{PrefabName(narrow.Leg.Edge)}|{PrefabName(wide.Leg.Edge)}|{(tool != null ? tool.name : "none")}";
            if (key != m_PreviewPlacementNote)
            {
                m_PreviewPlacementNote = key;
                Mod.Detail($"{note} (node {node.Index}:{node.Version}).");
            }
        }

        /// <summary>
        /// The leg of the road type the tool is placing is the stretch replaced: the taper goes into the other leg
        /// (into the wider road when the narrower one was placed, and the other way round). False when both legs
        /// or neither are of that type.
        /// </summary>
        private bool OutsidePlacement(LegInfo narrow, LegInfo wide, out TaperPlacement placement)
        {
            placement = TaperPlacement.Centered;
            NetPrefab prefab = m_NetTool.prefab;
            if (prefab == null || !m_PrefabSystem.TryGetEntity(prefab, out Entity toolPrefab))
            {
                return false;
            }
            bool narrowPlaced = PrefabOf(narrow.Leg.Edge) == toolPrefab;
            bool widePlaced = PrefabOf(wide.Leg.Edge) == toolPrefab;
            if (narrowPlaced == widePlaced)
            {
                return false;
            }
            placement = narrowPlaced ? TaperPlacement.WiderRoad : TaperPlacement.NarrowerRoad;
            return true;
        }

        private Entity PrefabOf(Entity edge)
        {
            return edge != Entity.Null && EntityManager.HasComponent<PrefabRef>(edge) ? EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab : Entity.Null;
        }

        /// <summary>The road tool just built or rebuilt this junction: give it the tool row's values.</summary>
        private void RecordApplied(Entity node, bool isJunction)
        {
            bool changed = !isJunction || !ToolTurnLane ? m_TurnLanes.Remove(node) : m_TurnLanes.Add(node);
            if (changed)
            {
                Mod.Detail($"Turn lane {(m_TurnLanes.Contains(node) ? "on" : "off")} at node {node.Index}:{node.Version} (built with the road tool)");
            }
            if (!isJunction || ToolValue == ToolDefault)
            {
                m_Overrides.Remove(node);
            }
            else
            {
                m_Overrides[node] = ToolValue;
            }
            // Snapping off (1.14.2): the road stays where it was put, now and when rebuilt (Even: no sideways move).
            // Nothing chosen in the row (1.14.6): as the game does, no alignment, kept when rebuilt.
            int side = m_ReplaceSnapOff || ToolLaneSide == ToolSideOption ? (int)LaneSide.Even : ToolLaneSide;
            if (!isJunction || side == ToolSideOption)
            {
                if (m_LaneSides.Remove(node))
                {
                    Mod.Detail($"Lane alignment at node {node.Index}:{node.Version} back to the option (built with the road tool)");
                }
            }
            else if (!m_LaneSides.TryGetValue(node, out LaneSide old) || old != (LaneSide)side)
            {
                m_LaneSides[node] = (LaneSide)side;
                Mod.Detail($"Lane alignment {(LaneSide)side} at node {node.Index}:{node.Version} (built with the road tool{(m_ReplaceSnapOff ? ", snapping off" : string.Empty)})");
            }
        }

        /// <summary>
        /// Per-junction lane alignment on one-way roads (1.14.0): the tool row's for previews of the road tool in Replace
        /// mode (the option's when the row follows it), else what is stored for the junction (or its original), else
        /// the option's.
        /// </summary>
        private LaneSide JunctionLaneSide(Entity node, bool preview)
        {
            LaneSide option = Mod.Setting != null ? Mod.Setting.OneWayLaneSide : LaneSide.Auto;
            if (preview)
            {
                if (m_RoadToolActive)
                {
                    // Nothing chosen in the row, or snapping off: as the game does, no alignment (1.14.6, 1.14.2).
                    return m_ReplaceSnapOff || ToolLaneSide == ToolSideOption ? LaneSide.Even : (LaneSide)ToolLaneSide;
                }
                Entity original = EntityManager.GetComponentData<Temp>(node).m_Original;
                return original != Entity.Null && m_LaneSides.TryGetValue(original, out LaneSide stored) ? stored : option;
            }
            return m_LaneSides.TryGetValue(node, out LaneSide value) ? value : option;
        }

        // ---------------------------------------------------------------- loop watch (1.13.15)

        /// <summary>
        /// 2026-12-14: two tapered junctions sharing a short segment (turn lane on, taper outside the stretch
        /// replaced) were rebuilt by the game every frame, for minutes, with no edit going on, and tapered again
        /// each time, each taper starting from the last one's shape; a spike of ground grew at one of them and
        /// stayed through a full terrain redraw. Turning the turn lane off stopped it, turning it on started it
        /// again. What marks them Updated every frame is not known yet: a junction tapered in LoopFrames of
        /// LoopWindow frames without an edit is left untapered (the game's own shape) until it is edited, and
        /// what is set on it and round it is logged.
        /// </summary>
        private struct LoopTrack
        {
            public int WindowStart;
            public int Frames;
            public int LastFrame;
        }

        private const int LoopWindow = 90;
        private const int LoopFrames = 45;
        private readonly Dictionary<Entity, LoopTrack> m_LoopTrack = new Dictionary<Entity, LoopTrack>();
        private readonly HashSet<Entity> m_Frozen = new HashSet<Entity>();
        private int m_LoopPruneFrame;

        /// <summary>True when the junction is to be left untapered (looping).</summary>
        private bool WatchLoop(Entity node, DynamicBuffer<ConnectedEdge> connected)
        {
            int frame = UnityEngine.Time.frameCount;
            bool edited = EntityManager.HasComponent<Applied>(node);
            for (int i = 0; i < connected.Length && !edited; i++)
            {
                edited = EntityManager.HasComponent<Applied>(connected[i].m_Edge);
            }
            if (m_Frozen.Contains(node))
            {
                if (!edited)
                {
                    return true;
                }
                m_Frozen.Remove(node);
                m_LoopTrack.Remove(node);
                Mod.Log.Info($"Junction {node.Index}:{node.Version} edited: tapered again (it had been left untapered while the game rebuilt it every frame).");
                return false;
            }
            if (edited)
            {
                m_LoopTrack.Remove(node);
                return false;
            }
            if (frame - m_LoopPruneFrame > 600 && m_LoopTrack.Count > 64)
            {
                m_LoopPruneFrame = frame;
                var stale = new List<Entity>();
                foreach (KeyValuePair<Entity, LoopTrack> pair in m_LoopTrack)
                {
                    if (frame - pair.Value.LastFrame > LoopWindow)
                    {
                        stale.Add(pair.Key);
                    }
                }
                foreach (Entity key in stale)
                {
                    m_LoopTrack.Remove(key);
                }
            }
            m_LoopTrack.TryGetValue(node, out LoopTrack track);
            if (track.LastFrame == frame && track.Frames > 0)
            {
                return false;
            }
            if (track.Frames == 0 || frame - track.WindowStart > LoopWindow)
            {
                track.WindowStart = frame;
                track.Frames = 0;
            }
            track.Frames++;
            track.LastFrame = frame;
            m_LoopTrack[node] = track;
            if (track.Frames < LoopFrames)
            {
                return false;
            }
            m_LoopTrack.Remove(node);
            m_Frozen.Add(node);
            Mod.Log.Warn($"Junction {node.Index}:{node.Version} was rebuilt by the game in {track.Frames} of the last {frame - track.WindowStart + 1} frames with no edit: "
                + $"left with the game's own shape (no taper) until it is edited, so that it stops. {DescribeLoop(node, connected)}");
            MarkUpdated(node);   // the game rebuilds it once more, untapered
            return true;
        }

        private string Flags(Entity entity)
        {
            if (!EntityManager.Exists(entity))
            {
                return "gone";
            }
            var flags = new List<string>();
            if (EntityManager.HasComponent<Updated>(entity)) flags.Add("Updated");
            if (EntityManager.HasComponent<Applied>(entity)) flags.Add("Applied");
            if (EntityManager.HasComponent<Created>(entity)) flags.Add("Created");
            if (EntityManager.HasComponent<BatchesUpdated>(entity)) flags.Add("BatchesUpdated");
            if (EntityManager.HasComponent<Deleted>(entity)) flags.Add("Deleted");
            if (EntityManager.HasComponent<Temp>(entity)) flags.Add("Temp");
            if (EntityManager.HasComponent<Game.Tools.Hidden>(entity)) flags.Add("Hidden");
            return flags.Count == 0 ? "-" : string.Join("+", flags);
        }

        /// <summary>Component types not from the game or Unity: other mods' data on the entity.</summary>
        private string ModComponents(Entity entity)
        {
            if (!EntityManager.Exists(entity))
            {
                return string.Empty;
            }
            var names = new List<string>();
            using (NativeArray<ComponentType> types = EntityManager.GetComponentTypes(entity, Allocator.Temp))
            {
                foreach (ComponentType type in types)
                {
                    Type managed = type.GetManagedType();
                    string ns = managed?.Namespace ?? string.Empty;
                    if (managed == null || ns.StartsWith("Game") || ns.StartsWith("Unity") || ns.StartsWith("Colossal"))
                    {
                        continue;
                    }
                    names.Add(managed.FullName);
                }
            }
            return names.Count == 0 ? string.Empty : $" mod data [{string.Join(", ", names)}]";
        }

        private string DescribeLoop(Entity node, DynamicBuffer<ConnectedEdge> connected)
        {
            var text = new System.Text.StringBuilder();
            text.Append($"This frame: {m_ChangedNodes.CalculateEntityCount()} nodes and {m_ChangedEdges.CalculateEntityCount()} segments Updated. ");
            text.Append($"Node: {Flags(node)}{ModComponents(node)}");
            if (EntityManager.HasBuffer<Game.Net.SubLane>(node))
            {
                text.Append($", {EntityManager.GetBuffer<Game.Net.SubLane>(node, true).Length} lanes");
            }
            text.Append(m_TurnLanes.Contains(node) ? ", turn lane on" : string.Empty);
            text.Append(m_Placements.ContainsKey(node) ? $", taper placement {m_Placements[node]}" : string.Empty);
            text.Append(m_LaneSides.ContainsKey(node) ? $", lane alignment {m_LaneSides[node]}" : string.Empty);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edge = connected[i].m_Edge;
                if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<Edge>(edge))
                {
                    continue;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(edge);
                Entity other = ends.m_Start == node ? ends.m_End : ends.m_Start;
                text.Append($"; segment {edge.Index}:{edge.Version}: {Flags(edge)}{ModComponents(edge)}");
                if (EntityManager.HasComponent<Curve>(edge))
                {
                    text.Append($", {EntityManager.GetComponentData<Curve>(edge).m_Length:F1} m");
                }
                if (EntityManager.HasBuffer<Game.Buildings.ConnectedBuilding>(edge))
                {
                    DynamicBuffer<Game.Buildings.ConnectedBuilding> buildings = EntityManager.GetBuffer<Game.Buildings.ConnectedBuilding>(edge, true);
                    int updated = 0;
                    for (int b = 0; b < buildings.Length; b++)
                    {
                        if (EntityManager.HasComponent<Updated>(buildings[b].m_Building))
                        {
                            updated++;
                        }
                    }
                    text.Append($", buildings {buildings.Length} ({updated} Updated)");
                }
                text.Append($", other end node {other.Index}:{other.Version}: {Flags(other)}{(m_Applied.ContainsKey(other) ? " tapered" : string.Empty)}{(m_Frozen.Contains(other) ? " left untapered" : string.Empty)}{ModComponents(other)}");
            }
            // 1.13.18: everything Updated this frame, to find what keeps the junction being rebuilt (with the option
            // "Detailed log" since 1.13.21: it found the high school's lot paths on 2026-12-14).
            if (Mod.Detailed)
            {
                float3 at = EntityManager.GetComponentData<Node>(node).m_Position;
                text.Append(". Updated now:");
                AppendUpdated(text, m_ChangedNodes, at);
                AppendUpdated(text, m_ChangedEdges, at);
            }
            return text.ToString();
        }

        private PrefabSystem m_PrefabSystemForLog;

        private string PrefabName(Entity entity)
        {
            if (!EntityManager.HasComponent<PrefabRef>(entity))
            {
                return "?";
            }
            try
            {
                m_PrefabSystemForLog ??= World.GetOrCreateSystemManaged<PrefabSystem>();
                return m_PrefabSystemForLog.GetPrefab<PrefabBase>(EntityManager.GetComponentData<PrefabRef>(entity)).name;
            }
            catch
            {
                return "?";
            }
        }

        private void AppendUpdated(System.Text.StringBuilder text, EntityQuery query, float3 at)
        {
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                int shown = 0;
                foreach (Entity entity in entities)
                {
                    if (shown++ >= 16)
                    {
                        text.Append(" ...");
                        break;
                    }
                    float3 p = EntityManager.HasComponent<Node>(entity) ? EntityManager.GetComponentData<Node>(entity).m_Position
                        : EntityManager.HasComponent<Curve>(entity) ? MathUtils.Position(EntityManager.GetComponentData<Curve>(entity).m_Bezier, 0.5f) : at;
                    text.Append($" [{(EntityManager.HasComponent<Node>(entity) ? "node" : "segment")} {entity.Index}:{entity.Version} {PrefabName(entity)} {math.distance(p.xz, at.xz):F0} m away");
                    if (EntityManager.HasComponent<Game.Common.Owner>(entity))
                    {
                        Entity owner = EntityManager.GetComponentData<Game.Common.Owner>(entity).m_Owner;
                        text.Append($", owned by {owner.Index}:{owner.Version} {PrefabName(owner)}");
                    }
                    if (EntityManager.HasBuffer<Game.Net.SubLane>(entity))
                    {
                        text.Append($", {EntityManager.GetBuffer<Game.Net.SubLane>(entity, true).Length} lanes");
                    }
                    text.Append($", {Flags(entity)}{ModComponents(entity)}]");
                }
            }
        }

        // ---- preview junctions the game did not mark Updated (1.17.2) ----
        // 2026-12-16: in a partial replace over two segments, one end of the stretch showed no taper in the preview,
        // though both were tapered once applied. That end's junction was never refreshed while its roads were of two
        // types: the preview piece takes the new road type (PartialReplaceSystem.ShowResultInPreview) in a later frame
        // than the one the junction was made in, and nothing marks it Updated then. In Replace mode, every frame, a
        // preview junction of two road types that has not been tapered is refreshed, once for each pair of roads.
        private readonly Dictionary<Entity, (Entity, Entity, Entity, Entity)> m_PreviewTried = new Dictionary<Entity, (Entity, Entity, Entity, Entity)>();

        private (Entity, Entity, Entity, Entity) PreviewSignature(Entity e0, Entity e1)
        {
            return (e0, PrefabOf(e0), e1, PrefabOf(e1));
        }

        private List<Entity> MissedPreviewJunctions()
        {
            if (!m_RoadToolActive || (Mod.Setting != null && (!Mod.Setting.Enabled || !Mod.Setting.ApplyToPreview)) || m_PreviewNodes.IsEmptyIgnoreFilter)
            {
                return null;
            }
            List<Entity> missed = null;
            using (NativeArray<Entity> nodes = m_PreviewNodes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    if (m_PreviewTapers.ContainsKey(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
                    {
                        continue;
                    }
                    DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
                    if (connected.Length != 2 || connected[0].m_Edge == connected[1].m_Edge)
                    {
                        continue;
                    }
                    Entity e0 = connected[0].m_Edge;
                    Entity e1 = connected[1].m_Edge;
                    if (PrefabOf(e0) == PrefabOf(e1))
                    {
                        continue;
                    }
                    if (m_PreviewTried.TryGetValue(node, out (Entity, Entity, Entity, Entity) tried) && tried.Equals(PreviewSignature(e0, e1)))
                    {
                        continue;   // tried with these roads already
                    }
                    (missed ??= new List<Entity>()).Add(node);
                    Mod.Detail($"Preview junction {node.Index}:{node.Version}: its roads are of two types now and it was not tapered yet; tapering it.");
                }
            }
            return missed;
        }

        // ---- diagnostics of preview junctions (1.17.1) ----
        private string m_DiagStage;
        private string m_DiagExtend;
        private readonly Dictionary<Entity, string> m_PreviewNotes = new Dictionary<Entity, string>();

        private void Refresh(Entity node, bool rebuild)
        {
            m_DiagStage = null;
            m_DiagExtend = null;
            RefreshCore(node, rebuild);
            if (!EntityManager.Exists(node) || !EntityManager.HasComponent<Temp>(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
            if (connected.Length != 2 || PrefabOf(connected[0].m_Edge) == PrefabOf(connected[1].m_Edge))
            {
                return;
            }
            Entity e0 = connected[0].m_Edge;
            Entity e1 = connected[1].m_Edge;
            if (m_PreviewTried.Count > 512)
            {
                m_PreviewTried.Clear();
            }
            m_PreviewTried[node] = PreviewSignature(e0, e1);
            string status = m_PreviewTapers.TryGetValue(node, out PreviewTaper taper) && taper.GameShape
                ? $"left as the game shapes it ({taper.Length:F0} m, {taper.Asked:F0} m wanted)"
                : m_PreviewTapers.ContainsKey(node)
                ? $"tapered {taper.Length:F0} m{(taper.Inside > 0f ? $" ({taper.Inside:F0} m inside the stretch)" : string.Empty)}"
                : $"not tapered ({m_DiagStage ?? "left before the taper"})";
            status += m_DiagExtend ?? string.Empty;
            if (!m_PreviewNotes.TryGetValue(node, out string old) || old != status)
            {
                if (m_PreviewNotes.Count > 512)
                {
                    m_PreviewNotes.Clear();
                }
                m_PreviewNotes[node] = status;
                Mod.Detail($"Preview junction {node.Index}:{node.Version} ({PrefabName(e0)} {CenterLengthOf(e0)} / {PrefabName(e1)} {CenterLengthOf(e1)}): {status}");
            }
        }

        /// <summary>For the log: a segment's length along the middle of the road (both halves), as "123 m".</summary>
        private string CenterLengthOf(Entity edge)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<EdgeGeometry>(edge))
            {
                return "?";
            }
            EdgeGeometry g = EntityManager.GetComponentData<EdgeGeometry>(edge);
            return $"{TaperGeometry.CenterLength(g.m_Start) + TaperGeometry.CenterLength(g.m_End):F0} m";
        }

        private void RefreshCore(Entity node, bool rebuild)
        {
            Forget(node);
            m_PreviewTapers.Remove(node);
            m_KerbLinks.Remove(node);
            if (!EntityManager.Exists(node) || !EntityManager.HasComponent<NodeGeometry>(node) || !EntityManager.HasBuffer<ConnectedEdge>(node) || EntityManager.HasComponent<Deleted>(node))
            {
                return;
            }
            bool preview = EntityManager.HasComponent<Temp>(node);
            if (preview && Mod.Setting != null && !Mod.Setting.ApplyToPreview)
            {
                return;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true);
            if (!preview && !rebuild && connected.Length == 2 && WatchLoop(node, connected))
            {
                return;
            }
            connected = EntityManager.GetBuffer<ConnectedEdge>(node, isReadOnly: true);   // WatchLoop may change structure (Updated)
            if (preview && connected.Length == 2)
            {
                // A preview copy of an existing node only lists the preview segments joining it, so a copy of
                // a crossroads where one road is being replaced can look like a plain two-segment node. Only
                // taper copies of nodes that really join two segments.
                Entity original = EntityManager.GetComponentData<Temp>(node).m_Original;
                if (original != Entity.Null && EntityManager.HasBuffer<ConnectedEdge>(original) && EntityManager.GetBuffer<ConnectedEdge>(original, isReadOnly: true).Length != 2)
                {
                    return;
                }
            }
            bool applied = !preview && m_RoadToolActive && EntityManager.HasComponent<Applied>(node);
            if (connected.Length != 2)
            {
                if (applied)
                {
                    RecordApplied(node, false);
                }
                return;
            }
            if (applied)
            {
                RecordApplied(node, true);
            }
            if (EntityManager.HasComponent<Roundabout>(node) || EntityManager.HasComponent<TrafficLights>(node))
            {
                Count(rebuild, "crossing-or-signal");
                return;
            }
            Entity edgeA = connected[0].m_Edge;
            Entity edgeB = connected[1].m_Edge;
            if (edgeA == edgeB)
            {
                return;
            }
            if (!ReadLeg(node, preview, edgeA, m_LanesA1, m_LanesA2, out LegInfo a, out string reason) || !ReadLeg(node, preview, edgeB, m_LanesB1, m_LanesB2, out LegInfo b, out reason))
            {
                m_DiagStage = $"segment not read: {reason}";
                if (reason != "not-road")
                {
                    Count(rebuild, reason);
                }
                return;
            }
            bool highwayJunction = a.Highway && b.Highway;
            if (highwayJunction && !OwnHighways)
            {
                Count(rebuild, ShltPresent ? "highway-left-to-SHLT" : "highway-off");
                return;
            }

            int junctionValue = JunctionValue(node, preview);
            if (junctionValue == ToolOff)
            {
                Count(rebuild, "off-here");
                return;
            }

            // Lanes from a into b must continue as lanes of b leaving the node, and the other way round.
            int ab = a.TowardOther.Count, ba = a.FromOther.Count;
            int abOut = b.FromOther.Count, baIn = b.TowardOther.Count;
            if ((ab > 0) != (abOut > 0) || (ba > 0) != (baIn > 0))
            {
                Count(rebuild, "direction-change");
                return;
            }
            int laneChange = math.max(math.abs(ab - abOut), math.abs(ba - baIn));
            if (laneChange == 0 && a.TwoWay != b.TwoWay)
            {
                laneChange = 1;
            }

            // Lateral axis of the junction: perpendicular to the line from mouth a to mouth b.
            float3 centerA = (a.MouthLeft + a.MouthRight) * 0.5f;
            float3 centerB = (b.MouthLeft + b.MouthRight) * 0.5f;
            float2 along = math.normalizesafe((centerB - centerA).xz);
            if (math.lengthsq(along) < 0.5f)
            {
                along = math.normalizesafe((a.MouthRight - a.MouthLeft).xz);
                along = new float2(along.y, -along.x);
            }
            float2 lateral = new float2(-along.y, along.x);
            Project(a.TowardOther, a.MouthLeft, a.MouthRight, lateral);
            Project(a.FromOther, a.MouthLeft, a.MouthRight, lateral);
            Project(b.TowardOther, b.MouthLeft, b.MouthRight, lateral);
            Project(b.FromOther, b.MouthLeft, b.MouthRight, lateral);

            float shift = 0f;
            if (laneChange == 0)
            {
                shift = math.max(MaxShift(a.TowardOther, b.FromOther), MaxShift(a.FromOther, b.TowardOther));
            }

            Setting setting = Mod.Setting;
            float baseLength;
            if (junctionValue > 0)
            {
                baseLength = junctionValue;
            }
            else if (highwayJunction)
            {
                baseLength = setting != null ? setting.HighwayTaperLength : 100f;
            }
            else
            {
                baseLength = setting != null ? setting.TaperLength : Setting.DefaultTaperLength;
            }

            // 1.20.0 (the user, 2026-12-17: "15 m set, 20 m shown"): the length set is the taper's length, however many
            // lanes are added or dropped (until 1.19.2 each lane past the first added a third of it). Where the lanes
            // only shift sideways, the default still follows how far they shift; a junction's own length is used as it is.
            float length;
            if (laneChange > 0)
            {
                length = baseLength;
            }
            else if (setting != null && setting.IncludeLaneShifts && shift >= 0.5f)
            {
                length = junctionValue > 0 ? baseLength : baseLength * math.clamp(shift / 3.5f, 0.4f, 2f);
            }
            else
            {
                return;
            }
            length = math.min(length, 400f);

            // a = narrower road. Its share of the extra length depends on the placement option.
            if (b.Width < a.Width - 0.01f || (math.abs(b.Width - a.Width) <= 0.01f && b.TowardOther.Count + b.FromOther.Count < a.TowardOther.Count + a.FromOther.Count))
            {
                LegInfo swap = a;
                a = b;
                b = swap;
            }
            float shareNarrow = 0.5f;
            TaperPlacement placement = setting != null ? setting.Placement : TaperPlacement.Centered;
            bool outsideHere = false;
            if (JunctionPlacement(node, preview, applied, a, b, out TaperPlacement own))
            {
                placement = own;   // outside the stretch replaced (1.13.4)
                outsideHere = true;
            }
            {
                switch (placement)
                {
                    case TaperPlacement.WiderRoad:
                        shareNarrow = 0f;
                        break;
                    case TaperPlacement.NarrowerRoad:
                        shareNarrow = 1f;
                        break;
                }
            }

            // One-way roads (highways mostly): keep one road edge in line and add or drop the lane on the other side.
            int keepSide = 0;
            bool preferAligned = false;
            bool turnLaneApplied = false;
            float alignShareNarrow = 0.5f;
            float alignGap = float.NaN;
            string turnLaneNote = null;
            float2 drivingDir = default;
            bool oneWay = (a.TowardOther.Count > 0) != (a.FromOther.Count > 0) && a.TwoWay == 0 && b.TwoWay == 0;
            if (oneWay && laneChange > 0)
            {
                LaneSide side = JunctionLaneSide(node, preview);
                bool leftHand = m_CityConfiguration.leftHandTraffic;
                switch (side)
                {
                    case LaneSide.Auto:
                        keepSide = leftHand ? -1 : 1;   // add or drop on the kerb side: the left in left-hand traffic
                        preferAligned = true;
                        break;
                    case LaneSide.Left:
                        keepSide = -1;
                        break;
                    case LaneSide.Right:
                        keepSide = 1;
                        break;
                }
                float2 axis = math.normalizesafe(((b.MouthLeft + b.MouthRight) - (a.MouthLeft + a.MouthRight)).xz);
                drivingDir = a.TowardOther.Count > 0 ? axis : -axis;
            }
            else if (laneChange > 0 && JunctionTurnLane(node, preview))
            {
                // Turn lane: in the direction that gains lanes as it drives across, the approaching lane runs
                // on into the through lane and the new lane opens on the centre side. The taper goes into the
                // approaching road, which also takes any sideways move, so the turn-lane road keeps its full
                // width and stays straight. Which road that is follows the lanes, not the widths: a road with
                // more, narrower lanes can be the narrower one.
                float2 axis = math.normalizesafe(((b.MouthLeft + b.MouthRight) - (a.MouthLeft + a.MouthRight)).xz);
                int gainAB = b.FromOther.Count - a.TowardOther.Count;   // driving from a into b
                int gainBA = a.FromOther.Count - b.TowardOther.Count;   // driving from b into a
                if (gainAB > 0 && gainAB >= gainBA)
                {
                    drivingDir = axis;
                }
                else if (gainBA > 0)
                {
                    drivingDir = -axis;
                }
                if (math.lengthsq(drivingDir) > 0.5f)
                {
                    bool leftHand = m_CityConfiguration.leftHandTraffic;
                    keepSide = leftHand ? 1 : -1;   // the kerb: the driver's left in left-hand traffic
                    turnLaneApplied = true;

                    // The game joins the approaching lanes to the block of onward lanes that lines up best (by
                    // the distance between the end lanes; on a tie, the one towards the centre). The approaching
                    // kerb-side lane should run on into the kerb-side (through) lane, not the next one towards
                    // the centre (the turn lane). Move the approaching road sideways only as far as needed for
                    // that: until its kerb-side lane is clearly (TurnLaneMargin) nearer the through lane. Lining
                    // the lanes up fully moved the road by up to a lane's width and made it snake (1.7.1-1.8.1).
                    // Lane positions were measured across the junction looking from the first leg to the
                    // second; flip them if a and b were swapped since.
                    bool fromA = drivingDir.Equals(axis);
                    shareNarrow = fromA ? 1f : 0f;         // taper in the approaching road (a is just the narrower one)
                    alignShareNarrow = fromA ? 1f : 0f;    // and that road moves sideways
                    List<float> approach = fromA ? a.TowardOther : b.TowardOther;
                    List<float> onward = fromA ? b.FromOther : a.FromOther;
                    float flip = math.dot(new float2(-axis.y, axis.x), lateral) < 0f ? -1f : 1f;
                    bool kerbIsLeftOfAxis = fromA == leftHand;   // left of a->b is the driver's left when driving a->b
                    alignGap = 0f;   // no move unless needed (NaN would line up the road edges instead)
                    if (approach.Count > 0 && onward.Count > 1)
                    {
                        float kerbA = Kerbmost(approach, flip, kerbIsLeftOfAxis);
                        float kerbB = Kerbmost(onward, flip, kerbIsLeftOfAxis);
                        float spacing = NextLaneSpacing(onward, flip, kerbB);
                        float toCentre = kerbIsLeftOfAxis ? -1f : 1f;
                        float off = (kerbA - kerbB) * toCentre;    // how far the approaching lane sits towards the turn lane
                        float excess = off - (spacing * 0.5f - TurnLaneMargin);
                        string linkNote = null;
                        if (spacing > 2f * TurnLaneMargin && excess > 0.02f)
                        {
                            if (excess > MaxTurnLaneMove)
                            {
                                // 1.16.0: not moved; the approaching lanes are connected to the through lanes instead, once
                                // the lanes are built (UTurnBlockSystem.LinkKerbLanes; 1.16.1 for several lanes too).
                                if (!preview)
                                {
                                    m_KerbLinks[node] = fromA ? a.Leg.Edge : b.Leg.Edge;
                                }
                                linkNote = $", not moved ({excess:F2} m needed): the lanes linked to the through lanes instead";
                            }
                            else
                            {
                                // Move the approaching road towards the kerb by the excess.
                                alignGap = (fromA ? 1f : -1f) * excess * toCentre;   // a's lane relative to b's, to close
                            }
                        }
                        turnLaneNote = $"{approach.Count} -> {onward.Count} lanes, approaching kerb-side lane {off:F2} m from the through lane towards the turn lane (lane spacing {spacing:F2} m){linkNote}";
                    }
                }
            }

            // A stretch with the same lane change at its other end (a stretch replaced in the middle of a one-way road)
            // takes the whole sideways move, over the whole of its half, instead of easing back to its own line
            // (1.13.27): the junction at its other end does the same with the other half, and CheckHolds undoes it
            // where the two do not end up alike.
            int hold = 0;
            if (!preview && m_HoldRefused.Contains(node) && EntityManager.HasComponent<Applied>(node))
            {
                m_HoldRefused.Remove(node);   // edited: try again
            }
            bool oneSided = false;
            if (oneWay && laneChange > 0 && keepSide != 0 && !m_NoHold.Contains(node) && (preview || !m_HoldRefused.Contains(node)))
            {
                if (MirrorAtOtherEnd(node, preview, b, a))
                {
                    hold = 2;
                }
                else if (MirrorAtOtherEnd(node, preview, a, b))
                {
                    hold = 1;
                }
                else if (ExplicitSide(node, preview))
                {
                    // 1.14.6: a stretch that ends at a crossing or a branch (a ramp leaving, 2026-12-16), with the side
                    // chosen: it is moved as a whole all the same, and eases back just before that junction.
                    bool toB = EndsAtJunction(node, preview, b);
                    bool toA = EndsAtJunction(node, preview, a);
                    if (toA && toB)
                    {
                        toB = b.Width >= a.Width;   // the wider road, the one with the lane added
                        toA = !toB;
                    }
                    hold = toB ? 2 : toA ? 1 : 0;
                    oneSided = hold != 0;
                }
            }

            Leg legA = a.Leg;
            Leg legB = b.Leg;
            // Outside the stretch replaced, the road taking the taper may give most of its length, not only the half next
            // to the junction, when nothing at its other end needs that half (1.17.0).
            int taking = 0;
            if (outsideHere)
            {
                taking = placement == TaperPlacement.NarrowerRoad ? 1 : 2;
                if (taking != hold)
                {
                    if (taking == 1)
                    {
                        TryExtend(node, ref legA, length, preview);
                    }
                    else
                    {
                        TryExtend(node, ref legB, length, preview);
                    }
                }
            }
            Segment roadA = legA.AtStart ? legA.RoadBefore : TaperGeometry.Reverse(legA.RoadBefore);
            Segment roadB = legB.AtStart ? legB.RoadBefore : TaperGeometry.Reverse(legB.RoadBefore);
            EdgeNodeGeometry nodeA = legA.NodeBefore;
            EdgeNodeGeometry nodeB = legB.NodeBefore;

            // Outside the stretch replaced, the replaced road runs on up to the node (where it was split), so the taper
            // starts there rather than at the edge of the node area, a few metres inside the stretch (1.13.5).
            int pull = 0;
            if (outsideHere)
            {
                if (placement == TaperPlacement.WiderRoad && shareNarrow <= 0f)
                {
                    pull = 1;   // a, the narrower road, was replaced
                }
                else if (placement == TaperPlacement.NarrowerRoad && shareNarrow >= 1f)
                {
                    pull = 2;
                }
            }
            float3 nodePosition = EntityManager.GetComponentData<Node>(node).m_Position;

            // The same shape from the game and the same settings give the same taper, to the bit (1.13.20). The
            // turn lane's sideways move is measured on the lanes the last taper made, so it could come out a hair
            // different each time; the terrain under the junction then changed, the high school's lot paths next to
            // it were set to the new ground, their road was rebuilt, and the junction tapered again: every frame
            // (2026-12-14). With nothing changed, nothing changes, and that stops after one round.
            TaperGeometry.Result result;
            float achieved;
            float3 held;
            float3 heldMiddle;
            bool memoHit = false;
            if (!preview && m_Memo.TryGetValue(node, out TaperMemo memo) && memo.Matches(roadA, roadB, nodeA, nodeB, length, shareNarrow, pull, keepSide, turnLaneApplied, hold))
            {
                roadA = memo.OutRoadA;
                roadB = memo.OutRoadB;
                nodeA = memo.OutNodeA;
                nodeB = memo.OutNodeB;
                achieved = memo.Achieved;
                held = memo.Held;
                heldMiddle = memo.HeldMiddle;
                result = memo.Result;
                memoHit = true;
            }
            else
            {
                var fresh = new TaperMemo
                {
                    InRoadA = roadA,
                    InRoadB = roadB,
                    InNodeA = nodeA,
                    InNodeB = nodeB,
                    Length = length,
                    Share = shareNarrow,
                    Pull = pull,
                    KeepSide = keepSide,
                    TurnLane = turnLaneApplied,
                    Hold = hold,
                };
                Segment? pullIdeal = pull == 1 ? IdealNearHalf(legA) : pull == 2 ? IdealNearHalf(legB) : null;
                result = TaperGeometry.Apply(ref roadA, ref roadB, ref nodeA, ref nodeB, length, shareNarrow, out achieved, out held, out heldMiddle, drivingDir, keepSide, preferAligned, alignShareNarrow, alignGap, pull, nodePosition, hold, pullIdeal);
                if (!preview)
                {
                    fresh.OutRoadA = roadA;
                    fresh.OutRoadB = roadB;
                    fresh.OutNodeA = nodeA;
                    fresh.OutNodeB = nodeB;
                    fresh.Achieved = achieved;
                    fresh.Held = held;
                    fresh.HeldMiddle = heldMiddle;
                    fresh.Result = result;
                    if (m_Memo.Count > 1024)
                    {
                        m_Memo.Clear();
                    }
                    m_Memo[node] = fresh;
                }
            }
            if (turnLaneNote != null && !preview && !memoHit)
            {
                Mod.Detail($"Turn lane at node {node.Index}:{node.Version}: {turnLaneNote}, approaching road moved {math.abs(alignGap):F2} m, taper {result}{(result == TaperGeometry.Result.Applied ? $" {achieved:F0} m" : string.Empty)}");
            }
            if (result != TaperGeometry.Result.Applied)
            {
                if (preview && result == TaperGeometry.Result.AlreadyLong)
                {
                    // 1.20.2 (2026-12-17: a stretch dragged near the road's edge showed no taper marks): the stretch moved
                    // to the cursor's side makes the game's own transition longer than asked for, which is left as it is.
                    // It is shown all the same, between the two mouths (TaperGeometry.Apply has not touched the shapes).
                    var gameTaper = new PreviewTaper
                    {
                        Node = node,
                        Asked = length,
                        GameShape = true,
                        EndA1 = roadA.m_Left.a,
                        EndA2 = roadA.m_Right.a,
                        EndB1 = roadB.m_Left.a,
                        EndB2 = roadB.m_Right.a,
                    };
                    gameTaper.Length = math.distance(((gameTaper.EndA1 + gameTaper.EndA2) * 0.5f).xz, ((gameTaper.EndB1 + gameTaper.EndB2) * 0.5f).xz);
                    m_PreviewTapers[node] = gameTaper;
                }
                m_DiagStage = $"{result}, {length:F0} m wanted";
                Count(rebuild, result.ToString());
                return;
            }
            Count(rebuild, (highwayJunction ? "applied-highway-" : "applied-") + (laneChange > 0 ? (turnLaneApplied ? "turn-lane" : "lane-count") : "lane-shift"));

            legA.RoadAfter = legA.AtStart ? roadA : TaperGeometry.Reverse(roadA);
            legB.RoadAfter = legB.AtStart ? roadB : TaperGeometry.Reverse(roadB);
            legA.NodeAfter = nodeA;
            legB.NodeAfter = nodeB;
            legA.Held = hold == 1 ? held : float3.zero;
            legB.Held = hold == 2 ? held : float3.zero;
            legA.HeldMiddle = hold == 1 ? heldMiddle : float3.zero;
            legB.HeldMiddle = hold == 2 ? heldMiddle : float3.zero;
            legA.OneSided = hold == 1 && oneSided;
            legB.OneSided = hold == 2 && oneSided;
            if (math.lengthsq(held) > 0f)
            {
                Count(rebuild, "held-stretch");
                if (!preview && !memoHit)
                {
                    Mod.Detail($"Junction {node.Index}:{node.Version}: stretch {(hold == 1 ? legA.Edge : legB.Edge).Index} moved {math.length(held):F2} m sideways as a whole (the same lane change at its other end).");
                }
            }
            WriteEnd(legA.Edge, legA.AtStart, legA.RoadAfter, legA.NodeAfter);
            WriteEnd(legB.Edge, legB.AtStart, legB.RoadAfter, legB.NodeAfter);
            if (legA.Extended)
            {
                WriteFar(legA.Edge, legA.AtStart, legA.FarAfter);
            }
            if (legB.Extended)
            {
                WriteFar(legB.Edge, legB.AtStart, legB.FarAfter);
            }

            NodeGeometry nodeGeometry = EntityManager.GetComponentData<NodeGeometry>(node);
            nodeGeometry.m_Bounds.min = math.min(nodeGeometry.m_Bounds.min, math.min(nodeA.m_Bounds.min, nodeB.m_Bounds.min));
            nodeGeometry.m_Bounds.max = math.max(nodeGeometry.m_Bounds.max, math.max(nodeA.m_Bounds.max, nodeB.m_Bounds.max));
            EntityManager.SetComponentData(node, nodeGeometry);

            MarkUpdated(legA.Edge);
            MarkUpdated(legB.Edge);
            MarkUpdated(node);
            m_Applied[node] = new Junction { A = legA, B = legB };
            if (preview)
            {
                // For ReplaceLengthTooltipSystem and TaperMarkSystem: the taper runs between the mouths of the two
                // road pieces (where each segment's own shape now starts), the node pieces lengthened between them.
                var taper = new PreviewTaper { Node = node, Length = achieved, Asked = length };
                Mouth(legA, out taper.EndA1, out taper.EndA2);
                Mouth(legB, out taper.EndB1, out taper.EndB2);
                if (taking != 0)
                {
                    // Outside the stretch: what did not fit there runs into the stretch, from the node to its mouth (1.17.0).
                    float3 mouth = taking == 1 ? (taper.EndB1 + taper.EndB2) * 0.5f : (taper.EndA1 + taper.EndA2) * 0.5f;
                    // 1.18.2: measured along the road, into the stretch. The straight distance also took in the 2 m the
                    // node moves sideways when the stretch is moved to the cursor's side (2026-12-17: "2.0 m inside" with
                    // the taper wholly outside, and 1.18.1 then tried to move the node beyond for nothing).
                    Leg replacedLeg = taking == 1 ? legB : legA;
                    float2 into = math.normalizesafe(Way(replacedLeg.Edge, node, false).xz);
                    float inside = math.lengthsq(into) > 0f ? math.dot(mouth.xz - nodePosition.xz, into) : math.distance(mouth.xz, nodePosition.xz);
                    taper.Inside = inside > 1f ? inside : 0f;
                }
                m_PreviewTapers[node] = taper;
            }
            if (!preview)
            {
                if (!rebuild && !memoHit)
                {
                    LastTaperFrame = UnityEngine.Time.frameCount;   // for TerrainRefreshSystem
                    TerrainRefreshSystem.JunctionReshaped(node);     // the terrain round it is redrawn (1.13.7) and checked (1.13.9)
                }
                if (!memoHit)
                {
                    CheckLeg(node, legA);
                    CheckLeg(node, legB);
                }
                // Only an edit schedules settling: the tool marks what it applies with Applied (ApplyNetSystem).
                // A junction the game rebuilds on its own (the terrain under the road settling, the settling
                // itself) is tapered again but not settled again: 1.12.1 settled those too, and on 2026-12-11
                // eight junctions were rebuilt every half second, forever, with nothing being edited.
                if (!rebuild && m_SettleFrame != UnityEngine.Time.frameCount && IsEdit(node, legA.Edge, legB.Edge))
                {
                    m_SettleNodes.Add(node);
                    m_SettleDue = UnityEngine.Time.frameCount + SettleFrames;
                }
            }
        }

        /// <summary>
        /// For ReplaceLengthTooltipSystem: the preview junctions tapered, with the taper length achieved (what the
        /// two segments allowed, up to the length asked for). Entries of preview nodes that have gone are dropped.
        /// </summary>
        internal void CollectPreviewTapers(List<PreviewTaper> output)
        {
            List<Entity> gone = null;
            foreach (KeyValuePair<Entity, PreviewTaper> pair in m_PreviewTapers)
            {
                Entity node = pair.Key;
                if (!EntityManager.Exists(node) || !EntityManager.HasComponent<Temp>(node) || EntityManager.HasComponent<Deleted>(node) || !EntityManager.HasComponent<Node>(node))
                {
                    (gone ??= new List<Entity>()).Add(node);
                    continue;
                }
                output.Add(pair.Value);
            }
            if (gone != null)
            {
                foreach (Entity node in gone)
                {
                    m_PreviewTapers.Remove(node);
                }
            }
        }

        /// <summary>The ends, across the road, of a leg's road piece at the junction (edge-oriented RoadAfter: a at the start node, d at the end node).</summary>
        private static void Mouth(Leg leg, out float3 left, out float3 right)
        {
            left = leg.AtStart ? leg.RoadAfter.m_Left.a : leg.RoadAfter.m_Left.d;
            right = leg.AtStart ? leg.RoadAfter.m_Right.a : leg.RoadAfter.m_Right.d;
        }

        /// <summary>Whether a tool has just applied the junction or one of its two segments (Applied, set by ApplyNetSystem).</summary>
        private bool IsEdit(Entity node, Entity edgeA, Entity edgeB)
        {
            return EntityManager.HasComponent<Applied>(node)
                || (edgeA != Entity.Null && EntityManager.Exists(edgeA) && EntityManager.HasComponent<Applied>(edgeA))
                || (edgeB != Entity.Null && EntityManager.Exists(edgeB) && EntityManager.HasComponent<Applied>(edgeB));
        }

        /// <summary>
        /// For TaperSettleSystem (Modification1): the junctions to rebuild now, once no junction has been tapered
        /// by an edit for SettleFrames frames. Tapers in the frame they cause are not settled again.
        /// </summary>
        internal bool TakeSettleNodes(List<Entity> output)
        {
            if (m_SettleDue < 0 || UnityEngine.Time.frameCount < m_SettleDue)
            {
                return false;
            }
            output.AddRange(m_SettleNodes);
            m_SettleNodes.Clear();
            m_SettleDue = -1;
            m_SettleFrame = UnityEngine.Time.frameCount;
            return output.Count > 0;
        }

        /// <summary>Logs a leg whose tapered shape looks wrong (diagnostics for the brown patches seen on 2026-12-10).</summary>
        private static void CheckLeg(Entity node, Leg leg)
        {
            string problem = TaperGeometry.Check(leg.RoadBefore, leg.NodeBefore, leg.RoadAfter, leg.NodeAfter);
            if (problem != null)
            {
                Mod.Log.Warn($"Taper check at node {node.Index}:{node.Version}, segment {leg.Edge.Index}:{leg.Edge.Version}: {problem}. "
                    + $"Before: {TaperGeometry.Describe(leg.RoadBefore, leg.NodeBefore)}. After: {TaperGeometry.Describe(leg.RoadAfter, leg.NodeAfter)}");
            }
        }
    }
}
