using System.Collections.Generic;

using Colossal.Mathematics;

using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;

using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Partial replace by a drag over several segments (1.13.23, at the user's request, on ground and elevated roads
    /// alike). The road tool's replacement is then one definition per segment along the drag's path, each a whole
    /// segment from node to node (NetToolSystem.CreateReplacement, the courses running along the path). The stretch
    /// starts where the drag started, on the first segment A, and ends where it is now, on the last segment B; the
    /// segments between are replaced whole.
    ///
    /// Preview: the definitions of A and B become node placements at the drag's ends (as for one segment), those
    /// between stay the game's replacements, and the pieces of A and B next to the rest of the path are given the
    /// new road type (start of Modification2B), so the preview shows the result.
    ///
    /// Click: the preview is cleared, and the game's own two steps are applied one after the other:
    /// 1. the node placements, unchanged (nothing deleted, nothing charged);
    /// 2. the game's replacement of the whole stretch, the new pieces and the segments between, node to node
    ///    (as a drag over those segments would make it), applied once its preview is built without errors.
    ///
    /// An end near a node area goes to the node: to the far one, the whole segment is replaced; to the one it shares
    /// with the rest of the path, it is left out. All the new road runs one way: as the segment where the drag
    /// started does, or the other way with the mirror button (the game itself, for a drag, runs it along the drag).
    /// </summary>
    public partial class PartialReplaceSystem
    {
        private enum EndKind
        {
            Skip,    // left out: the stretch starts (ends) at the node it shares with the rest of the path
            Whole,   // replaced whole: the stretch starts (ends) at its far node
            Split,   // a node is placed on it, and the piece next to the rest of the path is replaced
        }

        /// <summary>The first or last segment of the path, and what is done with it.</summary>
        private struct PathEnd
        {
            public EndKind Kind;
            public Entity Segment;
            public Entity Inner;            // its node shared with the rest of the path
            public Entity Outer;            // its node at the path's end
            public Entity OldPrefab;
            public Entity OldComposition;
            public float3 Split;            // where the node goes
            public NetCourse NodeCourse;
            public CreationDefinition NodeDefinition;
            public bool Swappable;
            public bool Swapped;
            public Entity SwappedPiece;
            public Entity ExpectedPiece;    // step 1's preview piece: the same entity becomes the new piece
        }

        private struct PathBand
        {
            public Bezier4x3 Curve;   // along the path
            public float Width;
        }

        /// <summary>A segment replaced in step 2, and whether it runs along the path.</summary>
        private struct ChainItem
        {
            public Entity Edge;
            public bool AlongPath;
        }

        private sealed class PathPlan
        {
            public PathEnd A;
            public PathEnd B;
            public readonly List<Entity> Nodes = new List<Entity>();     // the path's nodes in order: A.Outer, A.Inner, ..., B.Inner, B.Outer
            public readonly List<Entity> Middles = new List<Entity>();   // the segments between A and B, in order
            public Entity NewPrefab;
            public CreationDefinition Replacement;   // the tool's replacement of a segment (m_Original and Invert set per segment)
            public NetCourse CourseTemplate;
            public bool HasColor;
            public ColorVariationDefinition Color;
            public bool Forward;                     // the new road runs along the path, from A to B
            public SideMove Move;                    // the cursor's side, along the path (1.15.2)
            public readonly List<PathBand> Bands = new List<PathBand>();

            public bool Splits => A.Kind == EndKind.Split || B.Kind == EndKind.Split;
        }

        private PathPlan m_ShownPath;
        private int m_ShownPathFrame = -1;
        private PathPlan m_PendingPath;
        private readonly List<Entity> m_PathDefinitions = new List<Entity>();
        private readonly List<ChainItem> m_PathChain = new List<ChainItem>();

        // ---------------------------------------------------------------- preview (PostTool)

        private void RewritePath(int segments)
        {
            if (!DragMode)
            {
                Report(Entity.Null, $"left to the game ({segments} segments: a stretch over several segments is chosen by dragging)");
                return;
            }
            if (s_SetApplyMode == null)
            {
                Report(Entity.Null, $"left to the game ({segments} segments: the road tool's apply state was not found)");
                return;
            }

            var definitions = new List<Entity>();
            using (NativeArray<Entity> all = m_NewCourses.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity definition in all)
                {
                    CreationDefinition data = EntityManager.GetComponentData<CreationDefinition>(definition);
                    if (data.m_Original != Entity.Null && EntityManager.HasComponent<Edge>(data.m_Original))
                    {
                        definitions.Add(definition);
                    }
                }
            }
            int count = definitions.Count;

            // The game's replacements of roads by one road type, none of them owned or fixed. (A segment already of
            // that type gets the game's upgrade instead, without flags when nothing changes: it is left as it is.)
            const CreationFlags notAReplacement = CreationFlags.Delete | CreationFlags.Upgrade | CreationFlags.Permanent | CreationFlags.Relocate | CreationFlags.Parent;
            Entity newPrefab = Entity.Null;
            int template = -1;
            var courses = new NetCourse[count];
            var edges = new Entity[count];
            for (int i = 0; i < count; i++)
            {
                Entity definition = definitions[i];
                CreationDefinition data = EntityManager.GetComponentData<CreationDefinition>(definition);
                Entity edge = data.m_Original;
                edges[i] = edge;
                courses[i] = EntityManager.GetComponentData<NetCourse>(definition);
                if ((data.m_Flags & notAReplacement) != 0 || data.m_Prefab == Entity.Null || EntityManager.HasComponent<OwnerDefinition>(definition) || !EntityManager.HasComponent<RoadData>(data.m_Prefab))
                {
                    Report(edge, $"left to the game ({segments} segments, one not a road replacement: flags {data.m_Flags})");
                    return;
                }
                if (newPrefab != Entity.Null && data.m_Prefab != newPrefab)
                {
                    Report(edge, $"left to the game ({segments} segments, not all of them replaced by one road type)");
                    return;
                }
                newPrefab = data.m_Prefab;
                if (EntityManager.HasComponent<Owner>(edge) || EntityManager.HasComponent<Fixed>(edge) || !EntityManager.HasComponent<Road>(edge)
                    || !EntityManager.HasComponent<Curve>(edge) || !EntityManager.HasComponent<EdgeGeometry>(edge))
                {
                    Report(edge, $"left to the game ({segments} segments, one owned, fixed, not a road or without geometry)");
                    return;
                }
                Entity oldPrefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
                if (!EntityManager.HasComponent<NetData>(oldPrefab) || !EntityManager.HasComponent<NetGeometryData>(oldPrefab))
                {
                    Report(edge, $"left to the game ({segments} segments, one without road data)");
                    return;
                }
                if (template < 0 && oldPrefab != newPrefab)
                {
                    template = i;
                }
            }
            if (template < 0)
            {
                Report(edges[0], $"left to the game ({segments} segments, all of the road type already)");
                return;
            }

            // One road from node to node: each course runs between its segment's nodes, each starting where the one
            // before ends.
            var byStart = new Dictionary<Entity, int>();
            var endNodes = new HashSet<Entity>();
            for (int i = 0; i < count; i++)
            {
                Edge ends = EntityManager.GetComponentData<Edge>(edges[i]);
                Entity s = courses[i].m_StartPosition.m_Entity;
                Entity e = courses[i].m_EndPosition.m_Entity;
                bool onEdge = (s == ends.m_Start && e == ends.m_End) || (s == ends.m_End && e == ends.m_Start);
                if (!onEdge || byStart.ContainsKey(s))
                {
                    Report(edges[i], $"left to the game ({segments} segments, not one road from node to node)");
                    return;
                }
                byStart[s] = i;
                endNodes.Add(e);
            }
            int first = -1;
            for (int i = 0; i < count; i++)
            {
                if (!endNodes.Contains(courses[i].m_StartPosition.m_Entity))
                {
                    if (first >= 0)
                    {
                        first = -2;
                        break;
                    }
                    first = i;
                }
            }
            var order = new List<int>();
            for (int at = first; at >= 0 && order.Count <= count;)
            {
                order.Add(at);
                at = byStart.TryGetValue(courses[at].m_EndPosition.m_Entity, out int next) ? next : -1;
            }
            if (order.Count != count)
            {
                Report(edges[0], $"left to the game ({segments} segments, not one road from node to node)");
                return;
            }
            var nodes = new List<Entity> { courses[order[0]].m_StartPosition.m_Entity };
            foreach (int i in order)
            {
                nodes.Add(courses[i].m_EndPosition.m_Entity);
            }

            // Control point 0 is where the drag started, the last one where it is now.
            NativeList<ControlPoint> points = m_NetTool.GetControlPoints(out JobHandle dependencies);
            dependencies.Complete();
            if (points.Length < 2)
            {
                Report(edges[0], $"left to the game ({segments} segments, no drag)");
                return;
            }
            float3 dragStart = points[0].m_HitPosition;
            float3 dragEnd = points[points.Length - 1].m_HitPosition;
            if (DistanceTo(edges[order[0]], dragStart) > DistanceTo(edges[order[count - 1]], dragStart) + 0.5f)
            {
                order.Reverse();   // (the tool's path runs from where the drag started: not expected)
                nodes.Reverse();
            }
            var chain = new Entity[count];
            var chainDefinitions = new Entity[count];
            for (int k = 0; k < count; k++)
            {
                chain[k] = edges[order[k]];
                chainDefinitions[k] = definitions[order[k]];
            }

            // The new road runs one way all along: as the segment where the drag started does, or the other way
            // with the mirror button. (The game runs it along the drag; for a road that cannot be mirrored it still does.)
            bool firstAlong = EntityManager.GetComponentData<Edge>(chain[0]).m_Start == nodes[0];
            bool forward = !m_NetTool.allowMirror || firstAlong != m_NetTool.actualMirrorPlacement;

            CreationDefinition templateDefinition = EntityManager.GetComponentData<CreationDefinition>(definitions[template]);
            var plan = new PathPlan
            {
                NewPrefab = newPrefab,
                Replacement = templateDefinition,
                CourseTemplate = courses[template],
                HasColor = EntityManager.HasComponent<ColorVariationDefinition>(definitions[template]),
                Forward = forward,
                // As the game measures it: the cursor across the last segment of the path, the way of the path.
                Move = MeasureSide(chain[count - 1], dragEnd, EntityManager.GetComponentData<Edge>(chain[count - 1]).m_Start != nodes[count - 1]),
            };
            plan.Replacement.m_Original = Entity.Null;
            plan.Replacement.m_Flags &= ~CreationFlags.Invert;
            if (plan.HasColor)
            {
                plan.Color = EntityManager.GetComponentData<ColorVariationDefinition>(definitions[template]);
            }
            plan.Nodes.AddRange(nodes);
            plan.A = AnalyzeEnd(chain[0], nodes[1], nodes[0], dragStart, newPrefab, templateDefinition, true, out PathBand bandA, out string howA);
            plan.B = AnalyzeEnd(chain[count - 1], nodes[count - 1], nodes[count], dragEnd, newPrefab, templateDefinition, false, out PathBand bandB, out string howB);
            int replacedBetween = 0;
            for (int k = 1; k < count - 1; k++)
            {
                plan.Middles.Add(chain[k]);
                if (EntityManager.GetComponentData<PrefabRef>(chain[k]).m_Prefab != newPrefab)
                {
                    replacedBetween++;
                }
            }
            if (plan.A.Kind == EndKind.Skip && plan.B.Kind == EndKind.Skip && replacedBetween == 0)
            {
                Report(chain[0], $"left to the game ({segments} segments: the drag only crosses a node)");
                return;
            }

            if (plan.A.Kind != EndKind.Skip)
            {
                plan.Bands.Add(bandA);
            }
            for (int k = 1; k < count - 1; k++)
            {
                Edge ends = EntityManager.GetComponentData<Edge>(chain[k]);
                Curve curve = EntityManager.GetComponentData<Curve>(chain[k]);
                plan.Bands.Add(new PathBand
                {
                    Curve = ends.m_Start == nodes[k] ? curve.m_Bezier : MathUtils.Invert(curve.m_Bezier),
                    Width = BandWidth(chain[k], newPrefab),
                });
            }
            if (plan.B.Kind != EndKind.Skip)
            {
                plan.Bands.Add(bandB);
            }

            // The preview: node placements on A and B, the game's replacements between (all one way).
            var whole = new List<Entity>();          // definitions left as whole replacements, in path order
            var replaced = new HashSet<Entity>();    // ...and their segments
            RewriteEnd(plan.A, chainDefinitions[0], firstAlong, plan, whole, replaced);
            for (int k = 1; k < count - 1; k++)
            {
                if (EntityManager.GetComponentData<PrefabRef>(chain[k]).m_Prefab == newPrefab)
                {
                    continue;   // already the type: the game's (empty) upgrade
                }
                SetWhole(chainDefinitions[k], chain[k], EntityManager.GetComponentData<Edge>(chain[k]).m_Start == nodes[k], plan);
                whole.Add(chainDefinitions[k]);
                replaced.Add(chain[k]);
            }
            RewriteEnd(plan.B, chainDefinitions[count - 1], EntityManager.GetComponentData<Edge>(chain[count - 1]).m_Start == nodes[count - 1], plan, whole, replaced);
            MarkFirstLast(whole, forward);

            // A junction left joining a piece to an unchanged segment of its own type would be merged away (see
            // IsReducible), as for one segment.
            var kept = new HashSet<Entity>();
            bool keeping = KeepIfReducible(plan.A, replaced, kept) | KeepIfReducible(plan.B, replaced, kept);
            // The nodes inside the stretch are kept too (1.17.3). The game would join the new segments there
            // (NodeReductionSystem), and since each is moved to the cursor's side on its own (1.15.2) the joined segment
            // no longer met the ends of the stretch: the road pinched at the end node (2026-12-16). Until then (1.13.27)
            // the preview showed them joined as well.
            for (int k = 1; k < count; k++)
            {
                bool leftNew = k - 1 == 0 ? plan.A.Kind != EndKind.Skip : true;
                bool rightNew = k == count - 1 ? plan.B.Kind != EndKind.Skip : true;
                if (leftNew && rightNew && kept.Add(nodes[k]))
                {
                    DefineJunctionKeep(nodes[k]);
                }
            }

            m_ShownPath = plan;
            m_ShownPathFrame = UnityEngine.Time.frameCount;
            Report(chain[0], $"dragged over {count} segments: start {howA}, end {howB}, {replacedBetween} replaced between{(forward ? "" : ", running against the path")}{MirrorNote()}{(keeping ? ", keeping a junction" : "")}{((plan.A.Kind == EndKind.Split && !plan.A.Swappable) || (plan.B.Kind == EndKind.Split && !plan.B.Swappable) ? ", outline only" : "")}");
        }

        /// <summary>
        /// The first or last segment of the path: where the drag's end is on it, and what that means (see EndKind).
        /// The same rules as for one segment: no new node within a node area's reach (MinRemainder, NodeType).
        /// </summary>
        private PathEnd AnalyzeEnd(Entity edge, Entity inner, Entity outer, float3 hit, Entity newPrefab, CreationDefinition toolDefinition, bool atStart, out PathBand band, out string how)
        {
            Entity oldPrefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
            var end = new PathEnd
            {
                Kind = EndKind.Whole,
                Segment = edge,
                Inner = inner,
                Outer = outer,
                OldPrefab = oldPrefab,
                OldComposition = EntityManager.HasComponent<Composition>(edge) ? EntityManager.GetComponentData<Composition>(edge).m_Edge : Entity.Null,
            };
            Curve curve = EntityManager.GetComponentData<Curve>(edge);
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            bool innerAtEnd = ends.m_End == inner;
            bool alongCurve = atStart == innerAtEnd;   // the curve runs along the path
            band = new PathBand { Width = BandWidth(edge, newPrefab) };

            float3 startMouth = (geometry.m_Start.m_Left.a + geometry.m_Start.m_Right.a) * 0.5f;
            float3 endMouth = (geometry.m_End.m_Left.d + geometry.m_End.m_Right.d) * 0.5f;
            MathUtils.Distance(curve.m_Bezier.xz, startMouth.xz, out float startT);
            MathUtils.Distance(curve.m_Bezier.xz, endMouth.xz, out float endT);
            Bezier4x3 Along(Bezier4x3 bezier) => alongCurve ? bezier : MathUtils.Invert(bezier);
            // Whole: from the far node area's edge (the stop line) to the shared node, as the stretch on one segment
            // starts at a node area's edge.
            Bezier4x3 wholeBand = Along(innerAtEnd ? MathUtils.Cut(curve.m_Bezier, new Bounds1(math.min(startT, 1f), 1f)) : MathUtils.Cut(curve.m_Bezier, new Bounds1(0f, math.max(endT, 0f))));

            if (oldPrefab == newPrefab)
            {
                end.Kind = EndKind.Skip;
                how = "left out (already the road type)";
                return end;
            }
            if (endT <= startT)
            {
                band.Curve = Along(curve.m_Bezier);
                how = "whole (no room between the node areas)";
                return end;
            }

            float2 edgeElevation = EntityManager.HasComponent<Elevation>(edge) ? EntityManager.GetComponentData<Elevation>(edge).m_Elevation : float2.zero;
            bool elevated = math.any(math.abs(edgeElevation) > 0.5f);
            bool underground = math.all(edgeElevation < -0.5f);
            float halfWidth = EntityManager.GetComponentData<NetGeometryData>(oldPrefab).m_DefaultWidth * 0.5f;
            Entity nodeType = elevated ? Entity.Null : NodeType(oldPrefab, out halfWidth);
            float keep = math.max(MinRemainder, halfWidth + MergeMargin);

            float t = CurveParameter(curve, hit, startT, endT);
            float3 position = MathUtils.Position(curve.m_Bezier, t);
            var startLine = new Line2.Segment(geometry.m_Start.m_Left.a.xz, geometry.m_Start.m_Right.a.xz);
            var endLine = new Line2.Segment(geometry.m_End.m_Left.d.xz, geometry.m_End.m_Right.d.xz);
            float toStart = MathUtils.Length(curve.m_Bezier, new Bounds1(startT, t));
            float toEnd = MathUtils.Length(curve.m_Bezier, new Bounds1(t, endT));
            bool nearStart = toStart < keep || MathUtils.Distance(startLine, position.xz, out _) < keep;
            bool nearEnd = toEnd < keep || MathUtils.Distance(endLine, position.xz, out _) < keep;
            bool nearOuter = innerAtEnd ? nearStart : nearEnd;
            bool nearInner = innerAtEnd ? nearEnd : nearStart;
            float toOuter = innerAtEnd ? toStart : toEnd;
            float toInner = innerAtEnd ? toEnd : toStart;
            if (nearOuter && (!nearInner || toOuter <= toInner))
            {
                band.Curve = wholeBand;
                how = $"whole ({toOuter:F0} m from the far node area)";
                return end;
            }
            if (nearInner)
            {
                end.Kind = EndKind.Skip;
                how = $"left out ({toInner:F0} m from the node it shares)";
                return end;
            }

            end.Kind = EndKind.Split;
            end.Split = position;
            end.NodeCourse = NodeCourse(edge, curve, t, elevated ? ElevationAt(position, underground) : 0f);
            end.NodeDefinition = new CreationDefinition
            {
                m_Prefab = nodeType != Entity.Null ? nodeType : oldPrefab,
                m_RandomSeed = toolDefinition.m_RandomSeed,
                m_Flags = CreationFlags.SubElevation,
            };
            end.Swappable = CanSwap(oldPrefab, newPrefab);   // (1.13.26: also when made of other components, MatchArchetype)
            band.Curve = Along(innerAtEnd ? MathUtils.Cut(curve.m_Bezier, new Bounds1(t, 1f)) : MathUtils.Cut(curve.m_Bezier, new Bounds1(0f, t)));
            how = $"split {toInner:F0} m from the node it shares";
            return end;
        }

        private float BandWidth(Entity edge, Entity newPrefab)
        {
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            float width = math.distance(geometry.m_Start.m_Left.a.xz, geometry.m_Start.m_Right.a.xz);
            if (EntityManager.HasComponent<NetGeometryData>(newPrefab))
            {
                width = math.max(width, EntityManager.GetComponentData<NetGeometryData>(newPrefab).m_DefaultWidth);
            }
            return math.max(width, 2f);
        }

        private float DistanceTo(Entity edge, float3 position)
        {
            return MathUtils.Distance(EntityManager.GetComponentData<Curve>(edge).m_Bezier.xz, position.xz, out _);
        }

        /// <summary>The tool's definition of an end segment, as the plan has it.</summary>
        private void RewriteEnd(PathEnd end, Entity definition, bool alongPath, PathPlan plan, List<Entity> whole, HashSet<Entity> replaced)
        {
            switch (end.Kind)
            {
                case EndKind.Skip:
                    EntityManager.DestroyEntity(definition);
                    break;
                case EndKind.Whole:
                    SetWhole(definition, end.Segment, alongPath, plan);
                    whole.Add(definition);
                    replaced.Add(end.Segment);
                    break;
                default:
                    EntityManager.SetComponentData(definition, end.NodeDefinition);
                    EntityManager.SetComponentData(definition, end.NodeCourse);
                    if (EntityManager.HasComponent<Upgraded>(definition))
                    {
                        EntityManager.RemoveComponent<Upgraded>(definition);
                    }
                    break;
            }
        }

        /// <summary>A whole-segment replacement running the plan's way (the Invert flag marks a course against the segment).</summary>
        private void SetWhole(Entity definition, Entity edge, bool alongPath, PathPlan plan)
        {
            bool against = alongPath != plan.Forward;
            CreationDefinition data = EntityManager.GetComponentData<CreationDefinition>(definition);
            data.m_Flags = against ? data.m_Flags | CreationFlags.Invert : data.m_Flags & ~CreationFlags.Invert;
            EntityManager.SetComponentData(definition, data);
            NetCourse course = WholeCourse(edge, EntityManager.GetComponentData<NetCourse>(definition), against);
            // To the cursor's side (1.15.2). The course runs the plan's way: along the path, or against it.
            float offset = CursorOffset(edge, data.m_Prefab, plan.Move) * (plan.Forward ? 1f : -1f);
            EntityManager.SetComponentData(definition, offset != 0f ? OffsetCourse(course, offset) : course);
        }

        /// <summary>
        /// A course over a whole segment from node to node, the segment's way or against it, as NetToolSystem's
        /// CreateReplacement makes it (on the segment's own curve, without the offset the tool may give it).
        /// </summary>
        private NetCourse WholeCourse(Entity edge, NetCourse template, bool against)
        {
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            Curve curve = EntityManager.GetComponentData<Curve>(edge);
            Bezier4x3 bezier = against ? MathUtils.Invert(curve.m_Bezier) : curve.m_Bezier;
            NetCourse course = template;
            course.m_Curve = bezier;
            course.m_Length = curve.m_Length;
            course.m_FixedIndex = -1;
            course.m_StartPosition.m_Entity = against ? ends.m_End : ends.m_Start;
            course.m_StartPosition.m_Position = bezier.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(bezier));
            course.m_StartPosition.m_CourseDelta = 0f;
            // No elevation, as the game's replacement has none (see DefinePieceReplacement, 1.13.25).
            course.m_StartPosition.m_Elevation = float2.zero;
            course.m_StartPosition.m_Flags &= ~(CoursePosFlags.IsFirst | CoursePosFlags.IsLast);
            course.m_EndPosition.m_Entity = against ? ends.m_Start : ends.m_End;
            course.m_EndPosition.m_Position = bezier.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(bezier));
            course.m_EndPosition.m_CourseDelta = 1f;
            course.m_EndPosition.m_Elevation = float2.zero;
            course.m_EndPosition.m_Flags &= ~(CoursePosFlags.IsFirst | CoursePosFlags.IsLast);
            return course;
        }

        /// <summary>
        /// The cursor's place across the road (1.15.2), as NetToolSystem.AddControlPoints measures it for a replacement:
        /// its distance to the right of the segment under it, the way the stretch runs (the segment's curve, or against
        /// it), with half that segment's width and the snapping on at the time.
        /// </summary>
        private struct SideMove
        {
            public bool Valid;
            public float Across;
            public float HalfWidth;
            public Snap Snap;
        }

        private SideMove MeasureSide(Entity edge, float3 hit, bool againstCurve)
        {
            if (edge == Entity.Null || !EntityManager.HasComponent<Curve>(edge) || !EntityManager.HasComponent<Composition>(edge))
            {
                return default;
            }
            Entity composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
            if (composition == Entity.Null || !EntityManager.HasComponent<NetCompositionData>(composition))
            {
                return default;
            }
            Bezier4x3 curve = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
            MathUtils.Distance(curve.xz, hit.xz, out float t);
            float3 position = MathUtils.Position(curve, t);
            float3 way = MathUtils.Tangent(curve, t);
            way = MathUtils.Normalize(way, way.xz);
            float across = math.dot(hit.xz - position.xz, new float2(way.z, -way.x));   // to the right (x right of z, seen from above)
            return new SideMove
            {
                Valid = true,
                Across = againstCurve ? -across : across,
                HalfWidth = EntityManager.GetComponentData<NetCompositionData>(composition).m_Width * 0.5f,
                Snap = m_TaperSystem.ActualSnap(),
            };
        }

        /// <summary>
        /// 1.15.2 (the user, 2026-12-16: no lane alignment row; a drag is to move the road to the side the cursor is on,
        /// as the game's whole-segment replacement does, rather than keep it centred): the sideways move NetToolSystem
        /// .AddControlPoints gives the replacement of <paramref name="edge"/> by <paramref name="newPrefab"/>, to the
        /// right of the way <paramref name="move"/> was measured along. With snapping on it snaps to the centre or to
        /// either edge kept in line (half the difference of the default widths, when over 1.6 m; zoned roads by whole
        /// cells), with snapping off it follows the cursor. The game moves only the replacement's curve, so the roads
        /// next to it stay as they are and the edges line up through a node of any kind (roads are not StrictNodes).
        /// </summary>
        private float CursorOffset(Entity edge, Entity newPrefab, SideMove move)
        {
            if (!move.Valid || (Mod.Setting != null && !Mod.Setting.Enabled) || newPrefab == Entity.Null || !EntityManager.HasComponent<NetGeometryData>(newPrefab)
                || edge == Entity.Null || !EntityManager.HasComponent<PrefabRef>(edge))
            {
                return 0f;
            }
            NetGeometryData newGeometry = EntityManager.GetComponentData<NetGeometryData>(newPrefab);
            if ((newGeometry.m_Flags & Game.Net.GeometryFlags.StrictNodes) != 0)
            {
                return 0f;
            }
            float offset = move.Across;
            if ((move.Snap & Snap.ExistingGeometry) != 0)
            {
                Entity oldPrefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
                if (!EntityManager.HasComponent<NetGeometryData>(oldPrefab) || move.HalfWidth <= 0f)
                {
                    return 0f;
                }
                float oldWidth = EntityManager.GetComponentData<NetGeometryData>(oldPrefab).m_DefaultWidth;
                float difference = math.abs(oldWidth - newGeometry.m_DefaultWidth);
                Game.Prefabs.RoadFlags oldRoad = default;
                if (EntityManager.HasComponent<Composition>(edge))
                {
                    Entity composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
                    if (composition != Entity.Null && EntityManager.HasComponent<RoadComposition>(composition))
                    {
                        oldRoad = EntityManager.GetComponentData<RoadComposition>(composition).m_Flags;
                    }
                }
                Game.Prefabs.RoadFlags newRoad = EntityManager.HasComponent<RoadData>(newPrefab) ? EntityManager.GetComponentData<RoadData>(newPrefab).m_Flags : default;
                if ((move.Snap & Snap.CellLength) != 0 && (oldRoad & newRoad & Game.Prefabs.RoadFlags.EnableZoning) != 0)
                {
                    int cells = Game.Zones.ZoneUtils.GetCellWidth(oldWidth);
                    int cells2 = Game.Zones.ZoneUtils.GetCellWidth(newGeometry.m_DefaultWidth);
                    float shift = ((cells ^ cells2) & 1) != 0 ? 4f : 0f;
                    difference = math.abs(cells - cells2) * 8f;
                    offset *= (difference * 0.5f + 3.92f) / move.HalfWidth;
                    offset = MathUtils.Snap(offset, 8f, shift);
                    offset = math.clamp(offset, difference * -0.5f, difference * 0.5f);
                }
                else if (difference > 1.6f)
                {
                    offset *= difference * 0.74f / move.HalfWidth;
                    offset = MathUtils.Snap(offset, difference * 0.5f);
                    offset = math.clamp(offset, difference * -0.5f, difference * 0.5f);
                }
                else
                {
                    offset = 0f;
                }
            }
            return math.abs(offset) >= 0.01f ? offset : 0f;
        }

        /// <summary>
        /// A course moved sideways by <paramref name="offset"/> (to the right of its way), exactly as NetToolSystem's
        /// CreateReplacement moves a replacement: each end along the right of the way there (the nodes go with them:
        /// GenerateNodesSystem puts a road's node where the course's position is), the curve fitted again between them
        /// with the same directions at its ends and the same heights in between. (1.15.3 left the ends on the nodes;
        /// that is not what the game does, and it did not help: 2026-12-16.)
        /// </summary>
        private static NetCourse OffsetCourse(NetCourse course, float offset)
        {
            Bezier4x3 fitted = OffsetCurve(course.m_Curve, offset);
            course.m_Curve = fitted;
            course.m_Length = MathUtils.Length(fitted);
            course.m_StartPosition.m_Position = fitted.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(fitted));
            course.m_EndPosition.m_Position = fitted.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(fitted));
            return course;
        }

        /// <summary>A curve moved sideways as NetToolSystem moves a replacement (see OffsetCourse).</summary>
        private static Bezier4x3 OffsetCurve(Bezier4x3 curve, float offset)
        {
            float3 startWay = MathUtils.StartTangent(curve);
            float3 endWay = MathUtils.EndTangent(curve);
            startWay = MathUtils.Normalize(startWay, startWay.xz);
            endWay = MathUtils.Normalize(endWay, endWay.xz);
            float3 start = curve.a;
            float3 end = curve.d;
            start.xz += new float2(startWay.z, -startWay.x) * offset;   // the right of the way (x right of z, seen from above)
            end.xz += new float2(endWay.z, -endWay.x) * offset;
            Bezier4x3 fitted = NetUtils.FitCurve(start, startWay, endWay, end);
            fitted.b.y = curve.b.y;
            fitted.c.y = curve.c.y;
            return fitted;
        }

        /// <summary>
        /// The preview piece given the new road type, moved sideways as the replacement will be (1.15.1, to the cursor's side since 1.15.2): its curve, the
        /// ends beside its nodes, as the game builds a replacement moved sideways (see CursorOffset).
        /// </summary>
        private void OffsetPreviewPiece(Entity piece, float offset)
        {
            if (offset == 0f || !EntityManager.HasComponent<Curve>(piece))
            {
                return;
            }
            Curve curve = EntityManager.GetComponentData<Curve>(piece);
            curve.m_Bezier = OffsetCurve(curve.m_Bezier, offset);
            curve.m_Length = MathUtils.Length(curve.m_Bezier);
            EntityManager.SetComponentData(piece, curve);
        }

        /// <summary>The first course (in the courses' own order) starts the whole, the last ends it, as the tool marks them.</summary>
        private void MarkFirstLast(List<Entity> definitionsAlongPath, bool forward)
        {
            if (definitionsAlongPath.Count == 0)
            {
                return;
            }
            Entity firstDefinition = forward ? definitionsAlongPath[0] : definitionsAlongPath[definitionsAlongPath.Count - 1];
            Entity lastDefinition = forward ? definitionsAlongPath[definitionsAlongPath.Count - 1] : definitionsAlongPath[0];
            NetCourse course = EntityManager.GetComponentData<NetCourse>(firstDefinition);
            course.m_StartPosition.m_Flags |= CoursePosFlags.IsFirst;
            EntityManager.SetComponentData(firstDefinition, course);
            course = EntityManager.GetComponentData<NetCourse>(lastDefinition);
            course.m_EndPosition.m_Flags |= CoursePosFlags.IsLast;
            EntityManager.SetComponentData(lastDefinition, course);
        }

        /// <summary>Keeps the shared node of a split end when its piece would be merged into an unchanged segment there.</summary>
        private bool KeepIfReducible(PathEnd end, HashSet<Entity> replaced, HashSet<Entity> kept)
        {
            if (end.Kind != EndKind.Split)
            {
                return false;
            }
            Entity other = OtherEdge(end.Inner, end.Segment);
            if (other == Entity.Null || replaced.Contains(other) || !IsReducible(end.Inner, end.Segment, end.OldPrefab) || !kept.Add(end.Inner))
            {
                return false;
            }
            return DefineJunctionKeep(end.Inner) != Entity.Null;
        }

        // ---------------------------------------------------------------- preview of the result (Modification2B, Modification5)

        private void ShowPathResult()
        {
            PathPlan plan = m_ShownPath;
            if (plan == null || m_Pending.Valid || m_PendingPath != null || m_ShownPathFrame != UnityEngine.Time.frameCount)
            {
                return;
            }
            SwapEnd(ref plan.A, plan, true);
            SwapEnd(ref plan.B, plan, false);
        }

        private void SwapEnd(ref PathEnd end, PathPlan plan, bool atStart)
        {
            if (end.Kind != EndKind.Split || !end.Swappable || end.Swapped)
            {
                return;
            }
            Entity piece = FindPathPreviewPiece(end);
            if (piece == Entity.Null)
            {
                Report(end.Segment, "outline only (the preview piece was not found)");
                return;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(piece);
            bool alongPath = atStart ? IsCopyOf(ends.m_End, end.Inner) : IsCopyOf(ends.m_Start, end.Inner);
            bool against = alongPath != plan.Forward;
            SwapPreviewPiece(piece, end.OldPrefab, plan.NewPrefab, against, against);
            OffsetPreviewPiece(piece, CursorOffset(end.Segment, plan.NewPrefab, plan.Move) * (plan.Forward ? 1f : -1f));   // 1.15.2
            end.Swapped = true;
            end.SwappedPiece = piece;
        }

        /// <summary>A node placement's preview piece: created, of the segment's type, from the shared node's copy to the new node.</summary>
        private Entity FindPathPreviewPiece(PathEnd end)
        {
            using (NativeArray<Entity> edges = m_TempEdges.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity edge in edges)
                {
                    if (EntityManager.GetComponentData<Temp>(edge).m_Original != Entity.Null || EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != end.OldPrefab)
                    {
                        continue;
                    }
                    Edge ends = EntityManager.GetComponentData<Edge>(edge);
                    Entity other = IsCopyOf(ends.m_Start, end.Inner) ? ends.m_End : IsCopyOf(ends.m_End, end.Inner) ? ends.m_Start : Entity.Null;
                    if (NodeNear(other, end.Split, 1f))
                    {
                        return edge;
                    }
                }
            }
            return Entity.Null;
        }

        private void ShowPathCost()
        {
            PathPlan plan = m_ShownPath;
            if (plan.A.Swapped)
            {
                SetUpgradeCost(plan.A.SwappedPiece, plan.A.OldComposition);
            }
            if (plan.B.Swapped)
            {
                SetUpgradeCost(plan.B.SwappedPiece, plan.B.OldComposition);
            }
        }

        // ---------------------------------------------------------------- the click (ToolUpdate) and the two steps

        private void ClickOnPath(ApplyMode mode)
        {
            PathPlan plan = m_ShownPath;
            if (mode != ApplyMode.Apply || m_ToolSystem.activeTool != m_NetTool)
            {
                return;
            }
            if (!plan.Splits)
            {
                if (BlockClickOnMissing($"segment {plan.A.Segment.Index}:{plan.A.Segment.Version}: click not applied"))
                {
                    return;
                }
                Report(plan.A.Segment, "clicked; the game replaces the segments (no new node needed)", true);
                return;   // the preview is the game's replacement of whole segments: applied as it is
            }
            // The preview shows the result, which is not what the game should build: drop it and place the nodes first.
            if (!SetApplyMode(ApplyMode.Clear))
            {
                return;
            }
            NoteOverflows();   // 1.18.0: read from the preview before it goes
            m_PendingPath = plan;
            m_ShownPath = null;
            m_Shown = default;
            m_Stage = Stage.PlaceNode;
            m_PendingFrames = 0;
            m_PathDefinitions.Clear();
            m_PathChain.Clear();
            m_DefinedFrame = -1;
            m_HoverMark = default;
            m_Leveled = false;
            Report(plan.A.Segment, $"clicked; placing the node{(plan.A.Kind == EndKind.Split && plan.B.Kind == EndKind.Split ? "s" : "")} ({plan.Middles.Count + 2} segments)", true);
        }

        /// <summary>PostTool: defines the step under way whenever the road tool redoes its preview.</summary>
        private void UpdatePendingPath()
        {
            PathPlan plan = m_PendingPath;
            if (++m_PendingFrames > PendingTimeout)
            {
                Cancel(m_Stage == Stage.PlaceNode ? "stopped: the nodes could not be placed" : $"stopped: the stretch did not turn up ({DescribePathSearch(plan)})");
                return;
            }

            // Until both steps are done the road tool's own definitions are left out.
            if (!m_NewDefinitions.IsEmptyIgnoreFilter)
            {
                EntityManager.DestroyEntity(m_NewDefinitions);
            }

            ApplyMode mode = m_NetTool.applyMode;
            if (m_DefinedFrame >= 0 && mode == ApplyMode.None)
            {
                return;   // this step's preview is in place
            }
            if (m_Stage == Stage.Piece)
            {
                if (!FindPathPieces(plan))
                {
                    return;   // not there yet
                }
                if (!m_Leveled)
                {
                    m_Leveled = true;
                    if (plan.A.Kind == EndKind.Split)
                    {
                        LevelNewNode(plan.A.Split);
                    }
                    if (plan.B.Kind == EndKind.Split)
                    {
                        LevelNewNode(plan.B.Split);
                    }
                }
                if (UnityEngine.Time.frameCount < m_Step2From)
                {
                    return;   // what step 1 built settles first (1.15.4)
                }
            }
            if (mode == ApplyMode.None)
            {
                ForceToolUpdate();   // previews can only be swapped when the tool clears or applies the old one
                return;
            }

            foreach (Entity old in m_PathDefinitions)
            {
                if (old != Entity.Null && EntityManager.Exists(old))
                {
                    EntityManager.DestroyEntity(old);
                }
            }
            m_PathDefinitions.Clear();
            DestroyMergeDefinitions();
            if (m_Stage == Stage.PlaceNode)
            {
                DefinePathNodes(plan);
            }
            else
            {
                DefinePathReplacement(plan);
            }
            m_DefinedFrame = UnityEngine.Time.frameCount;
        }

        /// <summary>ToolUpdate, after the road tool: applies each step once its preview is shown.</summary>
        private void AfterToolUpdatePath(ApplyMode mode)
        {
            PathPlan plan = m_PendingPath;
            if (!Active || !IsReplaceMode())
            {
                return;   // OnUpdate cancels
            }
            if (mode == ApplyMode.Apply)
            {
                // A click while a step was being prepared: the game applies what is shown, which is that step.
                if (BlockClickOnMissing($"segment {plan.A.Segment.Index}:{plan.A.Segment.Version}: click during step {(m_Stage == Stage.PlaceNode ? 1 : 2)} not applied"))
                {
                    return;
                }
                if (m_Stage == Stage.PlaceNode)
                {
                    ExpectPathPieces(plan);
                    NextStage();
                    Report(plan.A.Segment, "nodes placed by a click; replacing the stretch", true);
                }
                else
                {
                    Report(plan.A.Segment, $"stretch replaced by a click ({m_PathChain.Count} segments)", true);
                    ArmMergeReport();
                    ClearPending();
                }
                return;
            }
            if (m_DefinedFrame < 0 || m_DefinedFrame >= UnityEngine.Time.frameCount)
            {
                return;   // its preview is built during the frame it was defined in
            }
            if (IsMouseHeld())
            {
                return;   // the release applies it
            }
            if (!m_Errors.IsEmptyIgnoreFilter)
            {
                if (RetryStep2(plan.A.Segment))
                {
                    return;
                }
                Cancel((m_Stage == Stage.PlaceNode
                    ? "the node placement shows an error; nothing was changed"
                    : "the replacement shows an error (cost, overlap, ...); the nodes stay, replace the stretch by hand") + $" [{DescribeErrors()}]");
                return;
            }
            bool shown = m_Stage == Stage.PlaceNode ? PathSplitsShown(plan) : PathChainShown();
            if (!shown)
            {
                m_DefinedFrame = -1;   // not shown: define it again
                return;
            }
            if (HoldOnMissing($"segment {plan.A.Segment.Index}:{plan.A.Segment.Version}: step {(m_Stage == Stage.PlaceNode ? 1 : 2)} held"))
            {
                return;
            }
            if (!SetApplyMode(ApplyMode.Apply))
            {
                Cancel("could not apply");
                return;
            }
            if (m_Stage == Stage.PlaceNode)
            {
                ExpectPathPieces(plan);
                NextStage();
                Report(plan.A.Segment, $"nodes placed; replacing the stretch{(PiecesMissing(plan) ? " (a preview piece was not found)" : string.Empty)}", true);
            }
            else
            {
                Report(plan.A.Segment, $"stretch replaced ({m_PathChain.Count} segments)", true);
                m_PathNodesCheckFrame = UnityEngine.Time.frameCount + 2;
                m_PathShapeDumpFrame = UnityEngine.Time.frameCount + 45;   // after the junctions settle (TaperSettleSystem)
                ArmMergeReport();
                ClearPending();
                ForceToolUpdate();   // the tool's preview is redone from the new roads next frame
            }
        }

        private void ExpectPathPieces(PathPlan plan)
        {
            plan.A.ExpectedPiece = plan.A.Kind == EndKind.Split ? FindPathPreviewPiece(plan.A) : Entity.Null;
            plan.B.ExpectedPiece = plan.B.Kind == EndKind.Split ? FindPathPreviewPiece(plan.B) : Entity.Null;
        }

        private static bool PiecesMissing(PathPlan plan)
        {
            return (plan.A.Kind == EndKind.Split && plan.A.ExpectedPiece == Entity.Null) || (plan.B.Kind == EndKind.Split && plan.B.ExpectedPiece == Entity.Null);
        }

        private bool PathSplitsShown(PathPlan plan)
        {
            return (plan.A.Kind != EndKind.Split || TempNodeAt(plan.A.Split)) && (plan.B.Kind != EndKind.Split || TempNodeAt(plan.B.Split));
        }

        private bool PathChainShown()
        {
            // (Any of them: the game may join segments of one type in the preview, NodeReductionSystem.)
            foreach (ChainItem item in m_PathChain)
            {
                if (HasTempOf(item.Edge))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Step 1: the node placements, keeping a shared node that would be merged away.</summary>
        private void DefinePathNodes(PathPlan plan)
        {
            var kept = new HashSet<Entity>();
            foreach (PathEnd end in new[] { plan.A, plan.B })
            {
                if (end.Kind != EndKind.Split)
                {
                    continue;
                }
                Entity entity = EntityManager.CreateEntity();
                EntityManager.AddComponentData(entity, end.NodeDefinition);
                EntityManager.AddComponentData(entity, end.NodeCourse);
                EntityManager.AddComponent<Updated>(entity);
                if (plan.HasColor)
                {
                    EntityManager.AddComponentData(entity, plan.Color);
                }
                m_PathDefinitions.Add(entity);
                if (IsReducible(end.Inner, end.Segment, end.OldPrefab) && kept.Add(end.Inner))
                {
                    Entity keep = DefineJunctionKeep(end.Inner);
                    if (keep != Entity.Null)
                    {
                        m_PathDefinitions.Add(keep);
                    }
                }
            }
        }

        /// <summary>Step 2: the new pieces and the segments between them, found after step 1 was applied.</summary>
        private bool FindPathPieces(PathPlan plan)
        {
            m_PathChain.Clear();
            if (!AddEndPiece(ref plan.A, true))
            {
                m_PathChain.Clear();
                return false;
            }
            for (int k = 0; k < plan.Middles.Count; k++)
            {
                Entity edge = plan.Middles[k];
                if (!EntityManager.Exists(edge) || EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge) || !EntityManager.HasComponent<Edge>(edge))
                {
                    m_PathChain.Clear();
                    return false;
                }
                if (EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab == plan.NewPrefab)
                {
                    continue;
                }
                m_PathChain.Add(new ChainItem { Edge = edge, AlongPath = EntityManager.GetComponentData<Edge>(edge).m_Start == plan.Nodes[k + 1] });
            }
            if (!AddEndPiece(ref plan.B, false))
            {
                m_PathChain.Clear();
                return false;
            }
            return m_PathChain.Count > 0;
        }

        private bool AddEndPiece(ref PathEnd end, bool atStart)
        {
            Entity edge;
            switch (end.Kind)
            {
                case EndKind.Skip:
                    return true;
                case EndKind.Whole:
                    edge = end.Segment;
                    if (!EntityManager.Exists(edge) || EntityManager.HasComponent<Deleted>(edge) || EntityManager.HasComponent<Temp>(edge) || !EntityManager.HasComponent<Edge>(edge)
                        || EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != end.OldPrefab)
                    {
                        return false;
                    }
                    break;
                default:
                    edge = end.ExpectedPiece != Entity.Null && IsPathPiece(end.ExpectedPiece, end) ? end.ExpectedPiece : RealEdgeToward(end.Inner, end.Split, end.OldPrefab, out _);
                    if (edge == Entity.Null)
                    {
                        return false;
                    }
                    break;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            m_PathChain.Add(new ChainItem { Edge = edge, AlongPath = atStart ? ends.m_End == end.Inner : ends.m_Start == end.Inner });
            return true;
        }

        private bool IsPathPiece(Entity edge, PathEnd end)
        {
            if (!EntityManager.Exists(edge) || EntityManager.HasComponent<Temp>(edge) || EntityManager.HasComponent<Deleted>(edge) || !EntityManager.HasComponent<Edge>(edge)
                || EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != end.OldPrefab)
            {
                return false;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            return (ends.m_Start == end.Inner && RealNodeNear(ends.m_End, end.Split)) || (ends.m_End == end.Inner && RealNodeNear(ends.m_Start, end.Split));
        }

        /// <summary>The game's replacement of the stretch, segment by segment from node to node, all one way.</summary>
        private void DefinePathReplacement(PathPlan plan)
        {
            int n = m_PathChain.Count;
            var definitions = new CreationDefinition[n];
            var courses = new NetCourse[n];
            var moved = new Dictionary<Entity, (float3 Sum, int Count)>();   // where the courses put each node (1.17.4)
            m_PathNodesBefore.Clear();
            for (int i = 0; i < n; i++)
            {
                ChainItem item = m_PathChain[i];
                bool against = item.AlongPath != plan.Forward;
                CreationDefinition definition = plan.Replacement;
                definition.m_Original = item.Edge;
                definition.m_Flags = against ? definition.m_Flags | CreationFlags.Invert : definition.m_Flags & ~CreationFlags.Invert;
                NetCourse course = WholeCourse(item.Edge, plan.CourseTemplate, against);
                float offset = CursorOffset(item.Edge, plan.NewPrefab, plan.Move) * (plan.Forward ? 1f : -1f);
                if (offset != 0f)
                {
                    course = OffsetCourse(course, offset);   // 1.15.2: to the cursor's side, as the game's whole-segment replacement
                    Mod.Detail($"Partial replace, segment {item.Edge.Index}:{item.Edge.Version}: moved {offset:F2} m to the right of its course (the cursor's side).");
                }
                definitions[i] = definition;
                courses[i] = course;
                foreach (CoursePos end in new[] { course.m_StartPosition, course.m_EndPosition })
                {
                    if (EntityManager.HasComponent<Node>(end.m_Entity))
                    {
                        m_PathNodesBefore[end.m_Entity] = EntityManager.GetComponentData<Node>(end.m_Entity).m_Position;
                    }
                    moved.TryGetValue(end.m_Entity, out (float3 Sum, int Count) at);
                    moved[end.m_Entity] = (at.Sum + end.m_Position, at.Count + 1);
                }
            }

            // The nodes between the new segments (1.17.3-1.17.6). Kept (see the preview): the game joining the new
            // segments there made the road pinch at the end of the stretch, as each is moved to the cursor's side on its
            // own. And moved only as far as the ends of the stretch, along the way from one end to the other: the game
            // puts a node where the courses ending there put it, and an end node, joining a road that stays, only part
            // of the way (2026-12-16: the ends moved 2 m for a 4 m course, the inner node 4 m, and the stretch bent
            // between them, sharply when an end was close to the inner node). 1.17.5 gave that place to the node's own
            // keep definition, which the game does not move the node by; the courses' ends there are what count.
            float total = 0f;
            var along = new float[n];   // length of the path up to the end of each segment
            for (int i = 0; i < n; i++)
            {
                total += EntityManager.HasComponent<Curve>(m_PathChain[i].Edge) ? EntityManager.GetComponentData<Curve>(m_PathChain[i].Edge).m_Length : 0f;
                along[i] = total;
            }
            float shareA = n > 1 ? EndShare(m_PathChain[0].Edge, SharedNode(m_PathChain[0].Edge, m_PathChain[1].Edge)) : 1f;
            float shareB = n > 1 ? EndShare(m_PathChain[n - 1].Edge, SharedNode(m_PathChain[n - 2].Edge, m_PathChain[n - 1].Edge)) : 1f;
            var inner = new Dictionary<Entity, float3>();   // inner node -> where it goes
            for (int i = 0; i + 1 < n; i++)
            {
                Entity shared = SharedNode(m_PathChain[i].Edge, m_PathChain[i + 1].Edge);
                if (shared == Entity.Null || inner.ContainsKey(shared) || !EntityManager.HasComponent<Node>(shared)
                    || !moved.TryGetValue(shared, out (float3 Sum, int Count) sum) || sum.Count == 0)
                {
                    continue;
                }
                // 1.17.7: where the courses put it, as 1.17.4. The game builds each segment's curve right up to its
                // course's ends (GenerateEdgesSystem), so moving the courses' ends here (1.17.6) bent the segments into
                // a wave; the node itself goes where the segments' ends are.
                float3 from = EntityManager.GetComponentData<Node>(shared).m_Position;
                float3 to = sum.Sum / sum.Count;
                to.y = from.y;
                inner[shared] = to;
            }

            var entities = new List<Entity>();
            for (int i = 0; i < n; i++)
            {
                Entity entity = EntityManager.CreateEntity();
                EntityManager.AddComponentData(entity, definitions[i]);
                EntityManager.AddComponentData(entity, courses[i]);
                EntityManager.AddComponent<Updated>(entity);
                if (plan.HasColor)
                {
                    EntityManager.AddComponentData(entity, plan.Color);
                }
                entities.Add(entity);
            }
            MarkFirstLast(entities, plan.Forward);
            m_PathDefinitions.AddRange(entities);
            foreach (KeyValuePair<Entity, float3> pair in inner)
            {
                Entity keep = DefineJunctionKeep(pair.Key, pair.Value);
                if (keep != Entity.Null)
                {
                    m_PathDefinitions.Add(keep);
                }
            }
            var replaced = new List<Entity>(n);
            foreach (ChainItem item in m_PathChain)
            {
                replaced.Add(item.Edge);
            }
            DefineOutsideMerges(replaced, plan.NewPrefab);   // 1.18.0
        }

        /// <summary>A course with its ends at inner nodes put where those go, along the same ways (1.17.6).</summary>
        private static NetCourse MoveCourseEnds(NetCourse course, Dictionary<Entity, float3> inner)
        {
            bool startMoves = inner.TryGetValue(course.m_StartPosition.m_Entity, out float3 start);
            bool endMoves = inner.TryGetValue(course.m_EndPosition.m_Entity, out float3 end);
            if (!startMoves && !endMoves)
            {
                return course;
            }
            Bezier4x3 curve = course.m_Curve;
            float3 startWay = MathUtils.StartTangent(curve);
            float3 endWay = MathUtils.EndTangent(curve);
            startWay = MathUtils.Normalize(startWay, startWay.xz);
            endWay = MathUtils.Normalize(endWay, endWay.xz);
            float3 a = startMoves ? new float3(start.x, curve.a.y, start.z) : curve.a;
            float3 d = endMoves ? new float3(end.x, curve.d.y, end.z) : curve.d;
            Bezier4x3 fitted = NetUtils.FitCurve(a, startWay, endWay, d);
            fitted.b.y = curve.b.y;
            fitted.c.y = curve.c.y;
            course.m_Curve = fitted;
            course.m_Length = MathUtils.Length(fitted);
            course.m_StartPosition.m_Position = fitted.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(fitted));
            course.m_EndPosition.m_Position = fitted.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(fitted));
            return course;
        }

        // Diagnostics (1.17.4): how far each node of the stretch moved when it was replaced.
        private readonly Dictionary<Entity, float3> m_PathNodesBefore = new Dictionary<Entity, float3>();
        private int m_PathNodesCheckFrame = -1;

        private int m_PathShapeDumpFrame = -1;
        private readonly List<Entity> m_PathDumpNodes = new List<Entity>();

        /// <summary>
        /// Diagnostics (1.17.7): the shape of the stretch once settled, in metres along the stretch (from its first node
        /// towards its last) and across it (to the left): each node, and for each segment there its curve's end and its
        /// road edges' ends at that node, with the node piece's far corners.
        /// </summary>
        private void DumpPathShape()
        {
            if (m_PathShapeDumpFrame < 0 || UnityEngine.Time.frameCount < m_PathShapeDumpFrame)
            {
                return;
            }
            m_PathShapeDumpFrame = -1;
            var nodes = new List<Entity>();
            foreach (Entity node in m_PathDumpNodes)
            {
                if (EntityManager.Exists(node) && EntityManager.HasComponent<Node>(node) && !EntityManager.HasComponent<Deleted>(node))
                {
                    nodes.Add(node);
                }
            }
            if (nodes.Count < 2)
            {
                return;
            }
            float3 origin = EntityManager.GetComponentData<Node>(nodes[0]).m_Position;
            float3 last = EntityManager.GetComponentData<Node>(nodes[nodes.Count - 1]).m_Position;
            float2 way = math.normalizesafe((last - origin).xz);
            float2 left = new float2(-way.y, way.x);
            string P(float3 p) => $"({math.dot((p - origin).xz, way):F1},{math.dot((p - origin).xz, left):F2})";
            var text = new System.Text.StringBuilder();
            foreach (Entity node in nodes)
            {
                text.Append($"\n  node {node.Index}:{node.Version} at {P(EntityManager.GetComponentData<Node>(node).m_Position)}");
                if (!EntityManager.HasBuffer<ConnectedEdge>(node))
                {
                    continue;
                }
                DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
                for (int i = 0; i < connected.Length; i++)
                {
                    Entity edge = connected[i].m_Edge;
                    if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Curve>(edge))
                    {
                        continue;
                    }
                    Edge ends = EntityManager.GetComponentData<Edge>(edge);
                    bool atStart = ends.m_Start == node;
                    Bezier4x3 c = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                    string name = EntityManager.HasComponent<PrefabRef>(edge) && m_PrefabSystem.TryGetPrefab(EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab, out Game.Prefabs.PrefabBase prefab) ? prefab.name : "?";
                    text.Append($"\n    segment {edge.Index} {name} ({(atStart ? "start" : "end")}): curve end {P(atStart ? c.a : c.d)}, curve middle {P(MathUtils.Position(c, 0.5f))}");
                    if (EntityManager.HasComponent<EdgeGeometry>(edge))
                    {
                        EdgeGeometry g = EntityManager.GetComponentData<EdgeGeometry>(edge);
                        Segment half = atStart ? g.m_Start : g.m_End;
                        float3 l = atStart ? half.m_Left.a : half.m_Left.d;
                        float3 r = atStart ? half.m_Right.a : half.m_Right.d;
                        float3 lm = atStart ? half.m_Left.d : half.m_Left.a;
                        float3 rm = atStart ? half.m_Right.d : half.m_Right.a;
                        text.Append($", road mouth L{P(l)} R{P(r)}, road half other end L{P(lm)} R{P(rm)}");
                    }
                    var nodeGeometry = atStart ? (EntityManager.HasComponent<StartNodeGeometry>(edge) ? EntityManager.GetComponentData<StartNodeGeometry>(edge).m_Geometry : default)
                        : (EntityManager.HasComponent<EndNodeGeometry>(edge) ? EntityManager.GetComponentData<EndNodeGeometry>(edge).m_Geometry : default);
                    text.Append($", node piece far L{P(nodeGeometry.m_Left.m_Left.d)} M{P(nodeGeometry.m_Middle.d)} R{P(nodeGeometry.m_Right.m_Right.d)}");
                }
            }
            Mod.Detail($"Partial replace: the stretch's shape, settled (along, left of the way in m):{text}");
        }

        private void ReportPathNodesMoved()
        {
            DumpPathShape();
            if (m_PathNodesCheckFrame < 0 || UnityEngine.Time.frameCount < m_PathNodesCheckFrame)
            {
                return;
            }
            m_PathNodesCheckFrame = -1;
            var text = new System.Text.StringBuilder();
            foreach (KeyValuePair<Entity, float3> pair in m_PathNodesBefore)
            {
                Entity node = pair.Key;
                text.Append(text.Length == 0 ? string.Empty : ", ");
                if (!EntityManager.Exists(node) || !EntityManager.HasComponent<Node>(node) || EntityManager.HasComponent<Deleted>(node))
                {
                    text.Append($"{node.Index}:{node.Version} gone");
                    continue;
                }
                float3 now = EntityManager.GetComponentData<Node>(node).m_Position;
                int roads = EntityManager.HasBuffer<ConnectedEdge>(node) ? EntityManager.GetBuffer<ConnectedEdge>(node, true).Length : 0;
                text.Append($"{node.Index}:{node.Version} moved {math.distance(now.xz, pair.Value.xz):F2} m ({roads} segments)");
            }
            m_PathDumpNodes.Clear();
            m_PathDumpNodes.AddRange(OrderAlongStretch(m_PathNodesBefore.Keys));
            m_PathNodesBefore.Clear();
            Mod.Detail($"Partial replace: the stretch's nodes after the replacement: {text}");
        }

        /// <summary>
        /// The share of the course's sideways move the game gives the end node of a stretch: the share of the segments
        /// there that are replaced (the stretch's end segment, of those joining the node).
        /// </summary>
        private float EndShare(Entity endSegment, Entity inner)
        {
            if (!EntityManager.HasComponent<Edge>(endSegment))
            {
                return 1f;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(endSegment);
            Entity end = ends.m_Start == inner ? ends.m_End : ends.m_Start;
            if (end == Entity.Null || !EntityManager.HasBuffer<ConnectedEdge>(end))
            {
                return 1f;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(end, true);
            int count = 0;
            for (int i = 0; i < connected.Length; i++)
            {
                if (!EntityManager.HasComponent<Deleted>(connected[i].m_Edge))
                {
                    count++;
                }
            }
            return count > 0 ? 1f / count : 1f;
        }

        /// <summary>The stretch's nodes from one end to the other (by their places on the line between the two farthest apart).</summary>
        private List<Entity> OrderAlongStretch(IEnumerable<Entity> nodes)
        {
            var list = new List<Entity>();
            foreach (Entity node in nodes)
            {
                if (EntityManager.Exists(node) && EntityManager.HasComponent<Node>(node))
                {
                    list.Add(node);
                }
            }
            if (list.Count < 2)
            {
                return list;
            }
            Entity a = list[0], b = list[1];
            float best = -1f;
            foreach (Entity x in list)
            {
                foreach (Entity y in list)
                {
                    float d = math.distance(EntityManager.GetComponentData<Node>(x).m_Position.xz, EntityManager.GetComponentData<Node>(y).m_Position.xz);
                    if (d > best)
                    {
                        best = d;
                        a = x;
                        b = y;
                    }
                }
            }
            float3 pa = EntityManager.GetComponentData<Node>(a).m_Position;
            float2 dir = math.normalizesafe((EntityManager.GetComponentData<Node>(b).m_Position - pa).xz);
            list.Sort((x, y) => math.dot((EntityManager.GetComponentData<Node>(x).m_Position - pa).xz, dir).CompareTo(math.dot((EntityManager.GetComponentData<Node>(y).m_Position - pa).xz, dir)));
            return list;
        }

        private Entity SharedNode(Entity a, Entity b)
        {
            if (!EntityManager.HasComponent<Edge>(a) || !EntityManager.HasComponent<Edge>(b))
            {
                return Entity.Null;
            }
            Edge ea = EntityManager.GetComponentData<Edge>(a);
            Edge eb = EntityManager.GetComponentData<Edge>(b);
            return ea.m_Start == eb.m_Start || ea.m_Start == eb.m_End ? ea.m_Start : ea.m_End == eb.m_Start || ea.m_End == eb.m_End ? ea.m_End : Entity.Null;
        }

        /// <summary>For the log when the stretch does not turn up after step 1.</summary>
        private string DescribePathSearch(PathPlan plan)
        {
            var text = new System.Text.StringBuilder();
            foreach (PathEnd end in new[] { plan.A, plan.B })
            {
                text.Append(text.Length == 0 ? "start " : "; end ");
                text.Append(end.Kind);
                if (end.Kind == EndKind.Split)
                {
                    Entity piece = end.ExpectedPiece;
                    text.Append(piece == Entity.Null ? ", preview piece not found" : $", piece {piece.Index}:{piece.Version}{(!EntityManager.Exists(piece) ? " gone" : EntityManager.HasComponent<Temp>(piece) ? " temp" : EntityManager.HasComponent<Deleted>(piece) ? " deleted" : IsPathPiece(piece, end) ? " placed" : " other")}");
                    text.Append(RealEdgeToward(end.Inner, end.Split, end.OldPrefab, out _) != Entity.Null ? ", found from the shared node" : ", not found from the shared node");
                    text.Append(EntityManager.Exists(end.Inner) && !EntityManager.HasComponent<Deleted>(end.Inner) ? "" : " (shared node gone)");
                }
            }
            int gone = 0;
            foreach (Entity middle in plan.Middles)
            {
                if (!EntityManager.Exists(middle) || EntityManager.HasComponent<Deleted>(middle))
                {
                    gone++;
                }
            }
            text.Append($"; {plan.Middles.Count} between, {gone} gone");
            return text.ToString();
        }

        // ---------------------------------------------------------------- overlay and length

        private void DrawPath(PathPlan plan)
        {
            if (plan == null || plan.Bands.Count == 0)
            {
                return;
            }
            try
            {
                OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle dependencies);
                dependencies.Complete();
                foreach (PathBand band in plan.Bands)
                {
                    // On an elevated road at the road's height, not on the ground under it (1.13.24).
                    OverlayRenderSystem.StyleFlags style = OverlayHeight.Style(m_TerrainSystem, band.Curve);
                    buffer.DrawCurve(s_BandOutline, s_BandFill, 0.5f, style, OverlayHeight.Place(band.Curve, style), band.Width, new float2(0f, 0f));
                }
                if (plan.A.Kind == EndKind.Split)
                {
                    PathBand first = plan.Bands[0];
                    DrawMark(buffer, first.Curve, plan.A.Split, first.Width, OverlayHeight.Style(m_TerrainSystem, first.Curve));
                }
                if (plan.B.Kind == EndKind.Split)
                {
                    PathBand last = plan.Bands[plan.Bands.Count - 1];
                    DrawMark(buffer, last.Curve, plan.B.Split, last.Width, OverlayHeight.Style(m_TerrainSystem, last.Curve));
                }
            }
            catch (System.Exception e)
            {
                Report(plan.A.Segment, $"overlay failed: {e.Message}", true);
            }
        }

        /// <summary>The stretch's length along the road, and the point halfway along it.</summary>
        private static bool PathMiddle(PathPlan plan, out float length, out float3 middle, out float3 tangent, out float width)
        {
            length = 0f;
            foreach (PathBand band in plan.Bands)
            {
                length += MathUtils.Length(band.Curve.xz);
            }
            middle = default;
            tangent = default;
            width = 0f;
            if (plan.Bands.Count == 0 || length < 0.01f)
            {
                return false;
            }
            float half = length * 0.5f;
            for (int i = 0; i < plan.Bands.Count; i++)
            {
                PathBand band = plan.Bands[i];
                float bandLength = MathUtils.Length(band.Curve.xz);
                if (half <= bandLength || i == plan.Bands.Count - 1)
                {
                    var range = new Bounds1(0f, 1f);
                    MathUtils.ClampLength(band.Curve.xz, ref range, math.min(half, bandLength));
                    middle = MathUtils.Position(band.Curve, range.max);
                    tangent = MathUtils.Tangent(band.Curve, range.max);
                    width = band.Width;
                    return true;
                }
                half -= bandLength;
            }
            return false;
        }
    }
}
