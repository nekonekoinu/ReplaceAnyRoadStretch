using System;
using System.Collections.Generic;
using System.Reflection;

using Colossal.Mathematics;

using Game;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;

using Unity.Entities;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// After an edit has been settled, redraws the terrain's detail cascades around the camera once, the way the
    /// game does when the camera moves far: their ranges are set back to zero (their state before the first
    /// frame), and TerrainSystem.UpdateCascades re-centres them and renders them whole (heightMapSliceUpdated,
    /// viewport 0..1), with the lane list built at the last road change.
    ///
    /// Why (2026-12-12/14): the brown patches on half of a tapered junction were the terrain left at its old
    /// height above the new road surface. Settling once redraws only the part TerrainSystem takes from the
    /// updated roads' bounds, and the patch stayed; moving the camera far away and back made it go, which is
    /// this full redraw of the detail cascades. 1.12.1 hid it by settling over and over (forever, at some
    /// junctions: the slowdown fixed in 1.12.2). Loading a city renders everything, so loaded cities are fine.
    ///
    /// Runs at ModificationEnd (UpdateAt), so before TerrainSystem (UpdateAfter ModificationEnd) in the same
    /// frame: nothing reads the zeroed ranges in between.
    /// </summary>
    public class TerrainRefreshSystem : GameSystemBase
    {
        private const int DelayFrames = 15;      // after the last taper, so the redraw sees the final shapes
        private const int MaxWaitFrames = 300;   // ... but never later than this after the settling

        private const float MinInterval = 2f;   // seconds between two redraws, should junctions be reshaped again and again

        private static bool s_Reshaped;
        private static readonly HashSet<Entity> s_ReshapedNodes = new HashSet<Entity>();

        // ---- spike check (1.13.9) ----
        private const int CheckFrames = 90;          // after the last reshape: the terrain has been redrawn and read back
        private const float SpikeHeight = 1.5f;      // metres of terrain above the road surface that are not right
        private const float MinResetInterval = 30f;  // seconds between two whole redraws
        private FieldInfo m_CascadeResetField;
        private readonly List<Entity> m_CheckNodes = new List<Entity>();
        private int m_CheckFrame = -1;
        private float m_LastReset = float.MinValue;

        private TerrainSystem m_TerrainSystem;
        private RoadTaperSystem m_TaperSystem;
        private FieldInfo m_CascadeRangesField;
        private bool m_Warned;
        private int m_RequestFrame = -1;
        private float m_LastRedraw = float.MinValue;

        /// <summary>
        /// A real junction was tapered again outside a whole-city rebuild, whatever made the game rebuild it: an edit,
        /// or another mod updating the junction (1.13.7: on 2026-12-14 selecting a tapered junction with Traffic's
        /// tool had it rebuilt, and tapered again; only settling after an edit asked for a redraw until then).
        /// </summary>
        internal static void JunctionReshaped(Entity node)
        {
            s_Reshaped = true;
            s_ReshapedNodes.Add(node);
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            m_TerrainSystem = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_CascadeRangesField = typeof(TerrainSystem).GetField("m_CascadeRanges", BindingFlags.NonPublic | BindingFlags.Instance);
            if (m_CascadeRangesField == null || m_CascadeRangesField.FieldType != typeof(float4[]))
            {
                m_CascadeRangesField = null;
                Mod.Log.Warn("TerrainSystem.m_CascadeRanges not found: the terrain around edited junctions is not redrawn (move the camera far and back if a brown patch shows).");
            }
            m_CascadeResetField = typeof(TerrainSystem).GetField("m_CascadeReset", BindingFlags.NonPublic | BindingFlags.Instance);
            if (m_CascadeResetField != null && m_CascadeResetField.FieldType != typeof(bool))
            {
                m_CascadeResetField = null;
            }
        }

        /// <summary>Called by TaperSettleSystem after it has settled junctions.</summary>
        internal void Request()
        {
            if (m_RequestFrame < 0)
            {
                m_RequestFrame = UnityEngine.Time.frameCount;
            }
        }

        protected override void OnUpdate()
        {
            LoadCheck();
            Recheck();
            if (s_Reshaped)
            {
                s_Reshaped = false;
                Request();
                foreach (Entity node in s_ReshapedNodes)
                {
                    if (!m_CheckNodes.Contains(node))
                    {
                        m_CheckNodes.Add(node);
                    }
                }
                s_ReshapedNodes.Clear();
                // From the first reshape on, not the last (1.13.14): a junction reshaped every frame (a loop with
                // the ground, see TaperGeometry.Bridge) put the check off for good, and its spike went unseen.
                if (m_CheckFrame < 0)
                {
                    m_CheckFrame = UnityEngine.Time.frameCount + CheckFrames;
                }
            }
            if (m_CheckFrame >= 0 && UnityEngine.Time.frameCount >= m_CheckFrame)
            {
                m_CheckFrame = -1;
                CheckSpikes();
                m_CheckNodes.Clear();
            }
            if (m_RequestFrame < 0)
            {
                return;
            }
            int now = UnityEngine.Time.frameCount;
            int due = math.max(m_RequestFrame, m_TaperSystem.LastTaperFrame) + DelayFrames;
            if (now < due && now < m_RequestFrame + MaxWaitFrames)
            {
                return;
            }
            if (UnityEngine.Time.realtimeSinceStartup - m_LastRedraw < MinInterval)
            {
                return;   // the request stays: redrawn once the interval is over
            }
            m_RequestFrame = -1;
            m_LastRedraw = UnityEngine.Time.realtimeSinceStartup;
            if (m_CascadeRangesField == null || m_TerrainSystem.freezeCascadeUpdates)
            {
                return;
            }
            try
            {
                float4[] ranges = (float4[])m_CascadeRangesField.GetValue(m_TerrainSystem);
                int baseLod = TerrainSystem.baseLod;
                if (ranges == null || ranges.Length < 4 || baseLod < 0 || baseLod >= ranges.Length - 1)
                {
                    return;
                }
                for (int i = baseLod + 1; i < ranges.Length; i++)
                {
                    ranges[i] = float4.zero;
                }
                Mod.Detail($"Terrain detail around the camera redrawn after junctions were reshaped (cascades {baseLod + 1}..{ranges.Length - 1}).");
            }
            catch (Exception e)
            {
                if (!m_Warned)
                {
                    m_Warned = true;
                    Mod.Log.Warn($"Redrawing the terrain detail failed: {e.Message}");
                }
            }
        }

        /// <summary>
        /// The terrain under the junctions just reshaped, read back from the GPU (TerrainSystem.GetHeightData, the
        /// whole-map heightmap), compared with their node pieces (1.13.9). On 2026-12-14 the terrain under a tapered
        /// junction rose in sharp peaks above the road. 1.13.16: the peak stayed through a whole redraw and through
        /// loading, and with the road removed the ground there is flat (the user, on raised ground where a flat road
        /// cuts through): it is drawn from the junction's shape. TerrainSystem (AddSegment) narrows the ground a
        /// road piece flattens by the composition's TerrainComposition.m_WidthOffset, dividing by the distance
        /// between the piece's left and right curves at each control point: where a reshaped node piece pinches,
        /// that blows up. Now, per junction: a peak is first answered with a whole redraw; if it is still there,
        /// the junction is left with the game's own shape; if then it has gone, so be it (the taper's shape was the
        /// cause), and if not, the taper is put back (it was not). The shape of each peaking junction is logged.
        /// </summary>
        private readonly Dictionary<Entity, int> m_SpikeStage = new Dictionary<Entity, int>();   // 1 redrawn, 2 left untapered, 3 done
        private readonly HashSet<Entity> m_Dumped = new HashSet<Entity>();
        private int m_LoadCheckFrame = -1;
        private const int LoadCheckFrames = 300;

        protected override void OnGameLoaded(Colossal.Serialization.Entities.Context serializationContext)
        {
            base.OnGameLoaded(serializationContext);
            m_SpikeStage.Clear();
            m_Dumped.Clear();
            m_CheckNodes.Clear();
            m_CheckFrame = -1;
            m_LoadCheckFrame = UnityEngine.Time.frameCount + LoadCheckFrames;
        }

        /// <summary>Loaded cities: every tapered junction is checked once, a while after loading.</summary>
        private void LoadCheck()
        {
            if (m_LoadCheckFrame < 0 || UnityEngine.Time.frameCount < m_LoadCheckFrame)
            {
                return;
            }
            m_LoadCheckFrame = -1;
            var nodes = new List<Entity>();
            m_TaperSystem.CollectRealJunctions(nodes);
            foreach (Entity node in nodes)
            {
                if (!m_CheckNodes.Contains(node))
                {
                    m_CheckNodes.Add(node);
                }
            }
            if (m_CheckFrame < 0)
            {
                m_CheckFrame = UnityEngine.Time.frameCount;
            }
            Mod.Detail($"Terrain check after loading: {nodes.Count} tapered junction(s).");
        }

        /// <summary>The node pieces of a two-segment node, as the game (or the taper) left them.</summary>
        private bool TryGetPieces(Entity node, out EdgeNodeGeometry a, out EdgeNodeGeometry b, out Entity edgeA, out Entity edgeB)
        {
            a = default;
            b = default;
            edgeA = Entity.Null;
            edgeB = Entity.Null;
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node))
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
                if (!EntityManager.HasComponent<Edge>(edge) || !EntityManager.HasComponent<StartNodeGeometry>(edge) || !EntityManager.HasComponent<EndNodeGeometry>(edge))
                {
                    return false;
                }
                bool atStart = EntityManager.GetComponentData<Edge>(edge).m_Start == node;
                EdgeNodeGeometry piece = atStart ? EntityManager.GetComponentData<StartNodeGeometry>(edge).m_Geometry : EntityManager.GetComponentData<EndNodeGeometry>(edge).m_Geometry;
                if (i == 0)
                {
                    a = piece;
                    edgeA = edge;
                }
                else
                {
                    b = piece;
                    edgeB = edge;
                }
            }
            return true;
        }

        private float WorstAbove(ref TerrainHeightData heights, EdgeNodeGeometry a, EdgeNodeGeometry b, out float3 at)
        {
            float worst = 0f;
            at = default;
            foreach (EdgeNodeGeometry piece in new[] { a, b })
            {
                foreach (Segment half in new[] { piece.m_Left, piece.m_Right })
                {
                    for (int i = 1; i <= 5; i++)
                    {
                        float t = i / 6f;
                        float3 left = MathUtils.Position(half.m_Left, t);
                        float3 right = MathUtils.Position(half.m_Right, t);
                        for (int j = 1; j <= 3; j++)
                        {
                            float3 p = math.lerp(left, right, j / 4f);
                            float above = TerrainUtils.SampleHeight(ref heights, p) - p.y;
                            if (above > worst)
                            {
                                worst = above;
                                at = p;
                            }
                        }
                    }
                }
            }
            return worst;
        }

        private void CheckSpikes()
        {
            if (m_CheckNodes.Count == 0 || m_TerrainSystem.freezeCascadeUpdates)
            {
                return;
            }
            TerrainHeightData heights = m_TerrainSystem.GetHeightData();
            if (!heights.isCreated)
            {
                return;
            }
            float worstAll = 0f;
            Entity worstNode = Entity.Null;
            bool redraw = false;
            var recheck = new List<Entity>();
            foreach (Entity node in m_CheckNodes)
            {
                if (!TryGetPieces(node, out EdgeNodeGeometry a, out EdgeNodeGeometry b, out Entity edgeA, out Entity edgeB))
                {
                    continue;
                }
                float worst = WorstAbove(ref heights, a, b, out float3 at);
                if (worst > worstAll)
                {
                    worstAll = worst;
                    worstNode = node;
                }
                m_SpikeStage.TryGetValue(node, out int stage);
                string where = $"junction {node.Index}:{node.Version} at ({at.x:F0}, {at.z:F0})";
                if (worst <= SpikeHeight)
                {
                    if (stage == 1)
                    {
                        Mod.Detail($"Terrain at {where} is flat again after the whole redraw ({worst:F2} m).");
                        m_SpikeStage[node] = 3;
                    }
                    else if (stage == 2)
                    {
                        Mod.Log.Warn($"Terrain at {where} is flat with the game's own shape ({worst:F2} m above the road): the taper's shape raised it there. The junction stays without a taper until it is edited.");
                        m_SpikeStage[node] = 3;
                    }
                    continue;
                }
                if (m_Dumped.Add(node))
                {
                    Mod.Log.Warn($"Terrain {worst:F1} m above the road under {where}{(m_TaperSystem.IsTaperedJunction(node) ? " (tapered)" : m_TaperSystem.IsLeftUntapered(node) ? " (left untapered)" : " (not tapered)")}. Shape: {Describe(node, edgeA, a)} || {Describe(node, edgeB, b)}");
                }
                switch (stage)
                {
                    case 0:
                        if (m_TaperSystem.IsTaperedJunction(node))
                        {
                            // 1.13.18: a whole redraw never took a taper's spike away (2026-12-14, three times): straight
                            // to the game's own shape, seconds sooner.
                            Mod.Log.Warn($"Terrain {worst:F1} m above the road under {where}: the junction is given the game's own shape (no taper) and checked again.");
                            m_TaperSystem.LeaveUntapered(node);
                            m_SpikeStage[node] = 2;
                        }
                        else
                        {
                            Mod.Log.Warn($"Terrain {worst:F1} m above the road under {where}: the whole terrain is rendered again, as on loading, and checked again.");
                            m_SpikeStage[node] = 1;
                        }
                        redraw = true;
                        recheck.Add(node);
                        break;
                    case 1:
                        if (m_TaperSystem.IsTaperedJunction(node))
                        {
                            Mod.Log.Warn($"Terrain {worst:F1} m above the road under {where} after the whole redraw too: the junction is given the game's own shape (no taper) and checked again.");
                            m_TaperSystem.LeaveUntapered(node);
                            m_SpikeStage[node] = 2;
                            redraw = true;
                            recheck.Add(node);
                        }
                        else
                        {
                            Mod.Log.Warn($"Terrain {worst:F1} m above the road under {where}, which is not tapered: left as it is.");
                            m_SpikeStage[node] = 3;
                        }
                        break;
                    case 2:
                        Mod.Log.Warn($"Terrain {worst:F1} m above the road under {where} with the game's own shape too: not the taper's doing. The taper is put back.");
                        m_TaperSystem.TaperAgain(node);
                        m_SpikeStage[node] = 3;
                        break;
                }
            }
            if (!redraw && worstAll <= SpikeHeight)
            {
                Mod.Detail($"Terrain check under {m_CheckNodes.Count} junction(s): at most {worstAll:F2} m above the road{(worstNode != Entity.Null ? $" (junction {worstNode.Index}:{worstNode.Version})" : string.Empty)}.");
            }
            if (redraw && m_CascadeResetField != null)
            {
                try
                {
                    m_CascadeResetField.SetValue(m_TerrainSystem, true);
                    m_LastReset = UnityEngine.Time.realtimeSinceStartup;
                }
                catch (Exception e)
                {
                    Mod.Log.Warn($"Rendering the whole terrain again failed: {e.Message}");
                }
            }
            if (recheck.Count > 0)
            {
                m_PendingRecheck.AddRange(recheck);
                m_RecheckFrame = UnityEngine.Time.frameCount + RecheckFrames;
            }
        }

        private readonly List<Entity> m_PendingRecheck = new List<Entity>();
        private int m_RecheckFrame = -1;
        private const int RecheckFrames = 180;   // the junction rebuilt (next frame), the terrain rendered whole and read back

        private void Recheck()
        {
            if (m_RecheckFrame < 0 || UnityEngine.Time.frameCount < m_RecheckFrame)
            {
                return;
            }
            m_RecheckFrame = -1;
            foreach (Entity node in m_PendingRecheck)
            {
                if (!m_CheckNodes.Contains(node))
                {
                    m_CheckNodes.Add(node);
                }
            }
            m_PendingRecheck.Clear();
            if (m_CheckFrame < 0)
            {
                m_CheckFrame = UnityEngine.Time.frameCount;
            }
        }

        private static string P(float3 p, float3 o)
        {
            float3 d = p - o;
            return $"({d.x:F2},{d.y:F2},{d.z:F2})";
        }

        private static string C(Bezier4x3 c, float3 o)
        {
            return $"{P(c.a, o)}{P(c.b, o)}{P(c.c, o)}{P(c.d, o)}";
        }

        /// <summary>Smallest distance (xz) between matching control points of a piece's left and right curves.</summary>
        private static float Pinch(Segment s)
        {
            return math.min(math.min(math.distance(s.m_Left.a.xz, s.m_Right.a.xz), math.distance(s.m_Left.b.xz, s.m_Right.b.xz)),
                math.min(math.distance(s.m_Left.c.xz, s.m_Right.c.xz), math.distance(s.m_Left.d.xz, s.m_Right.d.xz)));
        }

        /// <summary>One leg of a junction for the log: the composition's terrain data, the road and node piece (relative to the node).</summary>
        private string Describe(Entity node, Entity edge, EdgeNodeGeometry piece)
        {
            float3 o = EntityManager.GetComponentData<Node>(node).m_Position;
            var text = new System.Text.StringBuilder();
            Edge ends = EntityManager.GetComponentData<Edge>(edge);
            bool atStart = ends.m_Start == node;
            text.Append($"segment {edge.Index}:{edge.Version} ({(atStart ? "start" : "end")})");
            if (EntityManager.HasComponent<Composition>(edge))
            {
                Composition composition = EntityManager.GetComponentData<Composition>(edge);
                Entity nodeComposition = atStart ? composition.m_StartNode : composition.m_EndNode;
                if (EntityManager.HasComponent<NetCompositionData>(nodeComposition))
                {
                    NetCompositionData data = EntityManager.GetComponentData<NetCompositionData>(nodeComposition);
                    text.Append($" node composition {data.m_Flags.m_General}/{data.m_Flags.m_Left}/{data.m_Flags.m_Right} width {data.m_Width:F1}");
                }
                if (EntityManager.HasComponent<TerrainComposition>(nodeComposition))
                {
                    TerrainComposition terrain = EntityManager.GetComponentData<TerrainComposition>(nodeComposition);
                    text.Append($" terrain width offset {terrain.m_WidthOffset.x:F2}/{terrain.m_WidthOffset.y:F2} clip {terrain.m_ClipHeightOffset.x:F2}/{terrain.m_ClipHeightOffset.y:F2}");
                }
                if (EntityManager.HasComponent<TerrainComposition>(composition.m_Edge))
                {
                    TerrainComposition terrain = EntityManager.GetComponentData<TerrainComposition>(composition.m_Edge);
                    text.Append($" (road: width offset {terrain.m_WidthOffset.x:F2}/{terrain.m_WidthOffset.y:F2})");
                }
            }
            if (EntityManager.HasComponent<EdgeGeometry>(edge))
            {
                EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
                Segment road = atStart ? geometry.m_Start : geometry.m_End;
                text.Append($"; road half pinch {Pinch(road):F2} m, left {C(road.m_Left, o)} right {C(road.m_Right, o)}");
            }
            text.Append($"; node piece radius {piece.m_MiddleRadius:F2}, left half pinch {Pinch(piece.m_Left):F2} m [{C(piece.m_Left.m_Left, o)} | {C(piece.m_Left.m_Right, o)}]");
            text.Append($", right half pinch {Pinch(piece.m_Right):F2} m [{C(piece.m_Right.m_Left, o)} | {C(piece.m_Right.m_Right, o)}]");
            text.Append($", middle {C(piece.m_Middle, o)}, bounds y {piece.m_Bounds.min.y - o.y:F2}..{piece.m_Bounds.max.y - o.y:F2}");
            return text.ToString();
        }
    }
}