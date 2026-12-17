using System.Reflection;

using Colossal.Mathematics;
using Colossal.Serialization.Entities;

using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;

using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Partial replace: in the road tool's Replace mode, with a length set in the tool row, one click on a longer
    /// segment replaces only that length at the end nearer the cursor (measured from the edge of the node area,
    /// the stop line at a crossroads).
    ///
    /// Preview: the game's replacement of segment E (one CreationDefinition whose m_Original is E) is turned into
    /// the game's own node placement (as NetToolSystem.CreateSinglePoint, and Network Tools' add-node tool, make
    /// it): E is split in two. Right after the preview pieces are created (start of Modification2B, before
    /// anything reads their prefab), the piece next to the junction is given the new road type, so the preview
    /// shows the result, taper included; its cost is set to the game's upgrade cost after CostSystem. The
    /// stretch is outlined as well.
    ///
    /// The click does not apply that preview (a split piece with another road type is not something the game
    /// builds). It is cleared, and the game's own two steps are applied one after the other:
    /// 1. the node placement, unchanged: E is split, nothing is deleted, nothing is charged;
    /// 2. the game's whole-segment replacement of the new piece (as NetToolSystem's CreateReplacement makes it),
    ///    applied once its preview is built without errors, the way the road tool applies a click
    ///    (ApplyMode.Apply: ApplyNetSystem, usual cost).
    ///
    /// PostTool (before CourseSplitSystem): the road tool's definitions for this frame have been written and
    /// nothing has read them yet. ToolUpdate, right after NetToolSystem (PartialReplaceApplySystem): sees the
    /// click, and applies each step, before ToolOutputSystem runs the apply or clear phase.
    ///
    /// 1.3.x rebuilt the segment in one go (delete E, create both pieces): a split point inside a node area
    /// was merged into that node and the new piece dropped while E was still deleted, so the road vanished.
    /// 1.4.0 left step 2 to a second click, which looked like the first click had done nothing. 1.5.0 showed
    /// only the outline before the click.
    /// </summary>
    public partial class PartialReplaceSystem : GameSystemBase
    {
        public const int Whole = 0;
        public const int MaxLength = 200;   // the game's longest road segment (NetGeometryData.m_EdgeLengthRange.max)
        public const int MinLength = 10;    // shortest piece the tool replaces (1.12.3; the slider went down to 1 m)
        private const float MinRemainder = 8f;    // no new node nearer a node area than this: the end goes to the node
        private const float MergeMargin = 1f;     // ...nor within half the placed road's width (+ this) of one (see NodeType)
        private const float DragDirectionMin = 2f;   // length mode: a drag this long sets the direction
        private const int PendingTimeout = 120;   // frames
        // 1.15.4: step 2 waits this many frames after step 1 was applied, and is defined again (up to Step2Retries times)
        // when its preview shows an error. 2026-12-16, an elevated road moved sideways: step 2, defined the frame after
        // step 1, showed the pillars round the new nodes overlapping and was not built, though the game's own
        // replacement of the same piece a little later went through.
        private const int Step2Delay = 10;
        private const int Step2Retries = 3;
        private int m_Step2From = -1;
        private int m_Step2Retries;

        /// <summary>Length to replace in metres, or Whole for the game's own replace.</summary>
        public static int ReplaceLength { get; private set; } = Whole;

        /// <summary>The stretch is chosen by dragging, from where the mouse is pressed to where it is let go (1.13.0).</summary>
        public static bool DragMode => Mod.Setting != null && Mod.Setting.ReplaceByDrag;

        /// <summary>Partial replace is on: by dragging, or with a length.</summary>
        public static bool Active => DragMode || ReplaceLength > Whole;

        public static void SetReplaceLength(int value)
        {
            ReplaceLength = value <= Whole ? Whole : math.clamp(value, MinLength, MaxLength);
        }

        private static readonly FieldInfo s_ForceUpdate = typeof(ToolBaseSystem).GetField("m_ForceUpdate", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo s_SetApplyMode = typeof(ToolBaseSystem).GetProperty("applyMode", BindingFlags.Instance | BindingFlags.Public)?.GetSetMethod(true);
        private static readonly FieldInfo s_ToolState = typeof(NetToolSystem).GetField("m_State", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>A node placed on a segment so that the piece next to one end can be replaced.</summary>
        private struct Plan
        {
            public bool Valid;
            public Entity Segment;
            public Entity SegmentStart;
            public Entity SegmentEnd;
            public Entity Junction;         // the segment's node at the other end of the piece (null when Middle)
            public Entity OldPrefab;
            public Entity OldComposition;   // the segment's composition, for the preview's cost
            public float3 Split;            // where the node goes (the first of two when Middle)
            public bool Middle;             // the stretch ends short of both nodes: two new nodes, the piece between
            public float3 Split2;           // ...where the second node goes
            public NetCourse NodeCourse2;   // ...and its course
            public CreationDefinition Replacement;   // the game's replacement of the segment, as the tool made it
            public NetCourse Course;
            public bool HasColor;
            public ColorVariationDefinition Color;
            public CreationDefinition NodeDefinition;  // step 1, as written over the tool's definition
            public NetCourse NodeCourse;
            public bool Swappable;          // the preview piece can be shown with the new road type
            public bool KeepJunction;       // the junction only joins the segment's type to itself (see DefineJunctionKeep)
            public bool Reversed;           // ...running the other way, as the replacement will (mirrored)
            public bool Swapped;
            public Entity SwappedPiece;
            public Bezier4x3 Band;          // the stretch to be replaced, for the overlay
            public float Width;
            public SideMove Move;           // the cursor's side, along the segment's curve (1.15.2)
        }

        /// <summary>Drag mode, before the drag: where the stretch would start.</summary>
        private struct Mark
        {
            public bool Valid;
            public float3 Position;
            public float3 Tangent;
            public float Width;
        }

        private enum Stage
        {
            None,
            PlaceNode,   // step 1 being applied
            Piece,       // step 2: waiting for the new piece, then applying its replacement
        }

        private ToolSystem m_ToolSystem;
        private NetToolSystem m_NetTool;
        private OverlayRenderSystem m_Overlay;
        private TerrainSystem m_TerrainSystem;
        private WaterSystem m_WaterSystem;
        private EntityQuery m_NewCourses;
        private EntityQuery m_NewDefinitions;
        private EntityQuery m_TempNodes;
        private EntityQuery m_TempEdges;
        private EntityQuery m_Errors;
        private EntityQuery m_RoadPrefabs;
        private EntityQuery m_RealNodes;
        private EntityQuery m_NetTemps;   // preview nodes and segments, as ApplyNetSystem takes them (1.13.28)
        private string m_LastMissing;
        private PrefabSystem m_PrefabSystem;
        private RoadTaperSystem m_TaperSystem;
        private readonly System.Collections.Generic.Dictionary<Entity, Entity> m_NodeTypes = new System.Collections.Generic.Dictionary<Entity, Entity>();
        private int m_NodeTypesCount = -1;   // road prefabs when m_NodeTypes was filled
        private string m_LastReport;

        private Plan m_Shown;          // what the current preview does, if it places such a node
        private int m_ShownFrame = -1;
        private Plan m_Pending;        // clicked; being applied step by step
        private Stage m_Stage;
        private int m_PendingFrames;
        private Entity m_Definition;   // the definition written for the current step
        private Entity m_Definition2;  // ...and the second node's, when Middle
        private Entity m_KeepDefinition;
        private Mark m_HoverMark;
        private float3 m_SeenA;        // the control points last looked at (FollowCursor)
        private float3 m_SeenB;
        private int m_SeenCount;
        private int m_DefinedFrame = -1;
        private Entity m_Piece;
        private Entity m_ExpectedPiece;   // the preview piece applied by step 1: the same entity becomes the new piece

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_NetTool = World.GetOrCreateSystemManaged<NetToolSystem>();
            m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_WaterSystem = World.GetOrCreateSystemManaged<WaterSystem>();
            m_NewCourses = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.ReadOnly<NetCourse>(), ComponentType.ReadOnly<Updated>(), ComponentType.Exclude<Deleted>());
            m_NewDefinitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.ReadOnly<Updated>(), ComponentType.Exclude<Deleted>());
            m_TempNodes = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Node>(), ComponentType.Exclude<Deleted>());
            m_TempEdges = GetEntityQuery(ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Edge>(), ComponentType.Exclude<Deleted>());
            m_Errors = GetEntityQuery(ComponentType.ReadOnly<Error>(), ComponentType.Exclude<Deleted>());
            // PrefabData is enableable: only prefabs in use match.
            m_RealNodes = GetEntityQuery(ComponentType.ReadOnly<Node>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Deleted>());
            // Deleted ones included: ApplyNetSystem's query has no None (lanes left out: it checks their originals itself).
            m_NetTemps = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Temp>() },
                Any = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Edge>() },
            });
            m_RoadPrefabs = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<RoadData>(), ComponentType.ReadOnly<NetData>(), ComponentType.ReadOnly<NetGeometryData>(), ComponentType.Exclude<Deleted>());
            m_PrefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            if (s_SetApplyMode == null || s_ToolState == null)
            {
                Mod.Log.Warn("Partial replace: the road tool's apply state was not found; the piece will need a second click.");
            }
        }

        protected override void OnGameLoaded(Context serializationContext)
        {
            base.OnGameLoaded(serializationContext);
            ReplaceLength = Whole;
            m_Shown = default;
            m_ShownPath = null;
            ClearPending();
        }

        /// <summary>Redo the road tool's preview with the new length without waiting for the mouse to move.</summary>
        public void RefreshPreview()
        {
            if (m_ToolSystem.activeTool == m_NetTool)
            {
                ForceToolUpdate();
            }
        }

        private void ForceToolUpdate()
        {
            try
            {
                s_ForceUpdate?.SetValue(m_NetTool, true);
            }
            catch (System.Exception e)
            {
                Mod.Log.Warn($"Could not refresh the road tool preview: {e.Message}");
            }
        }

        private bool SetApplyMode(ApplyMode mode)
        {
            try
            {
                s_SetApplyMode.Invoke(m_NetTool, new object[] { mode });
                return true;
            }
            catch (System.Exception e)
            {
                Mod.Log.Warn($"Partial replace: could not set the road tool's apply mode: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// For the length tooltip: the stretch being replaced (clicked and under way, or shown): its length along the
        /// road, and the point halfway along it with the road's direction and width there.
        /// </summary>
        internal bool TryGetStretch(out float length, out float3 middle, out float3 tangent, out float width)
        {
            PathPlan path = m_PendingPath ?? m_ShownPath;
            if (path != null && !m_Pending.Valid)
            {
                return PathMiddle(path, out length, out middle, out tangent, out width);
            }
            Plan plan = m_Pending.Valid ? m_Pending : m_Shown;
            if (!plan.Valid)
            {
                length = 0f;
                middle = default;
                tangent = default;
                width = 0f;
                return false;
            }
            Bezier4x3 band = plan.Band;
            width = plan.Width;
            length = MathUtils.Length(band.xz);
            var range = new Bounds1(0f, 1f);
            MathUtils.ClampLength(band, ref range, length * 0.5f);
            middle = MathUtils.Position(band, range.max);
            tangent = MathUtils.Tangent(band, range.max);
            return true;
        }

        /// <summary>Whether the road tool is in Replace mode (the tool row for the length is shown then).</summary>
        public bool IsReplaceMode()
        {
            return m_ToolSystem.activeTool == m_NetTool && m_NetTool.actualMode == NetToolSystem.Mode.Replace;
        }

        /// <summary>
        /// Logs what was done with the road tool's replacement, once per change. The steps of a click (step) always;
        /// what the preview shows while the mouse moves only with the option "Detailed log" (1.13.21: hundreds of
        /// lines a drag).
        /// </summary>
        private void Report(Entity edge, string what, bool step = false)
        {
            string report = $"Partial replace {(DragMode ? "(drag)" : $"{ReplaceLength} m")}, segment {edge.Index}:{edge.Version}: {what}";
            if (report != m_LastReport)
            {
                m_LastReport = report;
                if (step)
                {
                    Mod.Log.Info(report);
                }
                else
                {
                    Mod.Detail(report);
                }
            }
        }

        // ---------------------------------------------------------------- PostTool

        protected override void OnUpdate()
        {
            if (!Active || !IsReplaceMode())
            {
                if (m_Pending.Valid || m_PendingPath != null)
                {
                    Cancel("stopped: the road tool left Replace mode or the length was set to whole");
                }
                m_Shown = default;
                m_ShownPath = null;
                m_HoverMark = default;
                m_SeenCount = 0;
                return;
            }

            if (m_PendingPath != null)
            {
                UpdatePendingPath();
                DrawPath(m_PendingPath);
                return;
            }
            if (m_Pending.Valid)
            {
                UpdatePending();
                DrawBand(m_Pending);
                return;
            }

            if (!m_NewCourses.IsEmptyIgnoreFilter)
            {
                m_Shown = default;
                m_ShownPath = null;
                m_HoverMark = default;
                RewriteDefinitions();
            }
            else if (m_NetTool.applyMode == ApplyMode.Clear)
            {
                m_Shown = default;   // the preview was cleared
                m_ShownPath = null;
                m_HoverMark = default;
            }
            FollowCursor();
            DrawBand(m_Shown);
            DrawPath(m_ShownPath);
            if (m_HoverMark.Valid)
            {
                DrawMark(m_HoverMark.Position, m_HoverMark.Tangent, m_HoverMark.Width);
            }
        }

        /// <summary>
        /// The stretch follows the cursor along the segment. The road tool redoes its definitions when what it
        /// snapped to changes; should the cursor move without that, have it redo them next frame.
        /// </summary>
        private void FollowCursor()
        {
            NativeList<ControlPoint> points = m_NetTool.GetControlPoints(out JobHandle dependencies);
            dependencies.Complete();
            if (points.Length == 0)
            {
                m_SeenCount = 0;
                return;
            }
            float3 a = points[0].m_HitPosition;
            float3 b = points[points.Length - 1].m_HitPosition;
            bool moved = points.Length != m_SeenCount || math.distancesq(a.xz, m_SeenA.xz) > 0.25f || math.distancesq(b.xz, m_SeenB.xz) > 0.25f;
            m_SeenA = a;
            m_SeenB = b;
            m_SeenCount = points.Length;
            if (moved && m_NewCourses.IsEmptyIgnoreFilter)
            {
                ForceToolUpdate();
            }
        }

        /// <summary>The curve parameter of the point on the segment nearest a position, kept between the node areas.</summary>
        private static float CurveParameter(Curve curve, float3 position, float startT, float endT)
        {
            MathUtils.Distance(curve.m_Bezier.xz, position.xz, out float t);
            return math.clamp(t, startT, endT);
        }

        /// <summary>A point within keep metres of a node area goes to that node area's edge.</summary>
        private static float SnapToMouth(Curve curve, float t, float startT, float endT, float keep)
        {
            if (MathUtils.Length(curve.m_Bezier, new Bounds1(startT, t)) < keep)
            {
                return startT;
            }
            if (MathUtils.Length(curve.m_Bezier, new Bounds1(t, endT)) < keep)
            {
                return endT;
            }
            return t;
        }

        /// <summary>
        /// The road type of the node placement (1.13.11). CourseSplitSystem (CheckNodeGeometry, CheckNodeSegment)
        /// merges a course point into a node when a circle of half the placed road's default width round it
        /// touches that node's area: a node placed as the segment's own type could not go within half its
        /// width of a node area (some 17 m on a 35 m road; 2026-12-14 a drag of 17 m from a junction was merged
        /// into it, 18 m was not, and on a 24 m stretch nothing could be split). The game itself places a node
        /// as the type the player has chosen (NetToolSystem.CreateSinglePoint: a narrow road clicked on a wide
        /// one), and the node keeps the segment's type when that has the higher node priority (GenerateNodesSystem
        /// FindNodePrefab; road priority is 2000 + width), while the pieces always do (SplitEdge). So the node
        /// is placed as the narrowest road that joins this one. Null when there is none narrower.
        /// </summary>
        private Entity NodeType(Entity oldPrefab, out float halfWidth)
        {
            NetData oldNet = EntityManager.GetComponentData<NetData>(oldPrefab);
            NetGeometryData oldGeometry = EntityManager.GetComponentData<NetGeometryData>(oldPrefab);
            halfWidth = oldGeometry.m_DefaultWidth * 0.5f;

            int count = m_RoadPrefabs.CalculateEntityCount();
            if (count != m_NodeTypesCount)
            {
                m_NodeTypes.Clear();
                m_NodeTypesCount = count;
            }
            if (m_NodeTypes.TryGetValue(oldPrefab, out Entity cached))
            {
                if (cached == Entity.Null)
                {
                    return Entity.Null;
                }
                if (EntityManager.Exists(cached) && EntityManager.HasComponent<NetGeometryData>(cached) && !EntityManager.HasComponent<Deleted>(cached))
                {
                    halfWidth = EntityManager.GetComponentData<NetGeometryData>(cached).m_DefaultWidth * 0.5f;
                    return cached;
                }
                m_NodeTypes.Remove(oldPrefab);
            }

            const Game.Net.GeometryFlags unusual = Game.Net.GeometryFlags.RequireElevated | Game.Net.GeometryFlags.Marker | Game.Net.GeometryFlags.NoEdgeConnection | Game.Net.GeometryFlags.StrictNodes | Game.Net.GeometryFlags.OnWater | Game.Net.GeometryFlags.SubOwner;
            Entity best = Entity.Null;
            float bestWidth = oldGeometry.m_DefaultWidth;
            using (NativeArray<Entity> prefabs = m_RoadPrefabs.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity prefab in prefabs)
                {
                    if (prefab == oldPrefab || EntityManager.HasComponent<ServiceUpgradeData>(prefab))
                    {
                        continue;
                    }
                    NetData net = EntityManager.GetComponentData<NetData>(prefab);
                    NetGeometryData geometry = EntityManager.GetComponentData<NetGeometryData>(prefab);
                    if (net.m_RequiredLayers != oldNet.m_RequiredLayers || !NetUtils.CanConnect(net, oldNet)
                        || net.m_NodePriority >= oldNet.m_NodePriority
                        || (geometry.m_Flags & unusual) != 0
                        || geometry.m_DefaultWidth < 1f || geometry.m_DefaultWidth >= bestWidth - 0.01f)
                    {
                        continue;
                    }
                    best = prefab;
                    bestWidth = geometry.m_DefaultWidth;
                }
            }
            m_NodeTypes[oldPrefab] = best;
            Mod.Detail(best == Entity.Null
                ? $"Partial replace: no narrower road to place nodes on {PrefabName(oldPrefab)} ({oldGeometry.m_DefaultWidth:F1} m wide) as; new nodes stay {math.max(MinRemainder, halfWidth + MergeMargin):F1} m clear of node areas"
                : $"Partial replace: nodes on {PrefabName(oldPrefab)} ({oldGeometry.m_DefaultWidth:F1} m wide) are placed as {PrefabName(best)} ({bestWidth:F1} m wide); new nodes can go {math.max(MinRemainder, bestWidth * 0.5f + MergeMargin):F1} m from node areas instead of {math.max(MinRemainder, halfWidth + MergeMargin):F1} m");
            if (best != Entity.Null)
            {
                halfWidth = bestWidth * 0.5f;
            }
            return best;
        }

        private string PrefabName(Entity prefab)
        {
            try
            {
                return m_PrefabSystem.GetPrefab<PrefabBase>(prefab).name;
            }
            catch
            {
                return $"prefab {prefab.Index}";
            }
        }

        /// <summary>
        /// How high a point of an elevated (underground) road is above the water or ground (the ground) under it
        /// (1.13.22): the elevation the game adds to that height to place a node there.
        /// </summary>
        private float ElevationAt(float3 position, bool underground)
        {
            TerrainHeightData heights = m_TerrainSystem.GetHeightData();
            if (!heights.isCreated)
            {
                return 0f;
            }
            float ground;
            if (underground)
            {
                ground = TerrainUtils.SampleHeight(ref heights, position);
            }
            else
            {
                WaterSurfaceData<SurfaceWater> water = m_WaterSystem.GetSurfaceData(out JobHandle dependencies);
                dependencies.Complete();
                ground = water.isCreated ? WaterUtils.SampleHeight(ref water, ref heights, position) : TerrainUtils.SampleHeight(ref heights, position);
            }
            return position.y - ground;
        }

        /// <summary>The game's own "add a node" on the segment (NetToolSystem.CreateSinglePoint): a zero-length course at t.</summary>
        private static NetCourse NodeCourse(Entity edge, Curve curve, float t, float elevation)
        {
            float3 position = MathUtils.Position(curve.m_Bezier, t);
            var point = new CoursePos
            {
                m_Entity = edge,
                m_Position = position,
                m_Rotation = NetUtils.GetNodeRotation(MathUtils.Tangent(curve.m_Bezier, t)),
                m_SplitPosition = t,
                // NetToolSystem.CreateSinglePoint also sets IsLeft and IsRight, which only GuideLinesSystem.DrawZones
                // reads (CourseSplitSystem merely copies them): it drew the zoning depth as a large circle round each
                // new node of the preview. Left out (1.13.6); the node and the segments split are the same.
                m_Flags = CoursePosFlags.IsFirst | CoursePosFlags.IsLast,
                m_ParentMesh = -1,
                // The height above the ground (water) as the road tool's control point on the road would carry it
                // (NetToolSystem.GetCoursePos): the game puts a node splitting a segment at the ground's height plus
                // this (CourseHeightData.InitializeCoursePos), and gives it the segment's Elevation (GenerateNodesSystem).
                m_Elevation = new float2(elevation),
            };
            var course = new NetCourse
            {
                m_Curve = new Bezier4x3(position, position, position, position),
                m_FixedIndex = -1,
                m_StartPosition = point,
                m_EndPosition = point,
            };
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_EndPosition.m_CourseDelta = 1f;
            return course;
        }

        /// <summary>
        /// The game's replacement of the whole segment, run the way the mirror button says rather than the way the
        /// mouse was dragged (1.13.12). NetToolSystem.CreateReplacement takes the mirror button only for a click;
        /// for a drag the course runs from where the drag started, and the new road runs along its course
        /// (CourseSplitSystem/GenerateEdgesSystem: a course against the segment gives it the Invert flag). Here
        /// a drag on one segment only chooses the stretch, and a partial replacement already runs by the button
        /// (1.13.1), so a drag that reaches the far node must not turn the road round: 2026-12-14 a drag from the
        /// right-hand node across a 34 m segment put the 5+4 lane road in the other way round, the same as the
        /// segment beyond, and the game merged the two (junction to junction one road).
        /// </summary>
        private void FaceByMirrorButton(Entity target, Edge ends)
        {
            if (!m_NetTool.allowMirror)
            {
                return;   // the road cannot be mirrored: the drag sets its direction, as in the game
            }
            NetCourse course = EntityManager.GetComponentData<NetCourse>(target);
            CreationDefinition definition = EntityManager.GetComponentData<CreationDefinition>(target);
            bool against = course.m_StartPosition.m_Entity == ends.m_End;
            bool mirror = m_NetTool.actualMirrorPlacement;
            if (against != mirror)
            {
                InvertCourse(ref course);
                EntityManager.SetComponentData(target, course);
            }
            definition.m_Flags = mirror ? definition.m_Flags | CreationFlags.Invert : definition.m_Flags & ~CreationFlags.Invert;
            EntityManager.SetComponentData(target, definition);
        }

        private string MirrorNote()
        {
            return m_NetTool.allowMirror ? $", mirror {(m_NetTool.actualMirrorPlacement ? "on" : "off")}" : "";
        }

        /// <summary>NetToolSystem.InvertCourse.</summary>
        private static void InvertCourse(ref NetCourse course)
        {
            course.m_Curve = MathUtils.Invert(course.m_Curve);
            (course.m_StartPosition.m_Position, course.m_EndPosition.m_Position) = (course.m_EndPosition.m_Position, course.m_StartPosition.m_Position);
            (course.m_StartPosition.m_Rotation, course.m_EndPosition.m_Rotation) = (course.m_EndPosition.m_Rotation, course.m_StartPosition.m_Rotation);
            (course.m_StartPosition.m_Elevation, course.m_EndPosition.m_Elevation) = (course.m_EndPosition.m_Elevation, course.m_StartPosition.m_Elevation);
            (course.m_StartPosition.m_Flags, course.m_EndPosition.m_Flags) = (course.m_EndPosition.m_Flags, course.m_StartPosition.m_Flags);
            (course.m_StartPosition.m_ParentMesh, course.m_EndPosition.m_ParentMesh) = (course.m_EndPosition.m_ParentMesh, course.m_StartPosition.m_ParentMesh);
            (course.m_StartPosition.m_Entity, course.m_EndPosition.m_Entity) = (course.m_EndPosition.m_Entity, course.m_StartPosition.m_Entity);
            (course.m_StartPosition.m_SplitPosition, course.m_EndPosition.m_SplitPosition) = (course.m_EndPosition.m_SplitPosition, course.m_StartPosition.m_SplitPosition);
            quaternion turn = quaternion.RotateY(math.PI);
            course.m_StartPosition.m_Rotation = math.mul(turn, course.m_StartPosition.m_Rotation);
            course.m_EndPosition.m_Rotation = math.mul(turn, course.m_EndPosition.m_Rotation);
            course.m_StartPosition.m_Flags = SwapSide(course.m_StartPosition.m_Flags);
            course.m_EndPosition.m_Flags = SwapSide(course.m_EndPosition.m_Flags);
        }

        private static CoursePosFlags SwapSide(CoursePosFlags flags)
        {
            CoursePosFlags side = flags & (CoursePosFlags.IsRight | CoursePosFlags.IsLeft);
            if (side == CoursePosFlags.IsLeft)
            {
                return (flags & ~CoursePosFlags.IsLeft) | CoursePosFlags.IsRight;
            }
            if (side == CoursePosFlags.IsRight)
            {
                return (flags & ~CoursePosFlags.IsRight) | CoursePosFlags.IsLeft;
            }
            return flags;
        }

        /// <summary>A node placement definition of the plan with the given course.</summary>
        private Entity CreateNodeDefinition(Plan plan, NetCourse course)
        {
            Entity entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, plan.NodeDefinition);
            EntityManager.AddComponentData(entity, course);
            EntityManager.AddComponent<Updated>(entity);
            if (plan.HasColor)
            {
                EntityManager.AddComponentData(entity, plan.Color);
            }
            return entity;
        }

        /// <summary>Turns the game's replacement of a long segment into the placement of a node on it.</summary>
        private void RewriteDefinitions()
        {
            // Exactly one segment being replaced: a click, or a drag that stayed on one segment.
            Entity target = Entity.Null;
            int segments = 0;
            using (NativeArray<Entity> definitions = m_NewCourses.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity definition in definitions)
                {
                    CreationDefinition data = EntityManager.GetComponentData<CreationDefinition>(definition);
                    if (data.m_Original != Entity.Null && EntityManager.HasComponent<Edge>(data.m_Original))
                    {
                        segments++;
                        target = definition;
                    }
                }
            }
            if (segments >= 2)
            {
                RewritePath(segments);   // a drag over several segments (1.13.23)
                return;
            }
            if (segments != 1)
            {
                Report(Entity.Null, $"left to the game ({segments} segments)");
                return;
            }

            CreationDefinition replacement = EntityManager.GetComponentData<CreationDefinition>(target);
            const CreationFlags notAReplacement = CreationFlags.Delete | CreationFlags.Upgrade | CreationFlags.Permanent | CreationFlags.Relocate | CreationFlags.Parent;
            Entity edge = replacement.m_Original;
            if ((replacement.m_Flags & notAReplacement) != 0 || replacement.m_Prefab == Entity.Null || EntityManager.HasComponent<OwnerDefinition>(target) || !EntityManager.HasComponent<RoadData>(replacement.m_Prefab))
            {
                Report(edge, $"left to the game (not a road replacement, flags {replacement.m_Flags})");
                return;
            }
            if (EntityManager.HasComponent<Owner>(edge) || EntityManager.HasComponent<Fixed>(edge) || !EntityManager.HasComponent<Road>(edge) || !EntityManager.HasComponent<Curve>(edge))
            {
                Report(edge, "left to the game (owned, fixed or not a road)");
                return;
            }
            // Elevated and underground roads too (1.13.22, at the user's request: highways and many ordinary roads are
            // built elevated). The new node is given the road's own height above the ground there (NodeCourse).
            float2 edgeElevation = EntityManager.HasComponent<Elevation>(edge) ? EntityManager.GetComponentData<Elevation>(edge).m_Elevation : float2.zero;
            bool elevated = math.any(math.abs(edgeElevation) > 0.5f);
            bool underground = math.all(edgeElevation < -0.5f);

            Curve curve = EntityManager.GetComponentData<Curve>(edge);
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            Entity oldPrefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
            if (!EntityManager.HasComponent<EdgeGeometry>(edge))
            {
                Report(edge, "left to the game (no geometry)");
                return;
            }

            // Measure from the mouths (where the segment's own shape starts, at the stop line of a
            // crossroads) rather than from the node centres, and keep new nodes clear of both node areas:
            // a point inside one would be merged into that node.
            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
            float3 startMouth = (geometry.m_Start.m_Left.a + geometry.m_Start.m_Right.a) * 0.5f;
            float3 endMouth = (geometry.m_End.m_Left.d + geometry.m_End.m_Right.d) * 0.5f;
            MathUtils.Distance(curve.m_Bezier.xz, startMouth.xz, out float startT);
            MathUtils.Distance(curve.m_Bezier.xz, endMouth.xz, out float endT);
            if (endT <= startT)
            {
                Report(edge, "left to the game (no room between the node areas)");
                return;
            }
            float usable = MathUtils.Length(curve.m_Bezier, new Bounds1(startT, endT));
            if (!EntityManager.HasComponent<NetData>(oldPrefab) || !EntityManager.HasComponent<NetGeometryData>(oldPrefab))
            {
                Report(edge, "left to the game (no road data)");
                return;
            }
            // How near a node area a new node can go: the game merges one within half the placed road's width.
            // On elevated and underground roads the node is placed as the road's own type: a narrower road need not
            // have bridges or tunnels (its heights, pillars and limits would be used for the placement).
            float halfWidth = EntityManager.GetComponentData<NetGeometryData>(oldPrefab).m_DefaultWidth * 0.5f;
            Entity nodeType = elevated ? Entity.Null : NodeType(oldPrefab, out halfWidth);
            float keep = math.max(MinRemainder, halfWidth + MergeMargin);

            // Control point 0 is where the cursor is, or where a drag started; the last one is where a drag is now.
            NativeList<ControlPoint> points = m_NetTool.GetControlPoints(out JobHandle dependencies);
            dependencies.Complete();
            if (points.Length == 0)
            {
                Report(edge, "left to the game (no control point)");
                return;
            }
            float tCursor = CurveParameter(curve, points[0].m_HitPosition, startT, endT);
            float tDrag = CurveParameter(curve, points[points.Length - 1].m_HitPosition, startT, endT);
            float dragged = points.Length > 1 ? MathUtils.Length(curve.m_Bezier, new Bounds1(math.min(tCursor, tDrag), math.max(tCursor, tDrag))) : 0f;

            // The stretch to replace, [lo, hi] along the segment's curve (1.13.0, at the user's request: from the
            // cursor rather than from the nearer junction, and by dragging).
            float lo;
            float hi;
            string how;
            if (DragMode)
            {
                if (dragged < MinLength)
                {
                    // Not dragged (yet): the game's whole-segment replacement stays; mark where the stretch starts.
                    float at = SnapToMouth(curve, tCursor, startT, endT, keep);
                    m_HoverMark = new Mark
                    {
                        Valid = true,
                        Position = MathUtils.Position(curve.m_Bezier, at),
                        Tangent = MathUtils.Tangent(curve.m_Bezier, at),
                        Width = math.max(math.distance(geometry.m_Start.m_Left.a.xz, geometry.m_Start.m_Right.a.xz), 2f),
                    };
                    FaceByMirrorButton(target, ends);   // a short drag is no click for the game: it would turn the road round
                    return;
                }
                lo = math.min(tCursor, tDrag);
                hi = math.max(tCursor, tDrag);
                how = $"dragged {dragged:F0} m";
            }
            else
            {
                float want = ReplaceLength;
                float start = SnapToMouth(curve, tCursor, startT, endT, keep);
                bool forward;
                if (dragged >= DragDirectionMin)
                {
                    forward = tDrag > tCursor;   // the way the mouse was dragged
                }
                else if (start <= startT)
                {
                    forward = true;
                }
                else if (start >= endT)
                {
                    forward = false;
                }
                else
                {
                    // A click: towards the farther end.
                    forward = MathUtils.Length(curve.m_Bezier, new Bounds1(start, endT)) >= MathUtils.Length(curve.m_Bezier, new Bounds1(startT, start));
                }
                if (forward)
                {
                    var range = new Bounds1(start, endT);
                    MathUtils.ClampLength(curve.m_Bezier, ref range, want);
                    lo = start;
                    hi = range.max;
                }
                else
                {
                    var range = new Bounds1(1f - start, 1f - startT);
                    MathUtils.ClampLength(MathUtils.Invert(curve.m_Bezier), ref range, want);
                    lo = 1f - range.max;
                    hi = start;
                }
                how = $"{want} m from the {(start <= startT ? "start node" : start >= endT ? "end node" : "cursor")}, {(forward ? "forwards" : "backwards")}";
            }

            // An end near a node area goes to the node (no node is added that close, nor a piece that short left).
            // The game merges a new node into either node area it comes near, so each split is kept clear of
            // both (1.13.11): by the length along the segment, and by the distance to the mouth's line (at a
            // junction at an angle one corner of the mouth is nearer than its middle).
            var startLine = new Line2.Segment(geometry.m_Start.m_Left.a.xz, geometry.m_Start.m_Right.a.xz);
            var endLine = new Line2.Segment(geometry.m_End.m_Left.d.xz, geometry.m_End.m_Right.d.xz);
            bool NearStart(float t) => MathUtils.Length(curve.m_Bezier, new Bounds1(startT, t)) < keep || MathUtils.Distance(startLine, MathUtils.Position(curve.m_Bezier, t).xz, out _) < keep;
            bool NearEnd(float t) => MathUtils.Length(curve.m_Bezier, new Bounds1(t, endT)) < keep || MathUtils.Distance(endLine, MathUtils.Position(curve.m_Bezier, t).xz, out _) < keep;
            float keepFromStart = startT;
            float keepFromEnd = endT;
            {
                var range = new Bounds1(startT, endT);
                MathUtils.ClampLength(curve.m_Bezier, ref range, keep);
                keepFromStart = range.max;
                range = new Bounds1(1f - endT, 1f - startT);
                MathUtils.ClampLength(MathUtils.Invert(curve.m_Bezier), ref range, keep);
                keepFromEnd = 1f - range.max;
            }
            string widened = "";
            if (lo > startT && NearStart(lo))
            {
                lo = startT;
            }
            if (hi < endT && NearEnd(hi))
            {
                hi = endT;
            }
            if (lo > startT && NearEnd(lo))
            {
                // Only when the segment is short and the node areas need much room: the stretch grows to
                // where a node can go, or to the start node.
                lo = math.min(lo, keepFromEnd);
                widened = ", lengthened to leave room for the new node";
                if (lo <= startT || NearStart(lo) || NearEnd(lo))
                {
                    lo = startT;
                }
            }
            if (hi < endT && NearStart(hi))
            {
                hi = math.max(hi, keepFromStart);
                widened = ", lengthened to leave room for the new node";
                if (hi >= endT || NearStart(hi) || NearEnd(hi))
                {
                    hi = endT;
                }
            }
            how += widened;
            if (lo <= startT && hi >= endT)
            {
                FaceByMirrorButton(target, ends);
                return;
            }
            if (MathUtils.Length(curve.m_Bezier, new Bounds1(lo, hi)) < MinLength - 0.5f)
            {
                FaceByMirrorButton(target, ends);
                return;
            }

            // Step 1 is the game's own "add a node" (NetToolSystem.CreateSinglePoint): a zero-length course on E
            // at each split position. GenerateNodesSystem puts a node there and GenerateEdgesSystem splits E
            // (SplitEdge, between the nearest split nodes: two of them make three pieces), keeping its type,
            // upgrades and condition, at no cost. Nothing is deleted.
            bool splitLo = lo > startT;
            bool splitHi = hi < endT;
            bool middle = splitLo && splitHi;
            float first = splitLo ? lo : hi;
            float3 position = MathUtils.Position(curve.m_Bezier, first);
            NetCourse nodeCourse = NodeCourse(edge, curve, first, elevated ? ElevationAt(MathUtils.Position(curve.m_Bezier, first), underground) : 0f);
            var nodeDefinition = new CreationDefinition
            {
                // A narrower road than the segment's when there is one (see NodeType): the node and both pieces
                // keep the segment's type.
                m_Prefab = nodeType != Entity.Null ? nodeType : oldPrefab,
                m_RandomSeed = replacement.m_RandomSeed,
                m_Flags = CreationFlags.SubElevation,
            };

            float width = math.distance(geometry.m_Start.m_Left.a.xz, geometry.m_Start.m_Right.a.xz);
            if (EntityManager.HasComponent<NetGeometryData>(replacement.m_Prefab))
            {
                width = math.max(width, EntityManager.GetComponentData<NetGeometryData>(replacement.m_Prefab).m_DefaultWidth);
            }
            NetCourse course = EntityManager.GetComponentData<NetCourse>(target);
            var plan = new Plan
            {
                Valid = true,
                Segment = edge,
                SegmentStart = ends.m_Start,
                SegmentEnd = ends.m_End,
                // One new node: the piece runs from it to the segment's node at the other end of the stretch.
                Junction = middle ? Entity.Null : splitLo ? ends.m_End : ends.m_Start,
                OldPrefab = oldPrefab,
                OldComposition = EntityManager.HasComponent<Composition>(edge) ? EntityManager.GetComponentData<Composition>(edge).m_Edge : Entity.Null,
                Split = position,
                Middle = middle,
                Split2 = middle ? MathUtils.Position(curve.m_Bezier, hi) : default,
                NodeCourse2 = middle ? NodeCourse(edge, curve, hi, elevated ? ElevationAt(MathUtils.Position(curve.m_Bezier, hi), underground) : 0f) : default,
                Replacement = replacement,
                Course = course,
                HasColor = EntityManager.HasComponent<ColorVariationDefinition>(target),
                NodeDefinition = nodeDefinition,
                NodeCourse = nodeCourse,
                Band = MathUtils.Cut(curve.m_Bezier, new Bounds1(lo, hi)),
                Width = math.max(width, 2f),
                // As the game measures it for a replacement: the cursor (where a drag is now) across the segment.
                Move = MeasureSide(edge, points[points.Length - 1].m_HitPosition, false),
            };
            if (plan.HasColor)
            {
                plan.Color = EntityManager.GetComponentData<ColorVariationDefinition>(target);
            }
            // The preview piece can be shown with the new type when that only means a different PrefabRef on
            // an entity of the same layout, and the click can be held back (otherwise that preview itself would
            // be built). The replacement runs the way its course does (GenerateEdgesSystem takes the new
            // segment's ends from the course), so a course running against E (the mirror placement button, or
            // a drag from the far end) means a piece running the other way.
            plan.Reversed = course.m_StartPosition.m_Entity == ends.m_End;
            if (m_NetTool.allowMirror)
            {
                // The game takes the mirror button only for a click (NetToolSystem.CreateReplacement: IsReplaceClick);
                // a drag sets the direction instead. Here a drag only chooses the stretch (or which way it runs), so
                // the button decides, as for a click: the course runs against the segment, and the replacement is
                // marked Invert, exactly when it is on (1.13.1; 2026-12-14 the button did nothing while dragging).
                bool mirror = m_NetTool.actualMirrorPlacement;
                plan.Reversed = mirror;
                plan.Replacement.m_Flags = mirror ? plan.Replacement.m_Flags | CreationFlags.Invert : plan.Replacement.m_Flags & ~CreationFlags.Invert;
            }
            // (1.13.26: also when the two road types' segments are made of different components; see MatchArchetype.)
            plan.Swappable = s_SetApplyMode != null && CanSwap(oldPrefab, replacement.m_Prefab);

            EntityManager.SetComponentData(target, nodeDefinition);
            EntityManager.SetComponentData(target, nodeCourse);
            if (EntityManager.HasComponent<Upgraded>(target))
            {
                EntityManager.RemoveComponent<Upgraded>(target);
            }
            if (middle)
            {
                CreateNodeDefinition(plan, plan.NodeCourse2);   // the second node, beside the tool's own definition
            }

            plan.KeepJunction = !middle && IsReducible(plan.Junction, edge, oldPrefab);
            if (plan.KeepJunction)
            {
                DefineJunctionKeep(plan);
            }

            m_Shown = plan;
            m_ShownFrame = UnityEngine.Time.frameCount;
            Report(edge, $"{how}: {(middle ? "two new nodes" : $"to the {(splitLo ? "end" : "start")} node")} ({usable:F0} m between the node areas){(plan.Reversed ? ", running against the segment" : "")}{(m_NetTool.allowMirror ? $", mirror {(m_NetTool.actualMirrorPlacement ? "on" : "off")}" : "")}{(plan.Swappable ? "" : ", outline only")}{(plan.KeepJunction ? ", keeping the junction" : "")}");
        }

        // ---------------------------------------------------------------- preview of the result

        /// <summary>
        /// Start of Modification2B: the preview pieces have just been created (ModificationBarrier2) and nothing
        /// has read their prefab yet (composition, geometry, lanes, street furniture, cost all follow it).
        /// </summary>
        internal void ShowResultInPreview()
        {
            if (m_ShownPath != null)
            {
                ShowPathResult();
                return;
            }
            if (!m_Shown.Valid || !m_Shown.Swappable || m_Shown.Swapped || m_Pending.Valid || m_ShownFrame != UnityEngine.Time.frameCount)
            {
                return;
            }
            using (NativeArray<Entity> edges = m_TempEdges.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity edge in edges)
                {
                    if (EntityManager.GetComponentData<Temp>(edge).m_Original != Entity.Null || EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != m_Shown.OldPrefab)
                    {
                        continue;
                    }
                    if (!IsPreviewPiece(EntityManager.GetComponentData<Edge>(edge), m_Shown))
                    {
                        continue;
                    }

                    SwapPreviewPiece(edge, m_Shown.OldPrefab, m_Shown.Replacement.m_Prefab, m_Shown.Reversed, (m_Shown.Replacement.m_Flags & CreationFlags.Invert) != 0);
                    OffsetPreviewPiece(edge, CursorOffset(m_Shown.Segment, m_Shown.Replacement.m_Prefab, m_Shown.Move) * (m_Shown.Reversed ? -1f : 1f));   // 1.15.2
                    m_Shown.Swapped = true;
                    m_Shown.SwappedPiece = edge;
                    return;
                }
            }
            Report(m_Shown.Segment, "outline only (the preview piece was not found)");
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - m_LastSearchLog >= 1f)
            {
                m_LastSearchLog = now;
                Mod.Detail($"Partial replace, segment {m_Shown.Segment.Index}:{m_Shown.Segment.Version}: preview search: {DescribePreviewSearch(m_Shown)}");
            }
        }

        private float m_LastSearchLog = float.MinValue;

        /// <summary>Both road types have segment data (NetData) to give a preview piece the new type with.</summary>
        private bool CanSwap(Entity oldPrefab, Entity newPrefab)
        {
            return oldPrefab != Entity.Null && newPrefab != Entity.Null
                && EntityManager.HasComponent<NetData>(oldPrefab) && EntityManager.HasComponent<NetData>(newPrefab)
                && EntityManager.GetComponentData<NetData>(oldPrefab).m_EdgeArchetype.Valid
                && EntityManager.GetComponentData<NetData>(newPrefab).m_EdgeArchetype.Valid;
        }

        private readonly System.Collections.Generic.HashSet<long> m_ArchetypeLogged = new System.Collections.Generic.HashSet<long>();

        /// <summary>
        /// Gives a preview piece the components of the new road type's segments (1.13.26). The piece was made as the old
        /// type (GenerateEdgesSystem: NetData.m_EdgeArchetype of its prefab, plus Temp and the like); a segment of the
        /// new type has some other components when the two types differ in what they are made of (2026-12-15: a 4-lane
        /// highway replaced by a 5-lane Road Builder road; until now the preview kept the old type then, "outline only").
        /// The components only the new type has are added (default values, as a new segment has them before the game
        /// fills them in), those only the old type has are removed; shared components are left alone.
        /// </summary>
        private void MatchArchetype(Entity edge, Entity oldPrefab, Entity newPrefab)
        {
            EntityArchetype oldArchetype = EntityManager.GetComponentData<NetData>(oldPrefab).m_EdgeArchetype;
            EntityArchetype newArchetype = EntityManager.GetComponentData<NetData>(newPrefab).m_EdgeArchetype;
            if (oldArchetype == newArchetype)
            {
                return;
            }
            var added = new System.Collections.Generic.List<string>();
            var removed = new System.Collections.Generic.List<string>();
            using (NativeArray<ComponentType> oldTypes = oldArchetype.GetComponentTypes(Allocator.Temp))
            using (NativeArray<ComponentType> newTypes = newArchetype.GetComponentTypes(Allocator.Temp))
            {
                foreach (ComponentType type in newTypes)
                {
                    if (type.IsSharedComponent || Contains(oldTypes, type) || EntityManager.HasComponent(edge, type))
                    {
                        continue;
                    }
                    EntityManager.AddComponent(edge, type);
                    added.Add(type.ToString());
                }
                foreach (ComponentType type in oldTypes)
                {
                    if (type.IsSharedComponent || Contains(newTypes, type) || !EntityManager.HasComponent(edge, type))
                    {
                        continue;
                    }
                    EntityManager.RemoveComponent(edge, type);
                    removed.Add(type.ToString());
                }
            }
            long key = ((long)oldPrefab.Index << 32) | (uint)newPrefab.Index;
            if (m_ArchetypeLogged.Add(key))
            {
                Mod.Log.Info($"Partial replace: the preview piece of {PrefabName(oldPrefab)} shown as {PrefabName(newPrefab)}, whose segments are made of other components: added {(added.Count == 0 ? "none" : string.Join(", ", added))}; removed {(removed.Count == 0 ? "none" : string.Join(", ", removed))}.");
            }
        }

        private static bool Contains(NativeArray<ComponentType> types, ComponentType type)
        {
            foreach (ComponentType other in types)
            {
                if (other.TypeIndex == type.TypeIndex)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Gives a preview piece the new road type (and direction), as the replacement will.</summary>
        private void SwapPreviewPiece(Entity edge, Entity oldPrefab, Entity prefab, bool reverse, bool invert)
        {
            MatchArchetype(edge, oldPrefab, prefab);
            EntityManager.SetComponentData(edge, new PrefabRef { m_Prefab = prefab });
            if (EntityManager.HasComponent<Composition>(edge))
            {
                EntityManager.SetComponentData(edge, new Composition { m_Edge = prefab, m_StartNode = prefab, m_EndNode = prefab });
            }
            if (reverse)
            {
                Reverse(edge);
            }
            if (invert)
            {
                // As GenerateEdgesSystem does for an inverted replacement: upgrades and sub-replacements
                // change sides.
                if (EntityManager.HasComponent<Upgraded>(edge))
                {
                    Upgraded upgraded = EntityManager.GetComponentData<Upgraded>(edge);
                    upgraded.m_Flags = NetCompositionHelpers.InvertCompositionFlags(upgraded.m_Flags);
                    EntityManager.SetComponentData(edge, upgraded);
                }
                if (EntityManager.HasBuffer<SubReplacement>(edge))
                {
                    DynamicBuffer<SubReplacement> subReplacements = EntityManager.GetBuffer<SubReplacement>(edge);
                    for (int i = 0; i < subReplacements.Length; i++)
                    {
                        SubReplacement subReplacement = subReplacements[i];
                        subReplacement.m_Side = (SubReplacementSide)(0 - subReplacement.m_Side);
                        subReplacements[i] = subReplacement;
                    }
                }
            }
        }

        /// <summary>
        /// For the log when the preview piece is not found (1.13.10): the preview nodes nearest each split (distance,
        /// what they copy, how many segments they join) and the preview segments of the segment's type.
        /// </summary>
        private string DescribePreviewSearch(Plan plan)
        {
            var text = new System.Text.StringBuilder();
            DescribeNear(text, "split", plan.Split);
            if (plan.Middle)
            {
                DescribeNear(text, "; split 2", plan.Split2);
            }
            int created = 0;
            int copies = 0;
            using (NativeArray<Entity> edges = m_TempEdges.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity edge in edges)
                {
                    if (EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != plan.OldPrefab)
                    {
                        continue;
                    }
                    if (EntityManager.GetComponentData<Temp>(edge).m_Original == Entity.Null)
                    {
                        created++;
                    }
                    else
                    {
                        copies++;
                    }
                }
            }
            text.Append($"; preview segments of the type: {created} new, {copies} copies");
            if (plan.Junction != Entity.Null)
            {
                bool copied = false;
                using (NativeArray<Temp> temps = m_TempNodes.ToComponentDataArray<Temp>(Allocator.Temp))
                {
                    foreach (Temp temp in temps)
                    {
                        copied |= temp.m_Original == plan.Junction;
                    }
                }
                text.Append($"; junction {plan.Junction.Index}:{plan.Junction.Version} {(copied ? "has" : "has no")} preview copy");
            }
            return text.ToString();
        }

        private void DescribeNear(System.Text.StringBuilder text, string what, float3 position)
        {
            float best = float.MaxValue;
            Entity nearest = Entity.Null;
            using (NativeArray<Entity> nodes = m_TempNodes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    float d = math.distance(EntityManager.GetComponentData<Node>(node).m_Position.xz, position.xz);
                    if (d < best)
                    {
                        best = d;
                        nearest = node;
                    }
                }
            }
            if (nearest == Entity.Null)
            {
                text.Append($"{what}: no preview node");
                return;
            }
            Temp temp = EntityManager.GetComponentData<Temp>(nearest);
            string original = temp.m_Original == Entity.Null ? "new" : EntityManager.HasComponent<Edge>(temp.m_Original) ? "on a segment" : "copy of a node";
            int joins = EntityManager.HasBuffer<ConnectedEdge>(nearest) ? EntityManager.GetBuffer<ConnectedEdge>(nearest, true).Length : -1;
            text.Append($"{what}: nearest preview node {best:F1} m away ({original}, flags {temp.m_Flags}, {joins} segments)");
        }

        /// <summary>Turns a preview segment around: ends, curve and everything stored per end.</summary>
        private void Reverse(Entity edge)
        {
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            EntityManager.SetComponentData(edge, new Edge { m_Start = ends.m_End, m_End = ends.m_Start });
            Curve curve = EntityManager.GetComponentData<Curve>(edge);
            curve.m_Bezier = MathUtils.Invert(curve.m_Bezier);
            EntityManager.SetComponentData(edge, curve);
            if (EntityManager.HasComponent<Road>(edge))
            {
                Road road = EntityManager.GetComponentData<Road>(edge);
                (road.m_TrafficFlowDuration0, road.m_TrafficFlowDuration1) = (road.m_TrafficFlowDuration1, road.m_TrafficFlowDuration0);
                (road.m_TrafficFlowDistance0, road.m_TrafficFlowDistance1) = (road.m_TrafficFlowDistance1, road.m_TrafficFlowDistance0);
                Game.Net.RoadFlags aligned = road.m_Flags & (Game.Net.RoadFlags.StartHalfAligned | Game.Net.RoadFlags.EndHalfAligned);
                road.m_Flags &= ~(Game.Net.RoadFlags.StartHalfAligned | Game.Net.RoadFlags.EndHalfAligned);
                if ((aligned & Game.Net.RoadFlags.StartHalfAligned) != 0)
                {
                    road.m_Flags |= Game.Net.RoadFlags.EndHalfAligned;
                }
                if ((aligned & Game.Net.RoadFlags.EndHalfAligned) != 0)
                {
                    road.m_Flags |= Game.Net.RoadFlags.StartHalfAligned;
                }
                EntityManager.SetComponentData(edge, road);
            }
            if (EntityManager.HasComponent<NetCondition>(edge))
            {
                NetCondition condition = EntityManager.GetComponentData<NetCondition>(edge);
                condition.m_Wear = condition.m_Wear.yx;
                EntityManager.SetComponentData(edge, condition);
            }
            if (EntityManager.HasComponent<Elevation>(edge))
            {
                Elevation elevation = EntityManager.GetComponentData<Elevation>(edge);
                elevation.m_Elevation = elevation.m_Elevation.yx;
                EntityManager.SetComponentData(edge, elevation);
            }
            if (EntityManager.HasBuffer<ConnectedNode>(edge))
            {
                DynamicBuffer<ConnectedNode> nodes = EntityManager.GetBuffer<ConnectedNode>(edge);
                for (int i = 0; i < nodes.Length; i++)
                {
                    ConnectedNode node = nodes[i];
                    node.m_CurvePosition = 1f - node.m_CurvePosition;
                    nodes[i] = node;
                }
            }
        }

        private bool IsCopyOf(Entity node, Entity original)
        {
            return node != Entity.Null && EntityManager.HasComponent<Temp>(node) && EntityManager.GetComponentData<Temp>(node).m_Original == original;
        }

        /// <summary>A node (preview or real) within the distance of a position.</summary>
        private bool NodeNear(Entity node, float3 position, float distance)
        {
            return node != Entity.Null && EntityManager.Exists(node) && EntityManager.HasComponent<Node>(node)
                && math.distance(EntityManager.GetComponentData<Node>(node).m_Position.xz, position.xz) < distance;
        }

        /// <summary>
        /// Whether a preview segment is the stretch of the plan: from the junction's preview copy to the preview
        /// node at the split, or, when Middle, between the two preview nodes.
        /// </summary>
        private bool IsPreviewPiece(Edge ends, Plan plan)
        {
            if (plan.Middle)
            {
                return (NodeNear(ends.m_Start, plan.Split, 1f) && NodeNear(ends.m_End, plan.Split2, 1f))
                    || (NodeNear(ends.m_Start, plan.Split2, 1f) && NodeNear(ends.m_End, plan.Split, 1f));
            }
            Entity other = IsCopyOf(ends.m_Start, plan.Junction) ? ends.m_End : IsCopyOf(ends.m_End, plan.Junction) ? ends.m_Start : Entity.Null;
            return NodeNear(other, plan.Split, 1f);
        }

        /// <summary>The plan's preview nodes are shown.</summary>
        private bool SplitsShown(Plan plan)
        {
            return TempNodeAt(plan.Split) && (!plan.Middle || TempNodeAt(plan.Split2));
        }

        /// <summary>
        /// After CostSystem: the preview piece is new as far as the game can tell (cost 0, like any split piece);
        /// show what the replacement will cost instead (the game's upgrade cost: the difference, never a refund).
        /// </summary>
        internal void ShowResultCost()
        {
            if (m_ShownPath != null && !m_Pending.Valid && m_PendingPath == null)
            {
                ShowPathCost();
                return;
            }
            if (!m_Shown.Valid || !m_Shown.Swapped || m_Pending.Valid)
            {
                return;
            }
            SetUpgradeCost(m_Shown.SwappedPiece, m_Shown.OldComposition);
        }

        /// <summary>A swapped preview piece costs what the game charges to replace a segment of the old composition.</summary>
        private void SetUpgradeCost(Entity piece, Entity oldComposition)
        {
            if (!EntityManager.Exists(piece) || !EntityManager.HasComponent<Temp>(piece) || EntityManager.HasComponent<Deleted>(piece) || !EntityManager.HasComponent<Composition>(piece) || !EntityManager.HasComponent<Curve>(piece))
            {
                return;
            }
            if ((EntityManager.GetComponentData<Temp>(piece).m_Flags & TempFlags.Delete) != 0)
            {
                return;   // joined into the other piece by the game (NodeReductionSystem), which now runs the whole way
            }
            Entity composition = EntityManager.GetComponentData<Composition>(piece).m_Edge;
            if (!EntityManager.HasComponent<PlaceableNetComposition>(composition) || oldComposition == Entity.Null || !EntityManager.HasComponent<PlaceableNetComposition>(oldComposition))
            {
                return;
            }
            Curve curve = EntityManager.GetComponentData<Curve>(piece);
            Edge ends = EntityManager.GetComponentData<Edge>(piece);
            Elevation startElevation = EntityManager.HasComponent<Elevation>(ends.m_Start) ? EntityManager.GetComponentData<Elevation>(ends.m_Start) : default;
            Elevation endElevation = EntityManager.HasComponent<Elevation>(ends.m_End) ? EntityManager.GetComponentData<Elevation>(ends.m_End) : default;
            int newCost = NetUtils.GetConstructionCost(curve, startElevation, endElevation, EntityManager.GetComponentData<PlaceableNetComposition>(composition));
            int oldCost = NetUtils.GetConstructionCost(curve, startElevation, endElevation, EntityManager.GetComponentData<PlaceableNetComposition>(oldComposition));
            int cost = NetUtils.GetUpgradeCost(newCost, oldCost);

            Temp temp = EntityManager.GetComponentData<Temp>(piece);
            if (temp.m_Cost != cost || temp.m_Value != newCost)
            {
                temp.m_Cost = cost;
                temp.m_Value = newCost;
                EntityManager.SetComponentData(piece, temp);
            }
        }

        // ---------------------------------------------------------------- after the click (PostTool)

        private void UpdatePending()
        {
            if (++m_PendingFrames > PendingTimeout)
            {
                Cancel(m_Stage == Stage.PlaceNode ? "stopped: the node could not be placed" : $"stopped: the new piece did not turn up ({DescribePieceSearch()})");
                return;
            }

            // Until both steps are done the road tool's own definitions are left out: they would show, and a
            // click would apply, the game's replacement of whatever is under the cursor.
            if (!m_NewDefinitions.IsEmptyIgnoreFilter)
            {
                EntityManager.DestroyEntity(m_NewDefinitions);
            }

            ApplyMode mode = m_NetTool.applyMode;
            if (m_DefinedFrame >= 0 && mode == ApplyMode.None)
            {
                return;   // this step's preview is in place
            }

            Entity piece = Entity.Null;
            if (m_Stage == Stage.Piece)
            {
                piece = FindPiece();
                if (piece == Entity.Null)
                {
                    return;   // not there yet
                }
                if (!m_Leveled)
                {
                    m_Leveled = true;
                    LevelNewNode(m_Pending.Split);
                    if (m_Pending.Middle)
                    {
                        LevelNewNode(m_Pending.Split2);
                    }
                }
                if (UnityEngine.Time.frameCount < m_Step2From)
                {
                    return;   // what step 1 built settles first (1.15.4)
                }
            }
            if (mode == ApplyMode.None)
            {
                // Previews can only be swapped when the tool clears or applies the old one: have it redo its
                // preview next frame.
                ForceToolUpdate();
                return;
            }

            foreach (Entity old in new[] { m_Definition, m_Definition2, m_KeepDefinition })
            {
                if (old != Entity.Null && EntityManager.Exists(old))
                {
                    EntityManager.DestroyEntity(old);
                }
            }
            DestroyMergeDefinitions();
            m_KeepDefinition = m_Stage == Stage.PlaceNode && m_Pending.KeepJunction ? DefineJunctionKeep(m_Pending) : Entity.Null;
            m_Piece = piece;
            m_Definition = m_Stage == Stage.PlaceNode ? CreateNodeDefinition(m_Pending, m_Pending.NodeCourse) : DefinePieceReplacement(piece);
            m_Definition2 = m_Stage == Stage.PlaceNode && m_Pending.Middle ? CreateNodeDefinition(m_Pending, m_Pending.NodeCourse2) : Entity.Null;
            if (m_Stage == Stage.Piece)
            {
                DefineOutsideMerges(new System.Collections.Generic.List<Entity> { piece }, m_Pending.Replacement.m_Prefab);   // 1.18.0
            }
            m_DefinedFrame = UnityEngine.Time.frameCount;
        }

        /// <summary>
        /// Whether the game would merge the junction away when the node is placed: a node joining just this
        /// segment and one other of the same type (a road drawn in two strokes, or a node left by an earlier
        /// edit). Placing a node gives the segment's ends preview copies marked Regenerate, and the segments
        /// beyond them preview copies too (GenerateNodesSystem.AddConnectedEdges, GenerateEdgesSystem
        /// .DuplicateEdge); NodeReductionSystem then removes a copied node whose two copied segments are alike
        /// (CanMove), joining them. The piece would vanish into the next segment.
        /// </summary>
        private bool IsReducible(Entity junction, Entity segment, Entity prefab)
        {
            Entity other = OtherEdge(junction, segment);
            return other != Entity.Null && EntityManager.HasComponent<PrefabRef>(other) && EntityManager.GetComponentData<PrefabRef>(other).m_Prefab == prefab;
        }

        /// <summary>The other segment at a real node that joins just two, one of them the segment given.</summary>
        private Entity OtherEdge(Entity junction, Entity segment)
        {
            if (junction == Entity.Null || !EntityManager.Exists(junction) || !EntityManager.HasBuffer<ConnectedEdge>(junction) || EntityManager.HasComponent<Temp>(junction))
            {
                return Entity.Null;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(junction, true);
            if (connected.Length != 2)
            {
                return Entity.Null;
            }
            return connected[0].m_Edge == segment ? connected[1].m_Edge : connected[1].m_Edge == segment ? connected[0].m_Edge : Entity.Null;
        }

        /// <summary>
        /// Keeps such a junction: the game's own node upgrade (as NetToolSystem's CreateUpgrade makes it for a
        /// node) with the node's present upgrade flags, so nothing changes, but its preview copy is marked
        /// Upgrade, which NodeReductionSystem.CanMove leaves alone. Once the piece has its new type the
        /// junction joins two types and stays anyway.
        /// </summary>
        private Entity DefineJunctionKeep(Plan plan)
        {
            return DefineJunctionKeep(plan.Junction);
        }

        private Entity DefineJunctionKeep(Entity junction)
        {
            return DefineJunctionKeep(junction, null);
        }

        /// <summary>
        /// As above; <paramref name="moveTo"/>: where the node goes, for a node inside a stretch whose segments are moved
        /// to the cursor's side (1.17.4: kept where it was, it pulled the middle of the stretch back onto the old line).
        /// </summary>
        private Entity DefineJunctionKeep(Entity junction, float3? moveTo)
        {
            if (!EntityManager.Exists(junction) || !EntityManager.HasComponent<Node>(junction) || !EntityManager.HasComponent<PrefabRef>(junction))
            {
                return Entity.Null;
            }
            Node node = EntityManager.GetComponentData<Node>(junction);
            if (moveTo.HasValue)
            {
                node.m_Position = moveTo.Value;
            }
            var point = new CoursePos
            {
                m_Entity = junction,
                m_Position = node.m_Position,
                m_Rotation = node.m_Rotation,
                m_Flags = CoursePosFlags.IsFirst | CoursePosFlags.IsLast,
                m_ParentMesh = -1,
            };
            NetCourse course = new NetCourse
            {
                m_Curve = new Bezier4x3(node.m_Position, node.m_Position, node.m_Position, node.m_Position),
                m_FixedIndex = -1,
                m_StartPosition = point,
                m_EndPosition = point,
            };
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_EndPosition.m_CourseDelta = 1f;
            Upgraded upgraded = EntityManager.HasComponent<Upgraded>(junction) ? EntityManager.GetComponentData<Upgraded>(junction) : default;

            Entity entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, new CreationDefinition
            {
                m_Original = junction,
                m_Prefab = EntityManager.GetComponentData<PrefabRef>(junction).m_Prefab,
                m_Flags = CreationFlags.Align | CreationFlags.SubElevation | CreationFlags.Upgrade,
            });
            EntityManager.AddComponentData(entity, course);
            EntityManager.AddComponentData(entity, upgraded);
            EntityManager.AddComponent<Updated>(entity);
            return entity;
        }

        /// <summary>The new piece between the junction and the placed node (or between the two placed nodes).</summary>
        private bool m_Leveled;

        /// <summary>
        /// Puts a node this tool added back on the road's own height (1.13.19). The game gives a node that splits a
        /// segment the height of the ground there (CourseSplitSystem: FreeHeight, CourseHeightData.SampleCourseHeight),
        /// which under a road is the road's height, give or take: on 2026-12-14 the ground at the split had not been
        /// flattened (a spike under a taper) and the new node stood 2.5 m above the road on raised land, a hump the
        /// user levelled with Network Tools' slope tool. The split segments are cuts of the old one with their ends
        /// moved to the node: the ends go back to the old curve's height there, the node with them.
        /// </summary>
        private void LevelNewNode(float3 split)
        {
            Entity node = Entity.Null;
            using (NativeArray<Entity> nodes = m_RealNodesNear(split))
            {
                foreach (Entity candidate in nodes)
                {
                    node = candidate;
                    break;
                }
            }
            if (node == Entity.Null)
            {
                return;
            }
            Node data = EntityManager.GetComponentData<Node>(node);
            float delta = split.y - data.m_Position.y;
            if (math.abs(delta) < 0.05f)
            {
                return;
            }
            data.m_Position.y = split.y;
            EntityManager.SetComponentData(node, data);
            EntityManager.AddComponent<Updated>(node);
            if (EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                var edges = new System.Collections.Generic.List<Entity>();
                foreach (ConnectedEdge connected in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                {
                    edges.Add(connected.m_Edge);
                }
                foreach (Entity edge in edges)
                {
                    if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Curve>(edge) || EntityManager.HasComponent<Temp>(edge))
                    {
                        continue;
                    }
                    Edge ends = EntityManager.GetComponentData<Edge>(edge);
                    Curve curve = EntityManager.GetComponentData<Curve>(edge);
                    if (ends.m_Start == node)
                    {
                        curve.m_Bezier.a.y = split.y;
                    }
                    if (ends.m_End == node)
                    {
                        curve.m_Bezier.d.y = split.y;
                    }
                    curve.m_Length = MathUtils.Length(curve.m_Bezier);
                    EntityManager.SetComponentData(edge, curve);
                    RoadTaperSystem.MarkUpdatedWithEnds(EntityManager, edge);   // with its far node (1.22.0)
                }
            }
            Mod.Log.Info($"Partial replace: new node {node.Index}:{node.Version} put back on the road's height ({delta:+0.00;-0.00} m): the game had set it from the ground there.");
        }

        /// <summary>Real nodes within 1.5 m (xz) of a position.</summary>
        private NativeArray<Entity> m_RealNodesNear(float3 position)
        {
            var found = new NativeList<Entity>(2, Allocator.Temp);
            using (NativeArray<Entity> nodes = m_RealNodes.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    if (math.distance(EntityManager.GetComponentData<Node>(node).m_Position.xz, position.xz) < 1.5f)
                    {
                        found.Add(node);
                    }
                }
            }
            NativeArray<Entity> result = found.ToArray(Allocator.Temp);
            found.Dispose();
            return result;
        }

        private Entity FindPiece()
        {
            // The preview piece that step 1 applied is the new piece itself (ApplyNetSystem only takes Temp off a
            // created entity). Use it once it is a real segment ending at the new node.
            if (m_ExpectedPiece != Entity.Null)
            {
                return IsPlacedPiece(m_ExpectedPiece) ? m_ExpectedPiece : Entity.Null;
            }

            if (m_Pending.Middle)
            {
                // From the segment's start node to the first new node, then on to the second.
                Entity firstPiece = RealEdgeToward(m_Pending.SegmentStart, m_Pending.Split, out Entity first);
                return firstPiece == Entity.Null ? Entity.Null : RealEdgeToward(first, m_Pending.Split2, out _);
            }

            // Otherwise (the preview piece was not found): the segment at the junction that ends at the new node.
            Entity junction = m_Pending.Junction;
            if (!EntityManager.Exists(junction) || !EntityManager.HasBuffer<ConnectedEdge>(junction))
            {
                return Entity.Null;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(junction, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edge = connected[i].m_Edge;
                // (The segment itself qualifies too, should the split keep it as this piece: it then ends at
                // the new node.)
                if (EntityManager.HasComponent<Temp>(edge) || EntityManager.HasComponent<Deleted>(edge) || !EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Curve>(edge))
                {
                    continue;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(edge);
                Entity other = ends.m_Start == junction ? ends.m_End : ends.m_End == junction ? ends.m_Start : Entity.Null;
                if (other == Entity.Null || EntityManager.HasComponent<Temp>(other) || !EntityManager.HasComponent<Node>(other))
                {
                    continue;
                }
                if (EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != m_Pending.OldPrefab)
                {
                    continue;
                }
                if (math.distance(EntityManager.GetComponentData<Node>(other).m_Position.xz, m_Pending.Split.xz) < 1.5f)
                {
                    return edge;
                }
            }
            return Entity.Null;
        }

        private bool IsPlacedPiece(Entity edge)
        {
            if (!EntityManager.Exists(edge) || EntityManager.HasComponent<Temp>(edge) || EntityManager.HasComponent<Deleted>(edge) || !EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<Curve>(edge))
            {
                return false;
            }
            if (EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != m_Pending.OldPrefab)
            {
                return false;
            }
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            if (m_Pending.Middle)
            {
                return (RealNodeNear(ends.m_Start, m_Pending.Split) && RealNodeNear(ends.m_End, m_Pending.Split2))
                    || (RealNodeNear(ends.m_Start, m_Pending.Split2) && RealNodeNear(ends.m_End, m_Pending.Split));
            }
            return NearSplit(ends.m_Start) || NearSplit(ends.m_End);
        }

        private bool NearSplit(Entity node)
        {
            return RealNodeNear(node, m_Pending.Split);
        }

        private bool RealNodeNear(Entity node, float3 position)
        {
            return NodeNear(node, position, 1.5f) && !EntityManager.HasComponent<Temp>(node);
        }

        /// <summary>A real segment of the old type from a node to a real node near a position, and that node.</summary>
        private Entity RealEdgeToward(Entity node, float3 position, out Entity other)
        {
            return RealEdgeToward(node, position, m_Pending.OldPrefab, out other);
        }

        private Entity RealEdgeToward(Entity node, float3 position, Entity prefab, out Entity other)
        {
            other = Entity.Null;
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
            {
                return Entity.Null;
            }
            DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity edge = connected[i].m_Edge;
                if (EntityManager.HasComponent<Temp>(edge) || EntityManager.HasComponent<Deleted>(edge) || !EntityManager.HasComponent<Edge>(edge)
                    || EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != prefab)
                {
                    continue;
                }
                Edge ends = EntityManager.GetComponentData<Edge>(edge);
                Entity far = ends.m_Start == node ? ends.m_End : ends.m_End == node ? ends.m_Start : Entity.Null;
                if (RealNodeNear(far, position))
                {
                    other = far;
                    return edge;
                }
            }
            return Entity.Null;
        }

        /// <summary>
        /// Step 1's preview piece: created (no original), of the segment's type, from the junction's preview
        /// copy to the preview node at the split.
        /// </summary>
        private Entity FindPreviewPiece()
        {
            using (NativeArray<Entity> edges = m_TempEdges.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity edge in edges)
                {
                    if (EntityManager.GetComponentData<Temp>(edge).m_Original != Entity.Null || EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab != m_Pending.OldPrefab)
                    {
                        continue;
                    }
                    if (IsPreviewPiece(EntityManager.GetComponentData<Edge>(edge), m_Pending))
                    {
                        return edge;
                    }
                }
            }
            return Entity.Null;
        }

        /// <summary>For the log when the new piece does not turn up.</summary>
        private string DescribePieceSearch()
        {
            var text = new System.Text.StringBuilder();
            Entity piece = m_ExpectedPiece;
            if (piece == Entity.Null)
            {
                text.Append("preview piece not found");
            }
            else
            {
                text.Append($"piece {piece.Index}:{piece.Version}");
                if (!EntityManager.Exists(piece))
                {
                    text.Append(" gone");
                }
                else
                {
                    text.Append(EntityManager.HasComponent<Temp>(piece) ? " temp" : string.Empty);
                    text.Append(EntityManager.HasComponent<Deleted>(piece) ? " deleted" : string.Empty);
                    if (EntityManager.HasComponent<Edge>(piece))
                    {
                        Edge ends = EntityManager.GetComponentData<Edge>(piece);
                        text.Append($" nodes {ends.m_Start.Index}/{ends.m_End.Index}, near split: {NearSplit(ends.m_Start)}/{NearSplit(ends.m_End)}");
                    }
                    if (EntityManager.HasComponent<PrefabRef>(piece))
                    {
                        text.Append(EntityManager.GetComponentData<PrefabRef>(piece).m_Prefab == m_Pending.OldPrefab ? ", same type" : ", other type");
                    }
                }
            }
            Entity junction = m_Pending.Middle ? m_Pending.SegmentStart : m_Pending.Junction;
            text.Append($"; {(m_Pending.Middle ? "segment start" : "junction")} {junction.Index}:{junction.Version}");
            if (EntityManager.Exists(junction) && EntityManager.HasBuffer<ConnectedEdge>(junction))
            {
                text.Append(EntityManager.HasComponent<Deleted>(junction) ? " deleted" : string.Empty);
                DynamicBuffer<ConnectedEdge> connected = EntityManager.GetBuffer<ConnectedEdge>(junction, true);
                text.Append(" edges");
                for (int i = 0; i < connected.Length; i++)
                {
                    Entity edge = connected[i].m_Edge;
                    text.Append($" {edge.Index}:{edge.Version}");
                    if (EntityManager.HasComponent<Edge>(edge))
                    {
                        Edge ends = EntityManager.GetComponentData<Edge>(edge);
                        Entity other = ends.m_Start == junction ? ends.m_End : ends.m_Start;
                        if (EntityManager.HasComponent<Node>(other))
                        {
                            text.Append($"(to {math.distance(EntityManager.GetComponentData<Node>(other).m_Position.xz, m_Pending.Split.xz):F1} m from the split, {(EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab == m_Pending.OldPrefab ? "same" : "other")} type)");
                        }
                    }
                }
            }
            else
            {
                text.Append(" gone");
            }
            return text.ToString();
        }

        /// <summary>The game's whole-segment replacement of the piece, as the road tool made it for the segment.</summary>
        private Entity DefinePieceReplacement(Entity piece)
        {
            Edge ends = EntityManager.GetComponentData<Edge>(piece);
            Curve curve = EntityManager.GetComponentData<Curve>(piece);

            // The piece runs the same way as the segment did; the course runs against it when the plan is reversed
            // (as the tool's course for the segment did, or by the mirror button: see RewriteDefinitions), and the
            // Invert flag of the definition says the same. When the mirror button turned it round, the course's
            // end marks change places too, as NetToolSystem.InvertCourse does for a mirrored click.
            bool reversed = m_Pending.Reversed;
            bool toolReversed = m_Pending.Course.m_StartPosition.m_Entity == m_Pending.SegmentEnd;
            Bezier4x3 bezier = reversed ? MathUtils.Invert(curve.m_Bezier) : curve.m_Bezier;

            NetCourse course = m_Pending.Course;
            course.m_Curve = bezier;
            course.m_Length = curve.m_Length;
            course.m_FixedIndex = -1;
            if (reversed != toolReversed)
            {
                (course.m_StartPosition.m_Flags, course.m_EndPosition.m_Flags) = (course.m_EndPosition.m_Flags, course.m_StartPosition.m_Flags);
            }
            course.m_StartPosition.m_Entity = reversed ? ends.m_End : ends.m_Start;
            course.m_StartPosition.m_Position = bezier.a;
            course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(bezier));
            course.m_StartPosition.m_CourseDelta = 0f;
            course.m_EndPosition.m_Entity = reversed ? ends.m_Start : ends.m_End;
            course.m_EndPosition.m_Position = bezier.d;
            course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(bezier));
            course.m_EndPosition.m_CourseDelta = 1f;
            // No elevation at the ends, as the game's whole-segment replacement has none (NetToolSystem.CreateReplacement;
            // the new segment takes the old one's Elevation, GenerateEdgesSystem). 1.13.22 gave the nodes' elevations:
            // at an elevated node the game then also takes in the roads under it (GenerateNodesSystem
            // .AddEdgesForLocalConnectOrAttachment), which it never does for a replacement (1.13.25, after the game
            // crashed applying a replacement on a ramp, 2026-12-14).
            course.m_StartPosition.m_Elevation = float2.zero;
            course.m_EndPosition.m_Elevation = float2.zero;

            CreationDefinition definition = m_Pending.Replacement;
            definition.m_Original = piece;

            // 1.15.2: to the cursor's side, as the game's whole-segment replacement (CursorOffset). The move was measured
            // along the segment's curve, which the piece follows; the course runs against it when reversed.
            float offset = CursorOffset(piece, definition.m_Prefab, m_Pending.Move) * (reversed ? -1f : 1f);
            if (offset != 0f)
            {
                course = OffsetCourse(course, offset);
                Mod.Detail($"Partial replace, piece {piece.Index}:{piece.Version}: moved {offset:F2} m to the right of its course (the cursor's side).");
            }

            Entity entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, definition);
            EntityManager.AddComponentData(entity, course);
            EntityManager.AddComponent<Updated>(entity);
            if (m_Pending.HasColor)
            {
                EntityManager.AddComponentData(entity, m_Pending.Color);
            }
            return entity;
        }

        // ---------------------------------------------------------------- ToolUpdate, after NetToolSystem

        /// <summary>Sees the click, and applies each step once its preview is shown.</summary>
        public void AfterToolUpdate()
        {
            ReportPathNodesMoved();
            ReportOutsideMerges();
            ApplyMode mode = m_NetTool.applyMode;

            if (m_PendingPath != null)
            {
                AfterToolUpdatePath(mode);
                return;
            }
            if (!m_Pending.Valid && m_ShownPath != null)
            {
                ClickOnPath(mode);
                return;
            }
            if (!m_Pending.Valid)
            {
                if (mode != ApplyMode.Apply || m_ToolSystem.activeTool != m_NetTool)
                {
                    return;
                }
                if (!m_Shown.Valid)
                {
                    // Any other click of the road tool: the same crash would follow (1.13.28).
                    BlockClickOnMissing("click not applied");
                    return;
                }
                if (m_Shown.Swapped)
                {
                    // The preview shows the result, which is not what the game should build: drop it and apply
                    // the node placement first.
                    if (!SetApplyMode(ApplyMode.Clear))
                    {
                        return;
                    }
                    NoteOverflows();   // 1.18.0: read from the preview before it goes
                    StartPending(Stage.PlaceNode);
                    Report(m_Pending.Segment, "clicked; placing the node", true);
                }
                else if (s_SetApplyMode != null && SplitsShown(m_Shown))
                {
                    if (BlockClickOnMissing($"segment {m_Shown.Segment.Index}:{m_Shown.Segment.Version}: click not applied"))
                    {
                        return;
                    }
                    NoteOverflows();
                    StartPending(Stage.Piece);   // this click places the node
                    m_ExpectedPiece = FindPreviewPiece();
                    Report(m_Pending.Segment, "node placed; replacing the piece next to it", true);
                }
                else if (SetApplyMode(ApplyMode.Clear))
                {
                    // Neither the result nor the split shows (1.13.10): the game would apply what the preview has,
                    // the node placement alone, and nothing more would follow (2026-12-14: clicks by short segments
                    // next to a tapered junction only added nodes). Nothing is built; the reason is logged.
                    Mod.Log.Warn($"Partial replace, segment {m_Shown.Segment.Index}:{m_Shown.Segment.Version}: click not applied, the preview does not show the split ({DescribePreviewSearch(m_Shown)})");
                }
                return;
            }

            if (!Active || !IsReplaceMode())
            {
                return;   // OnUpdate cancels
            }
            if (mode == ApplyMode.Apply)
            {
                // A click while a step was being prepared: the game applies what is shown, which is that step
                // (the tool's own definitions are kept out meanwhile).
                if (BlockClickOnMissing($"segment {m_Pending.Segment.Index}:{m_Pending.Segment.Version}: click during step {(m_Stage == Stage.PlaceNode ? 1 : 2)} not applied"))
                {
                    return;
                }
                if (m_Stage == Stage.PlaceNode)
                {
                    Entity previewPiece = FindPreviewPiece();
                    NextStage();
                    m_ExpectedPiece = previewPiece;
                    Report(m_Pending.Segment, "node placed by a click; replacing the piece next to it", true);
                }
                else
                {
                    Report(m_Pending.Segment, $"piece {m_Piece.Index}:{m_Piece.Version} replaced by a click", true);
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
                if (RetryStep2(m_Pending.Segment))
                {
                    return;
                }
                Cancel((m_Stage == Stage.PlaceNode
                    ? "the node placement shows an error; nothing was changed"
                    : "the piece's replacement shows an error (cost, overlap, ...); the node stays, replace the piece by hand") + $" [{DescribeErrors()}]");
                return;
            }
            bool shown = m_Stage == Stage.PlaceNode ? SplitsShown(m_Pending) : HasTempOf(m_Piece);
            if (!shown)
            {
                m_DefinedFrame = -1;   // not shown: define it again
                return;
            }
            if (HoldOnMissing($"segment {m_Pending.Segment.Index}:{m_Pending.Segment.Version}: step {(m_Stage == Stage.PlaceNode ? 1 : 2)} held"))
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
                Entity previewPiece = FindPreviewPiece();
                NextStage();
                m_ExpectedPiece = previewPiece;
                Report(m_Pending.Segment, $"node placed; replacing the piece next to it{(previewPiece == Entity.Null ? " (preview piece not found)" : string.Empty)}", true);
            }
            else
            {
                Report(m_Pending.Segment, $"piece {m_Piece.Index}:{m_Piece.Version} replaced", true);
                if (EntityManager.Exists(m_Piece) && EntityManager.HasComponent<Edge>(m_Piece))
                {
                    // Diagnostics (1.17.8): the shape once settled, as for a stretch (DumpPathShape).
                    Edge pieceEnds = EntityManager.GetComponentData<Edge>(m_Piece);
                    m_PathDumpNodes.Clear();
                    m_PathDumpNodes.Add(pieceEnds.m_Start);
                    m_PathDumpNodes.Add(pieceEnds.m_End);
                    m_PathShapeDumpFrame = UnityEngine.Time.frameCount + 45;
                }
                ArmMergeReport();
                ClearPending();
                ForceToolUpdate();   // the tool's preview is redone from the new roads next frame
            }
        }

        private void StartPending(Stage stage)
        {
            m_Pending = m_Shown;
            m_Shown = default;
            m_Stage = stage;
            m_PendingFrames = 0;
            m_Definition = Entity.Null;
            m_Definition2 = Entity.Null;
            m_KeepDefinition = Entity.Null;
            m_DefinedFrame = -1;
            m_Piece = Entity.Null;
            m_ExpectedPiece = Entity.Null;
            m_HoverMark = default;
            m_Leveled = false;
            m_Step2From = -1;
            m_Step2Retries = 0;
        }

        private void NextStage()
        {
            m_Stage = Stage.Piece;
            m_PendingFrames = 0;
            m_Step2From = UnityEngine.Time.frameCount + Step2Delay;
            m_Step2Retries = 0;
            m_PathDefinitions.Clear();   // (applied: the tool removes them)
            m_MergeDefinitions.Clear();
            m_PathChain.Clear();
            m_Definition = Entity.Null;
            m_Definition2 = Entity.Null;
            m_KeepDefinition = Entity.Null;
            m_DefinedFrame = -1;
            m_Piece = Entity.Null;
        }

        private bool IsMouseHeld()
        {
            try
            {
                return s_ToolState?.GetValue(m_NetTool)?.ToString() == "Applying";
            }
            catch
            {
                return false;
            }
        }

        private bool TempNodeAt(float3 position)
        {
            using (NativeArray<Node> nodes = m_TempNodes.ToComponentDataArray<Node>(Allocator.Temp))
            {
                foreach (Node node in nodes)
                {
                    if (math.distance(node.m_Position.xz, position.xz) < 1f)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private bool HasTempOf(Entity original)
        {
            using (NativeArray<Temp> temps = m_TempEdges.ToComponentDataArray<Temp>(Allocator.Temp))
            {
                foreach (Temp temp in temps)
                {
                    if (temp.m_Original == original)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 1.13.28: whether the preview holds a node or segment whose original no longer exists. ApplyNetSystem
        /// writes to the original of every preview node and segment (SetComponent&lt;Node&gt;, AddComponent&lt;Deleted&gt;,
        /// ...) without checking that it is still there (it does for lanes), and the command buffer's playback in
        /// ToolOutputBarrier then crashes the game. That happened on 2026-12-14 20:06 and 2026-12-16 13:15, both
        /// right after step 2 of a two-segment drag on elevated roads was applied (the dump of the second:
        /// SetComponent&lt;Node&gt;, type index 290, to an entity that was gone). What it was is logged, to find out how
        /// the preview came to hold it.
        /// </summary>
        private bool MissingOriginal(out string detail)
        {
            detail = null;
            if (m_NetTemps.IsEmptyIgnoreFilter)
            {
                return false;
            }
            int count = 0;
            int total;
            var text = new System.Text.StringBuilder();
            using (NativeArray<Entity> entities = m_NetTemps.ToEntityArray(Allocator.Temp))
            using (NativeArray<Temp> temps = m_NetTemps.ToComponentDataArray<Temp>(Allocator.Temp))
            {
                total = temps.Length;
                for (int i = 0; i < temps.Length; i++)
                {
                    Entity original = temps[i].m_Original;
                    if (original == Entity.Null || EntityManager.Exists(original) || ++count > 4)
                    {
                        continue;
                    }
                    Entity entity = entities[i];
                    bool node = EntityManager.HasComponent<Node>(entity);
                    text.Append(count == 1 ? string.Empty : "; ");
                    text.Append($"{(node ? "node" : "segment")} {entity.Index}:{entity.Version} [{temps[i].m_Flags}]{(EntityManager.HasComponent<Deleted>(entity) ? " deleted" : string.Empty)}, original {original.Index}:{original.Version} gone");
                    if (node)
                    {
                        float3 p = EntityManager.GetComponentData<Node>(entity).m_Position;
                        text.Append($", at ({p.x:0.0}, {p.y:0.0}, {p.z:0.0})");
                    }
                    else if (EntityManager.HasComponent<Edge>(entity))
                    {
                        Edge ends = EntityManager.GetComponentData<Edge>(entity);
                        text.Append($", nodes {ends.m_Start.Index}:{ends.m_Start.Version} {ends.m_End.Index}:{ends.m_End.Version}");
                    }
                }
            }
            if (count == 0)
            {
                return false;
            }
            detail = $"{count} of its {total} nodes and segments with an original that no longer exists ({text}{(count > 4 ? "; ..." : string.Empty)})";
            return true;
        }

        private void ReportMissing(string what, string detail)
        {
            string plan = m_PendingPath != null ? $" Stretch: {DescribePathSearch(m_PendingPath)}." : m_Pending.Valid ? $" Piece: {DescribePieceSearch()}." : string.Empty;
            string text = $"Partial replace: {what}: the preview holds {detail}. The game would crash applying it (ApplyNetSystem writes to each original without checking it is there); the preview is made again.{plan}";
            if (text == m_LastMissing)
            {
                return;
            }
            m_LastMissing = text;
            Mod.Log.Warn(text);
        }

        /// <summary>A click (Apply) on a preview with a missing original is turned into a clear (1.13.28).</summary>
        private bool BlockClickOnMissing(string what)
        {
            if (!MissingOriginal(out string detail) || !SetApplyMode(ApplyMode.Clear))
            {
                return false;
            }
            ReportMissing(what, detail);
            m_DefinedFrame = -1;
            ForceToolUpdate();
            return true;
        }

        /// <summary>Before this mod applies a step: a preview with a missing original is defined again instead (1.13.28).</summary>
        private bool HoldOnMissing(string what)
        {
            if (!MissingOriginal(out string detail))
            {
                return false;
            }
            ReportMissing(what, detail);
            m_DefinedFrame = -1;
            ForceToolUpdate();
            return true;
        }

        /// <summary>What shows an error in the preview, and which (1.15.3: for the log when a step is not applied).</summary>
        private string DescribeErrors()
        {
            var text = new System.Text.StringBuilder();
            try
            {
                using (NativeArray<Entity> errors = m_Errors.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < errors.Length && i < 8; i++)
                    {
                        Entity entity = errors[i];
                        if (text.Length > 0)
                        {
                            text.Append("; ");
                        }
                        string kind = EntityManager.HasComponent<Edge>(entity) ? "segment" : EntityManager.HasComponent<Node>(entity) ? "node" : "object";
                        text.Append($"{kind} {entity.Index}:{entity.Version}");
                        if (EntityManager.HasComponent<Temp>(entity))
                        {
                            Entity original = EntityManager.GetComponentData<Temp>(entity).m_Original;
                            text.Append($" (preview of {original.Index}:{original.Version}, {EntityManager.GetComponentData<Temp>(entity).m_Flags})");
                        }
                        if (EntityManager.HasComponent<PrefabRef>(entity))
                        {
                            text.Append($" {PrefabName(EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab)}");
                        }
                        if (EntityManager.HasBuffer<Game.Notifications.IconElement>(entity))
                        {
                            foreach (Game.Notifications.IconElement icon in EntityManager.GetBuffer<Game.Notifications.IconElement>(entity, true))
                            {
                                if (EntityManager.Exists(icon.m_Icon) && EntityManager.HasComponent<PrefabRef>(icon.m_Icon))
                                {
                                    Entity iconPrefab = EntityManager.GetComponentData<PrefabRef>(icon.m_Icon).m_Prefab;
                                    if (EntityManager.HasComponent<ToolErrorData>(iconPrefab))
                                    {
                                        text.Append($" {EntityManager.GetComponentData<ToolErrorData>(iconPrefab).m_Error}");
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (System.Exception e)
            {
                text.Append($" (could not list: {e.Message})");
            }
            return text.ToString();
        }

        /// <summary>
        /// Step 2's preview shows an error: drops it and defines it again a little later, up to Step2Retries times (1.15.4).
        /// False for step 1, and once the retries are used up.
        /// </summary>
        private bool RetryStep2(Entity segment)
        {
            if (m_Stage != Stage.Piece || m_Step2Retries >= Step2Retries)
            {
                return false;
            }
            m_Step2Retries++;
            Report(segment, $"step 2 shows an error; defined again in {Step2Delay} frames ({m_Step2Retries}/{Step2Retries}) [{DescribeErrors()}]", true);
            foreach (Entity old in new[] { m_Definition, m_Definition2, m_KeepDefinition })
            {
                if (old != Entity.Null && EntityManager.Exists(old))
                {
                    EntityManager.DestroyEntity(old);
                }
            }
            m_Definition = Entity.Null;
            m_Definition2 = Entity.Null;
            m_KeepDefinition = Entity.Null;
            foreach (Entity old in m_PathDefinitions)
            {
                if (old != Entity.Null && EntityManager.Exists(old))
                {
                    EntityManager.DestroyEntity(old);
                }
            }
            m_PathDefinitions.Clear();
            DestroyMergeDefinitions();
            m_DefinedFrame = -1;
            m_Step2From = UnityEngine.Time.frameCount + Step2Delay;
            m_PendingFrames = 0;
            ForceToolUpdate();   // the erroneous preview is cleared
            return true;
        }

        private void Cancel(string why)
        {
            Report(m_PendingPath != null ? m_PendingPath.A.Segment : m_Pending.Segment, why, true);
            ClearPending();
            ForceToolUpdate();
        }

        private void ClearPending()
        {
            m_Pending = default;
            m_PendingPath = null;
            m_PathDefinitions.Clear();
            m_MergeDefinitions.Clear();   // (applied: the tool removes them)
            m_Overflows.Clear();
            m_PathChain.Clear();
            m_Stage = Stage.None;
            m_PendingFrames = 0;
            m_Definition = Entity.Null;
            m_Definition2 = Entity.Null;
            m_KeepDefinition = Entity.Null;
            m_DefinedFrame = -1;
            m_Piece = Entity.Null;
            m_ExpectedPiece = Entity.Null;
            m_Leveled = false;
        }

        // ---------------------------------------------------------------- overlay

        private static readonly UnityEngine.Color s_BandFill = new UnityEngine.Color(0.35f, 0.8f, 1f, 0.15f);
        private static readonly UnityEngine.Color s_BandOutline = new UnityEngine.Color(0.6f, 0.92f, 1f, 0.95f);

        /// <summary>Outlines the stretch that will be replaced, with a mark where the node goes.</summary>
        private void DrawBand(Plan plan)
        {
            if (!plan.Valid)
            {
                return;
            }
            try
            {
                OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle dependencies);
                dependencies.Complete();
                // On an elevated road at the road's height, not on the ground under it (1.13.24).
                OverlayRenderSystem.StyleFlags style = OverlayHeight.Style(m_TerrainSystem, plan.Band);
                buffer.DrawCurve(s_BandOutline, s_BandFill, 0.5f, style, OverlayHeight.Place(plan.Band, style), plan.Width, new float2(0f, 0f));
                DrawMark(buffer, plan.Band, plan.Split, plan.Width, style);
                if (plan.Middle)
                {
                    DrawMark(buffer, plan.Band, plan.Split2, plan.Width, style);
                }
            }
            catch (System.Exception e)
            {
                Report(plan.Segment, $"overlay failed: {e.Message}", true);
            }
        }

        /// <summary>A line across the band where a node goes.</summary>
        private static void DrawMark(OverlayRenderSystem.Buffer buffer, Bezier4x3 band, float3 at, float width, OverlayRenderSystem.StyleFlags style)
        {
            float3 tangent = MathUtils.Tangent(band, math.distancesq(band.a.xz, at.xz) < math.distancesq(band.d.xz, at.xz) ? 0f : 1f);
            DrawLineAcross(buffer, at, tangent, width, style);
        }

        private static void DrawLineAcross(OverlayRenderSystem.Buffer buffer, float3 at, float3 tangent, float width, OverlayRenderSystem.StyleFlags style)
        {
            float2 across = math.normalizesafe(new float2(-tangent.z, tangent.x)) * (width * 0.5f + 1.5f);
            var mark = new Line3.Segment(at - new float3(across.x, 0f, across.y), at + new float3(across.x, 0f, across.y));
            buffer.DrawLine(s_BandOutline, s_BandOutline, 0f, style, OverlayHeight.Place(mark, style), 1f, new float2(1f, 1f));
        }

        /// <summary>Drag mode, before the drag: a line across the road where the stretch would start.</summary>
        private void DrawMark(float3 at, float3 tangent, float width)
        {
            try
            {
                OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle dependencies);
                dependencies.Complete();
                DrawLineAcross(buffer, at, tangent, width, OverlayHeight.IsAbove(m_TerrainSystem, at) ? 0 : OverlayRenderSystem.StyleFlags.Projected);
            }
            catch (System.Exception e)
            {
                Report(Entity.Null, $"overlay failed: {e.Message}", true);
            }
        }
    }

    /// <summary>Runs right after the road tool, before the game applies or clears its preview.</summary>
    public class PartialReplaceApplySystem : GameSystemBase
    {
        private PartialReplaceSystem m_Partial;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Partial = World.GetOrCreateSystemManaged<PartialReplaceSystem>();
        }

        protected override void OnUpdate()
        {
            m_Partial.AfterToolUpdate();
        }
    }

    /// <summary>Start of Modification2B: gives the preview piece the new road type.</summary>
    public class PartialReplacePreviewSystem : GameSystemBase
    {
        private PartialReplaceSystem m_Partial;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Partial = World.GetOrCreateSystemManaged<PartialReplaceSystem>();
        }

        protected override void OnUpdate()
        {
            m_Partial.ShowResultInPreview();
        }
    }

    /// <summary>After CostSystem: shows the replacement's cost for the preview piece.</summary>
    public class PartialReplaceCostSystem : GameSystemBase
    {
        private PartialReplaceSystem m_Partial;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Partial = World.GetOrCreateSystemManaged<PartialReplaceSystem>();
        }

        protected override void OnUpdate()
        {
            m_Partial.ShowResultCost();
        }
    }
}
