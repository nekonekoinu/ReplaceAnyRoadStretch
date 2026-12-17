using System.Collections.Generic;

using Colossal.Mathematics;

using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;

using Unity.Entities;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// 1.18.0 (planned with the user, 2026-12-16: room for the taper outside the stretch): where the preview's taper
    /// placed outside did not fit on the road outside (the tooltip's "No room outside, inside"), step 2 also gives that
    /// road segment the game's replacement by its own road type. Nothing about it changes (GenerateEdgesSystem keeps its
    /// upgrades, sub-replacements and colour, and marks the preview copy neither Modify nor Upgrade), but its far node
    /// then gets a preview copy, and so does the segment beyond (GenerateNodesSystem.AddConnectedEdges), and the game's
    /// NodeReductionSystem treats that node as it does any node a tool touches: when it only joins two segments of one
    /// type that run on one another (same elevation and upgrades, no owner, directions within about 1.8 degrees, the
    /// joined curve within 0.1 m of both), the two become one (up to the type's longest segment, 200 m on the ground,
    /// 80 m elevated), or, when that would be too long, on the ground the node moves to halve the difference. Either
    /// way the segment outside is longer, and the taper fits on it (with 1.17.0's split of its halves). Where the game
    /// does not join them nothing happens. The preview before the click does not show it.
    /// </summary>
    public partial class PartialReplaceSystem
    {
        private const float OverflowMatch = 4f;     // m: a preview junction and the stretch's end node are the same junction
        private const float JoinDirection = 0.9995f;   // NodeReductionSystem.CanMove

        private struct Overflow
        {
            public float3 Position;
            public float Inside;
            public float Short;   // 1.18.3: the room the taper lacks outside, to the length asked for (at least Inside)
        }

        private struct MergeWatch
        {
            public Entity Junction;
            public Entity Outside;
            public Entity Far;
            public Entity Next;
            public float Inside;
            public float Short;
            public float OutsideLength;
            public float NextLength;
            public Entity OutsideType;
            public float Shift;          // 1.18.1: the far node moved on by this much (0: joined away by the game)
            public float3 FarBefore;
        }

        // 1.18.3: what the taper gains outside for each metre the segment outside grows. 1.18.1 took 0.9 (the share of
        // its length the segment gives, RoadTaperSystem.TryExtend), but the taper takes only 78 % of that (TaperGeometry
        // .Apply): 2026-12-17, a node moved on 31.8 m left 6.5 m of the taper inside (17.6 m gained for 24.1 m inside,
        // the taper also 5 m longer once the stretch's own room no longer cut it short).
        private const float GiveShare = 0.7f;
        private const float ShiftMargin = 5f;      // m, more than that
        private const float MinNextLength = 30f;   // m: the segment beyond is not made shorter than this

        private readonly List<Overflow> m_Overflows = new List<Overflow>();
        private readonly List<Entity> m_MergeDefinitions = new List<Entity>();
        private readonly List<MergeWatch> m_MergeWatch = new List<MergeWatch>();
        private int m_MergeReportFrame = -1;

        /// <summary>At the click: the preview junctions whose taper outside did not fit (the part that ran inside).</summary>
        private void NoteOverflows()
        {
            m_Overflows.Clear();
            m_MergeWatch.Clear();
            var tapers = new List<RoadTaperSystem.PreviewTaper>();
            m_TaperSystem.CollectPreviewTapers(tapers);
            foreach (RoadTaperSystem.PreviewTaper taper in tapers)
            {
                if (taper.Inside > 1f && EntityManager.HasComponent<Node>(taper.Node))
                {
                    float outside = taper.Length - taper.Inside;
                    m_Overflows.Add(new Overflow
                    {
                        Position = EntityManager.GetComponentData<Node>(taper.Node).m_Position,
                        Inside = taper.Inside,
                        Short = math.max(taper.Inside, taper.Asked - outside),
                    });
                }
            }
            if (m_Overflows.Count > 0)
            {
                var text = new System.Text.StringBuilder();
                foreach (Overflow overflow in m_Overflows)
                {
                    text.Append($" {overflow.Inside:F1} m (short of {overflow.Short:F1} m outside) at ({overflow.Position.x:F0}, {overflow.Position.z:F0})");
                }
                Mod.Detail($"Partial replace: the preview's taper outside did not fit at {m_Overflows.Count} junction(s):{text}; the node beyond is joined in step 2 where the game can.");
            }
        }

        private void DestroyMergeDefinitions()
        {
            foreach (Entity old in m_MergeDefinitions)
            {
                if (old != Entity.Null && EntityManager.Exists(old))
                {
                    EntityManager.DestroyEntity(old);
                }
            }
            m_MergeDefinitions.Clear();
        }

        /// <summary>
        /// Step 2: for each end of the stretch (the nodes of <paramref name="replaced"/> only one of them reaches) where the
        /// preview's taper did not fit outside, the replacement of the segment outside by its own type (see the class).
        /// </summary>
        private void DefineOutsideMerges(List<Entity> replaced, Entity newPrefab)
        {
            m_MergeWatch.Clear();
            if (m_Overflows.Count == 0)
            {
                return;
            }
            var replacedSet = new HashSet<Entity>(replaced);
            var reach = new Dictionary<Entity, int>();
            foreach (Entity edge in replaced)
            {
                if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<Edge>(edge))
                {
                    continue;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(edge);
                reach.TryGetValue(ends.m_Start, out int a);
                reach[ends.m_Start] = a + 1;
                reach.TryGetValue(ends.m_End, out int b);
                reach[ends.m_End] = b + 1;
            }
            var outsides = new HashSet<Entity>();
            foreach (KeyValuePair<Entity, int> pair in reach)
            {
                Entity junction = pair.Key;
                if (pair.Value != 1 || !EntityManager.Exists(junction) || !EntityManager.HasComponent<Node>(junction))
                {
                    continue;
                }
                float3 at = EntityManager.GetComponentData<Node>(junction).m_Position;
                float inside = 0f;
                float lacking = 0f;
                float nearest = OverflowMatch;
                foreach (Overflow overflow in m_Overflows)
                {
                    float distance = math.distance(overflow.Position.xz, at.xz);
                    if (distance < nearest)
                    {
                        nearest = distance;
                        inside = overflow.Inside;
                        lacking = overflow.Short;
                    }
                }
                if (inside <= 0f)
                {
                    continue;
                }
                string why = OutsideJoinable(junction, replacedSet, reach, newPrefab, out MergeWatch watch);
                if (why != null)
                {
                    Mod.Log.Info($"Partial replace: junction {junction.Index}:{junction.Version}, {inside:F1} m of its taper had no room outside; the node beyond is not joined ({why}).");
                    continue;
                }
                if (!outsides.Add(watch.Outside))
                {
                    continue;
                }
                watch.Inside = inside;
                watch.Short = lacking;
                float longest = LongestSegment(watch.Outside, watch.Next, out bool raised);
                if (watch.OutsideLength + watch.NextLength <= longest)
                {
                    Entity definition = DefineSameType(watch.Outside);
                    if (definition == Entity.Null)
                    {
                        continue;
                    }
                    m_MergeDefinitions.Add(definition);
                    m_MergeWatch.Add(watch);
                    Mod.Detail($"Partial replace: junction {junction.Index}:{junction.Version}, {inside:F1} m of its taper had no room outside: segment {watch.Outside.Index}:{watch.Outside.Version} ({watch.OutsideLength:F1} m) given its own type again, for the game to join it with segment {watch.Next.Index}:{watch.Next.Version} ({watch.NextLength:F1} m) at node {watch.Far.Index}:{watch.Far.Version}.");
                    continue;
                }
                // 1.18.1: too long as one (2026-12-17: 106 m + 106 m and 102 m + 100 m, over the 200 m a road segment may
                // have; the game neither joins those nor moves the node, as each is at least half of that). The node is
                // moved on instead, by what the taper lacks.
                string whyNot = raised ? "elevated or underground: the node is not moved (pillars)" : DefineFarNodeMove(ref watch, longest);
                if (whyNot != null)
                {
                    Mod.Log.Info($"Partial replace: junction {junction.Index}:{junction.Version}, {inside:F1} m of its taper had no room outside; the two segments beyond ({watch.OutsideLength:F1} m + {watch.NextLength:F1} m) are too long to join, and node {watch.Far.Index}:{watch.Far.Version} is not moved ({whyNot}).");
                    continue;
                }
                m_MergeWatch.Add(watch);
                Mod.Detail($"Partial replace: junction {junction.Index}:{junction.Version}, {inside:F1} m of its taper had no room outside: node {watch.Far.Index}:{watch.Far.Version} moved on {watch.Shift:F1} m (segment {watch.Outside.Index}:{watch.Outside.Version} {watch.OutsideLength:F1} m -> {watch.OutsideLength + watch.Shift:F1} m, segment {watch.Next.Index}:{watch.Next.Version} {watch.NextLength:F1} m -> {watch.NextLength - watch.Shift:F1} m).");
            }
        }

        /// <summary>The longest segment the game makes of the type (NetGeometryData; elevated: m_ElevatedLength), and whether either segment is raised or lowered.</summary>
        private float LongestSegment(Entity outside, Entity next, out bool raised)
        {
            raised = EntityManager.HasComponent<Elevation>(outside) || EntityManager.HasComponent<Elevation>(next);
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(outside).m_Prefab;
            if (!EntityManager.HasComponent<NetGeometryData>(prefab))
            {
                return 0f;
            }
            NetGeometryData geometry = EntityManager.GetComponentData<NetGeometryData>(prefab);
            float longest = raised ? geometry.m_ElevatedLength : geometry.m_EdgeLengthRange.max;
            return longest > 0f ? longest : float.MaxValue;
        }

        /// <summary>
        /// 1.18.1: the far node moved on along the road, by what the taper lacks: the segment outside and the one beyond are
        /// both given their own type again, on courses that meet where the node goes (the game puts a node there, as it put
        /// the nodes inside a stretch where the courses ended: 1.17.4), and the node itself gets a keep definition there,
        /// so that NodeReductionSystem does not move it back to halve the difference (it would, with one of them under
        /// half the longest). The segment outside runs on to there as one curve, as the game joins two segments (within
        /// 0.1 m of both). Null when done, otherwise why not.
        /// </summary>
        private string DefineFarNodeMove(ref MergeWatch watch, float longest)
        {
            float shift = watch.Short / GiveShare + ShiftMargin;
            float room = math.min(watch.NextLength - MinNextLength, longest - watch.OutsideLength);
            if (room < 3f)
            {
                return $"no room: the segment beyond is {watch.NextLength:F1} m, the segment outside may grow to {longest:F0} m";
            }
            shift = math.min(shift, room);

            Edge nextEnds = EntityManager.GetComponentData<Edge>(watch.Next);
            Entity beyond = nextEnds.m_Start == watch.Far ? nextEnds.m_End : nextEnds.m_Start;
            if (TwoEnds(beyond, out Entity e1, out Entity e2) && EntityManager.GetComponentData<PrefabRef>(e1).m_Prefab != EntityManager.GetComponentData<PrefabRef>(e2).m_Prefab)
            {
                return "the segment beyond leads to a junction of two road types, whose taper may need it";
            }

            // Along the road: into the far node on the segment outside, on from it on the segment beyond.
            Edge ends = EntityManager.GetComponentData<Edge>(watch.Outside);
            Bezier4x3 into = EntityManager.GetComponentData<Curve>(watch.Outside).m_Bezier;
            if (ends.m_Start == watch.Far)
            {
                into = MathUtils.Invert(into);
            }
            Bezier4x3 onward = EntityManager.GetComponentData<Curve>(watch.Next).m_Bezier;
            if (nextEnds.m_End == watch.Far)
            {
                onward = MathUtils.Invert(onward);
            }
            var t = new Bounds1(0f, 1f);
            MathUtils.ClampLength(onward.xz, ref t, shift);
            MathUtils.Divide(onward, out Bezier4x3 taken, out Bezier4x3 rest, t.max);
            if (!JoinCurves(into, taken, out Bezier4x3 joined))
            {
                return "the road is not straight enough there to run one segment on";
            }
            joined.b.y = into.b.y;   // the slope at the junction kept (NodeReductionSystem.FixStartSlope)

            Bezier4x3 outsideCurve = ends.m_Start == watch.Junction ? joined : MathUtils.Invert(joined);
            Bezier4x3 nextCurve = nextEnds.m_Start == watch.Far ? rest : MathUtils.Invert(rest);
            float3 at = rest.a;
            Entity definition = DefineSameType(watch.Outside, outsideCurve);
            Entity definition2 = DefineSameType(watch.Next, nextCurve);
            Entity keep = DefineJunctionKeep(watch.Far, at);
            foreach (Entity entity in new[] { definition, definition2, keep })
            {
                if (entity != Entity.Null)
                {
                    m_MergeDefinitions.Add(entity);
                }
            }
            if (definition == Entity.Null || definition2 == Entity.Null || keep == Entity.Null)
            {
                return "its definitions could not be made";
            }
            watch.Shift = shift;
            watch.FarBefore = EntityManager.GetComponentData<Node>(watch.Far).m_Position;
            return null;
        }

        /// <summary>Two curves as one, as NodeReductionSystem.TryJoinCurve joins them on the ground: false when that strays 0.1 m or more from either.</summary>
        private static bool JoinCurves(Bezier4x3 curve1, Bezier4x3 curve2, out Bezier4x3 curve)
        {
            curve = MathUtils.Join(curve1, curve2);
            float4 off;
            off.x = MathUtils.Distance(curve.xz, MathUtils.Position(curve1, 0.5f).xz, out _);
            off.y = MathUtils.Distance(curve.xz, curve1.d.xz, out _);
            off.z = MathUtils.Distance(curve.xz, curve2.a.xz, out _);
            off.w = MathUtils.Distance(curve.xz, MathUtils.Position(curve2, 0.5f).xz, out _);
            float h1 = HeightOffset(curve1, curve2, MathUtils.Position(curve, 1f / 3f));
            float h2 = HeightOffset(curve1, curve2, MathUtils.Position(curve, 2f / 3f));
            curve.b.y += h1 * 3f - h2 * 1.5f;
            curve.c.y += h2 * 3f - h1 * 1.5f;
            return math.all(off < 0.1f);
        }

        private static float HeightOffset(Bezier4x3 curve1, Bezier4x3 curve2, float3 position)
        {
            float d1 = MathUtils.Distance(curve1.xz, position.xz, out float t1);
            float d2 = MathUtils.Distance(curve2.xz, position.xz, out float t2);
            return d1 < d2 ? MathUtils.Position(curve1, t1).y - position.y : MathUtils.Position(curve2, t2).y - position.y;
        }

        /// <summary>Why the node beyond the segment outside <paramref name="junction"/> cannot be joined away (null: it can, as far as is seen here).</summary>
        private string OutsideJoinable(Entity junction, HashSet<Entity> replaced, Dictionary<Entity, int> stretchNodes, Entity newPrefab, out MergeWatch watch)
        {
            watch = new MergeWatch { Junction = junction };
            if (!TwoEnds(junction, out Entity a, out Entity b))
            {
                return "the junction joins more than two segments";
            }
            bool aIn = replaced.Contains(a);
            bool bIn = replaced.Contains(b);
            if (aIn == bIn)
            {
                return "no segment outside the stretch there";
            }
            Entity outside = aIn ? b : a;
            Entity type = EntityManager.GetComponentData<PrefabRef>(outside).m_Prefab;
            if (type == newPrefab)
            {
                return "the segment outside already has the new type";
            }
            if (EntityManager.HasComponent<Owner>(outside) || EntityManager.HasComponent<Fixed>(outside))
            {
                return "the segment outside belongs to something (owner or fixed)";
            }
            Edge ends = EntityManager.GetComponentData<Edge>(outside);
            Entity far = ends.m_Start == junction ? ends.m_End : ends.m_Start;
            if (far == junction || stretchNodes.ContainsKey(far))
            {
                return "the segment outside runs back to the stretch";
            }
            if (!TwoEnds(far, out Entity c, out Entity d))
            {
                return "its far node is a crossing, a branch or a dead end";
            }
            Entity next = c == outside ? d : c;
            if (replaced.Contains(next) || next == outside)
            {
                return "the segment beyond is part of the stretch";
            }
            if (EntityManager.GetComponentData<PrefabRef>(next).m_Prefab != type)
            {
                return "the segment beyond is of another type";
            }
            if (EntityManager.HasComponent<Owner>(far) || EntityManager.HasComponent<Owner>(next) || EntityManager.HasComponent<Fixed>(next))
            {
                return "the node or the segment beyond belongs to something (owner or fixed)";
            }
            Edge nextEnds = EntityManager.GetComponentData<Edge>(next);
            Entity beyond = nextEnds.m_Start == far ? nextEnds.m_End : nextEnds.m_Start;
            if (beyond == junction)
            {
                return "the segment beyond runs back to the junction";
            }
            Upgraded upgraded = EntityManager.HasComponent<Upgraded>(outside) ? EntityManager.GetComponentData<Upgraded>(outside) : default;
            Upgraded upgraded2 = EntityManager.HasComponent<Upgraded>(next) ? EntityManager.GetComponentData<Upgraded>(next) : default;
            if (ends.m_Start == far)
            {
                upgraded.m_Flags = NetCompositionHelpers.InvertCompositionFlags(upgraded.m_Flags);   // both read the way the road runs on through the far node, as CanMove reads them
            }
            if (nextEnds.m_End == far)
            {
                upgraded2.m_Flags = NetCompositionHelpers.InvertCompositionFlags(upgraded2.m_Flags);
            }
            if (upgraded.m_Flags != upgraded2.m_Flags)
            {
                return "the two segments have different upgrades";
            }
            // Arriving at the far node along the segment outside, leaving it along the segment beyond.
            Bezier4x3 into = EntityManager.GetComponentData<Curve>(outside).m_Bezier;
            if (ends.m_Start == far)
            {
                into = MathUtils.Invert(into);
            }
            Bezier4x3 onward = EntityManager.GetComponentData<Curve>(next).m_Bezier;
            if (nextEnds.m_End == far)
            {
                onward = MathUtils.Invert(onward);
            }
            float turn = math.dot(math.normalizesafe(MathUtils.EndTangent(into).xz), math.normalizesafe(MathUtils.StartTangent(onward).xz));
            if (turn < JoinDirection)
            {
                return $"the road bends {math.degrees(math.acos(math.clamp(turn, -1f, 1f))):F1} degrees at that node (the game joins only segments running on)";
            }
            watch.Outside = outside;
            watch.OutsideType = type;
            watch.Far = far;
            watch.Next = next;
            watch.OutsideLength = EntityManager.GetComponentData<Curve>(outside).m_Length;
            watch.NextLength = EntityManager.GetComponentData<Curve>(next).m_Length;
            return null;
        }

        /// <summary>A real node with just two segments, both ending there (nothing else connected to it).</summary>
        private bool TwoEnds(Entity node, out Entity a, out Entity b)
        {
            a = Entity.Null;
            b = Entity.Null;
            if (!EntityManager.Exists(node) || EntityManager.HasComponent<Temp>(node) || EntityManager.HasComponent<Deleted>(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return false;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            if (connected.Length != 2)
            {
                return false;
            }
            for (int i = 0; i < 2; i++)
            {
                Entity edge = connected[i].m_Edge;
                if (!EntityManager.HasComponent<Edge>(edge) || EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge))
                {
                    return false;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(edge);
                if (ends.m_Start != node && ends.m_End != node)
                {
                    return false;   // a segment passing by with the node on it
                }
            }
            a = connected[0].m_Edge;
            b = connected[1].m_Edge;
            return a != b;
        }

        /// <summary>The game's whole-segment replacement of <paramref name="edge"/> by its own type, as NetToolSystem.CreateReplacement makes one for a single click.</summary>
        private Entity DefineSameType(Entity edge)
        {
            return DefineSameType(edge, null);
        }

        /// <summary>As above, on <paramref name="curve"/> (running the segment's way, from its start node to its end node) in place of its own curve (1.18.1).</summary>
        private Entity DefineSameType(Entity edge, Bezier4x3? curve)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasComponent<PrefabRef>(edge))
            {
                return Entity.Null;
            }
            var definition = new CreationDefinition
            {
                m_Original = edge,
                m_Prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab,
            };
            definition.m_Flags |= CreationFlags.Align | CreationFlags.SubElevation;
            NetCourse course = WholeCourse(edge, default, false);
            if (curve.HasValue)
            {
                Bezier4x3 bezier = curve.Value;
                course.m_Curve = bezier;
                course.m_Length = MathUtils.Length(bezier);
                course.m_StartPosition.m_Position = bezier.a;
                course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(bezier));
                course.m_EndPosition.m_Position = bezier.d;
                course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(bezier));
            }
            course.m_StartPosition.m_Flags |= CoursePosFlags.IsFirst;
            course.m_EndPosition.m_Flags |= CoursePosFlags.IsLast;
            Entity entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, definition);
            EntityManager.AddComponentData(entity, course);
            EntityManager.AddComponent<Updated>(entity);
            return entity;
        }

        /// <summary>Step 2 applied: what the game did with the nodes beyond, a couple of frames on.</summary>
        private void ArmMergeReport()
        {
            m_MergeReportFrame = m_MergeWatch.Count > 0 ? UnityEngine.Time.frameCount + 2 : -1;
        }

        private void ReportOutsideMerges()
        {
            if (m_MergeReportFrame < 0 || UnityEngine.Time.frameCount < m_MergeReportFrame)
            {
                return;
            }
            m_MergeReportFrame = -1;
            foreach (MergeWatch watch in m_MergeWatch)
            {
                // 1.18.3: found from the junction, as the game builds the segments it joins or moves anew (2026-12-17: the
                // ones watched were gone).
                string head = $"Partial replace: junction {watch.Junction.Index}:{watch.Junction.Version} ({watch.Inside:F1} m of its taper inside, {watch.Short:F1} m short outside)";
                Entity outside = Entity.Null;
                if (Alive(watch.Junction) && EntityManager.HasBuffer<ConnectedEdge>(watch.Junction))
                {
                    DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(watch.Junction, true);
                    for (int i = 0; i < connected.Length; i++)
                    {
                        Entity edge = connected[i].m_Edge;
                        if (Alive(edge) && EntityManager.HasComponent<PrefabRef>(edge) && EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab == watch.OutsideType)
                        {
                            outside = edge;
                            break;
                        }
                    }
                }
                if (outside == Entity.Null || !EntityManager.HasComponent<Edge>(outside))
                {
                    Mod.Log.Info($"{head}: the segment outside was not found afterwards.");
                    continue;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(outside);
                Entity far = ends.m_Start == watch.Junction ? ends.m_End : ends.m_Start;
                float length = EntityManager.GetComponentData<Curve>(outside).m_Length;
                string beyond = string.Empty;
                if (TwoEnds(far, out Entity a, out Entity b))
                {
                    Entity next = a == outside ? b : a;
                    beyond = $", the segment beyond {EntityManager.GetComponentData<Curve>(next).m_Length:F1} m";
                }
                if (watch.Shift > 0f)
                {
                    string moved = far == watch.Far ? $"{math.distance(EntityManager.GetComponentData<Node>(far).m_Position.xz, watch.FarBefore.xz):F1} m" : "(another node now)";
                    Mod.Log.Info($"{head}: node {watch.Far.Index}:{watch.Far.Version} moved on {moved} (planned {watch.Shift:F1} m); the segment outside is now {length:F1} m (was {watch.OutsideLength:F1} m){beyond} (was {watch.NextLength:F1} m).");
                }
                else if (far != watch.Far)
                {
                    Mod.Log.Info($"{head}: node {watch.Far.Index}:{watch.Far.Version} joined away; the segment outside is now {length:F1} m (was {watch.OutsideLength:F1} m + {watch.NextLength:F1} m).");
                }
                else if (length > watch.OutsideLength + 1f)
                {
                    Mod.Log.Info($"{head}: node {watch.Far.Index}:{watch.Far.Version} moved on by the game (the two would be too long as one); the segment outside is now {length:F1} m (was {watch.OutsideLength:F1} m){beyond}.");
                }
                else
                {
                    Mod.Log.Info($"{head}: the game did not join node {watch.Far.Index}:{watch.Far.Version} (elevation, curve shape or length); the segment outside stays {length:F1} m.");
                }
            }
            m_MergeWatch.Clear();
        }

        private bool Alive(Entity entity)
        {
            return entity != Entity.Null && EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity);
        }
    }
}
