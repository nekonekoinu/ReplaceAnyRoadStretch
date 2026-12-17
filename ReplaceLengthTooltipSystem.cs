using System.Collections.Generic;

using Colossal.Mathematics;

using Game.Net;
using Game.Tools;
using Game.UI.Localization;
using Game.UI.Tooltip;

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// The length of what the road tool's Replace mode is about to replace, in metres, shown by the road the way
    /// the game shows the length of a road being drawn (1.13.2, at the user's request, 2026-12-14).
    ///
    /// The game's NetCourseTooltipSystem gives a new road's length and slope (a tooltip group at the middle of the
    /// course, or by the mouse when that is off screen), but returns at once in Replace mode. Here: the stretch of
    /// a partial replace (PartialReplaceSystem; it grows as a drag goes on), or else the segments the game's own
    /// replacement takes (its definitions: an original edge and a course). Each preview junction this mod tapers
    /// gets its own tooltip with the taper length achieved there (RoadTaperSystem.CollectPreviewTapers). Both are
    /// labelled, "Replace length" and "Lane taper", as the tool rows are.
    ///
    /// 1.13.3: the tooltips stand beside the road, not on it (they hid the road): anchored a few metres off its
    /// edge, on the side that is towards the right of the screen (or the bottom, for a road running across the
    /// screen), and aligned so that the box grows away from the road. TaperMarkSystem marks where each taper
    /// begins and ends.
    /// </summary>
    public class ReplaceLengthTooltipSystem : TooltipSystemBase
    {
        private const float Clearance = 3f;   // metres between the road's edge and the tooltip's anchor

        private ToolSystem m_ToolSystem;
        private NetToolSystem m_NetTool;
        private PartialReplaceSystem m_Partial;
        private RoadTaperSystem m_TaperSystem;
        private readonly List<TooltipGroup> m_TaperGroups = new List<TooltipGroup>();
        private readonly List<FloatTooltip> m_TaperTips = new List<FloatTooltip>();
        private readonly List<FloatTooltip> m_InsideTips = new List<FloatTooltip>();   // 1.17.0: the part that had no room outside
        private readonly List<RoadTaperSystem.PreviewTaper> m_Tapers = new List<RoadTaperSystem.PreviewTaper>();
        private EntityQuery m_Definitions;
        private TooltipGroup m_Group;
        private FloatTooltip m_Length;
        private FloatTooltip m_MouseLength;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_NetTool = World.GetOrCreateSystemManaged<NetToolSystem>();
            m_Partial = World.GetOrCreateSystemManaged<PartialReplaceSystem>();
            m_TaperSystem = World.GetOrCreateSystemManaged<RoadTaperSystem>();
            m_Definitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.ReadOnly<NetCourse>());
            m_Length = new FloatTooltip
            {
                label = LocalizedString.Id(LocaleBase.ToolKey + "ReplaceLengthLabel"),
                icon = "Media/Glyphs/Length.svg",
                unit = "length",
            };
            m_MouseLength = new FloatTooltip
            {
                path = "smoothRoadLaneTransitionsReplaceLengthMouse",
                label = LocalizedString.Id(LocaleBase.ToolKey + "ReplaceLengthLabel"),
                icon = "Media/Glyphs/Length.svg",
                unit = "length",
            };
            m_Group = new TooltipGroup
            {
                path = "smoothRoadLaneTransitionsReplaceLength",
                horizontalAlignment = TooltipGroup.Alignment.Center,
                verticalAlignment = TooltipGroup.Alignment.Center,
                category = TooltipGroup.Category.Network,
            };
            m_Group.children.Add(m_Length);
        }

        /// <summary>Lengths are shown (and tapers marked) while the road tool replaces.</summary>
        internal static bool Showing(ToolSystem toolSystem, NetToolSystem netTool)
        {
            return (Mod.Setting == null || Mod.Setting.ShowReplaceLength) && toolSystem.activeTool == netTool
                && netTool.actualMode == NetToolSystem.Mode.Replace;
        }

        protected override void OnUpdate()
        {
            if (!Showing(m_ToolSystem, m_NetTool) || UnityEngine.Camera.main == null)
            {
                return;
            }
            ShowTapers();

            float length;
            float width;
            float3 middle;
            float3 tangent;
            if (m_Partial.TryGetStretch(out length, out middle, out tangent, out width))
            {
                // the stretch of a partial replace, over one segment or several (1.13.23)
            }
            else if (!WholeReplacement(out length, out middle, out tangent, out width))
            {
                return;
            }
            if (length < 1f)
            {
                return;
            }

            m_Length.value = length;
            if (PlaceBeside(m_Group, middle, tangent, width))
            {
                AddGroup(m_Group);
            }
            else
            {
                m_MouseLength.value = length;
                AddMouseTooltip(m_MouseLength);
            }
        }

        /// <summary>
        /// Puts a tooltip group beside the road at a point: a little off the road's edge, on the side towards the
        /// right of the screen (towards the bottom when the road runs across the screen), aligned to grow away from
        /// the road. False when the point is off screen.
        /// </summary>
        private static bool PlaceBeside(TooltipGroup group, float3 point, float3 tangent, float width)
        {
            float2 across = math.normalizesafe(new float2(-tangent.z, tangent.x));
            float offset = math.max(width, 2f) * 0.5f + Clearance;
            float3 sideA = point + new float3(across.x, 0f, across.y) * offset;
            float3 sideB = point - new float3(across.x, 0f, across.y) * offset;
            float2 onRoad = WorldToTooltipPos(point, out bool onScreen);
            float2 screenA = WorldToTooltipPos(sideA, out _);
            float2 screenB = WorldToTooltipPos(sideB, out _);
            float2 toA = screenA - onRoad;
            float2 toB = screenB - onRoad;
            bool pickA = Away(toA) >= Away(toB);
            float2 away = pickA ? toA : toB;
            float2 anchor = pickA ? screenA : screenB;

            if (math.abs(away.x) >= math.abs(away.y))
            {
                group.horizontalAlignment = away.x >= 0f ? TooltipGroup.Alignment.Start : TooltipGroup.Alignment.End;
                group.verticalAlignment = TooltipGroup.Alignment.Center;
            }
            else
            {
                group.horizontalAlignment = TooltipGroup.Alignment.Center;
                group.verticalAlignment = away.y >= 0f ? TooltipGroup.Alignment.Start : TooltipGroup.Alignment.End;
            }
            if (!group.position.Equals(anchor))
            {
                group.position = anchor;
                group.SetChildrenChanged();
            }
            return onScreen;
        }

        /// <summary>How far a screen offset goes to the right (or, when mostly up or down, down).</summary>
        private static float Away(float2 offset)
        {
            return math.abs(offset.x) >= math.abs(offset.y) ? offset.x : offset.y;
        }

        /// <summary>A tooltip by each preview junction this mod tapers: the taper length achieved there.</summary>
        private void ShowTapers()
        {
            m_Tapers.Clear();
            m_TaperSystem.CollectPreviewTapers(m_Tapers);
            int shown = 0;
            foreach (RoadTaperSystem.PreviewTaper taper in m_Tapers)
            {
                if (taper.Length < 1f || shown >= 16)
                {
                    continue;
                }
                if (shown == m_TaperGroups.Count)
                {
                    var tip = new FloatTooltip
                    {
                        label = LocalizedString.Id(LocaleBase.ToolKey + "TaperLengthLabel"),
                        icon = "Media/Glyphs/Length.svg",
                        unit = "length",
                    };
                    var group = new TooltipGroup
                    {
                        path = $"smoothRoadLaneTransitionsTaper{shown}",
                        horizontalAlignment = TooltipGroup.Alignment.Center,
                        verticalAlignment = TooltipGroup.Alignment.Center,
                        category = TooltipGroup.Category.Network,
                    };
                    group.children.Add(tip);
                    m_TaperTips.Add(tip);
                    m_InsideTips.Add(new FloatTooltip
                    {
                        label = LocalizedString.Id(LocaleBase.ToolKey + "TaperInsideLabel"),
                        icon = "Media/Glyphs/Length.svg",
                        unit = "length",
                        color = TooltipColor.Warning,
                    });
                    m_TaperGroups.Add(group);
                }
                float3 a = (taper.EndA1 + taper.EndA2) * 0.5f;
                float3 b = (taper.EndB1 + taper.EndB2) * 0.5f;
                float width = math.max(math.distance(taper.EndA1.xz, taper.EndA2.xz), math.distance(taper.EndB1.xz, taper.EndB2.xz));
                TooltipGroup taperGroup = m_TaperGroups[shown];
                if (!PlaceBeside(taperGroup, (a + b) * 0.5f, b - a, width))
                {
                    continue;
                }
                m_TaperTips[shown].value = taper.Length;
                // 1.20.2: the game's own transition, longer than the length set, is labelled as such.
                m_TaperTips[shown].label = LocalizedString.Id(LocaleBase.ToolKey + (taper.GameShape ? "TaperGameLabel" : "TaperLengthLabel"));
                taperGroup.children.Clear();
                taperGroup.children.Add(m_TaperTips[shown]);
                if (taper.Inside > 0f)
                {
                    m_InsideTips[shown].value = taper.Inside;
                    taperGroup.children.Add(m_InsideTips[shown]);
                }
                AddGroup(taperGroup);
                shown++;
            }
        }

        /// <summary>The game's replacement of whole segments: their total length, the point halfway along, the way and the width there.</summary>
        private bool WholeReplacement(out float length, out float3 middle, out float3 tangent, out float width)
        {
            length = 0f;
            middle = default;
            tangent = new float3(1f, 0f, 0f);
            width = 0f;
            if (m_Definitions.IsEmptyIgnoreFilter)
            {
                return false;
            }
            using (NativeArray<CreationDefinition> definitions = m_Definitions.ToComponentDataArray<CreationDefinition>(Allocator.Temp))
            using (NativeArray<NetCourse> courses = m_Definitions.ToComponentDataArray<NetCourse>(Allocator.Temp))
            {
                var lengths = new NativeList<float>(courses.Length, Allocator.Temp);
                var curves = new NativeList<Bezier4x3>(courses.Length, Allocator.Temp);
                var widths = new NativeList<float>(courses.Length, Allocator.Temp);
                try
                {
                    for (int i = 0; i < courses.Length; i++)
                    {
                        CreationDefinition definition = definitions[i];
                        const CreationFlags notAReplacement = CreationFlags.Delete | CreationFlags.Upgrade | CreationFlags.Permanent | CreationFlags.Relocate | CreationFlags.Parent;
                        if (definition.m_Original == Entity.Null || !EntityManager.HasComponent<Edge>(definition.m_Original) || (definition.m_Flags & notAReplacement) != 0)
                        {
                            continue;
                        }
                        float piece = MathUtils.Length(courses[i].m_Curve.xz);
                        lengths.Add(piece);
                        curves.Add(courses[i].m_Curve);
                        float edgeWidth = 0f;
                        if (EntityManager.HasComponent<EdgeGeometry>(definition.m_Original))
                        {
                            EdgeGeometry geometry = EntityManager.GetComponentData<EdgeGeometry>(definition.m_Original);
                            edgeWidth = math.distance(geometry.m_Start.m_Left.a.xz, geometry.m_Start.m_Right.a.xz);
                        }
                        widths.Add(edgeWidth);
                        length += piece;
                    }
                    if (curves.Length == 0 || length < 1f)
                    {
                        return false;
                    }
                    float left = length * 0.5f;
                    for (int i = 0; i < curves.Length; i++)
                    {
                        if (left <= lengths[i] || i == curves.Length - 1)
                        {
                            var range = new Bounds1(0f, 1f);
                            MathUtils.ClampLength(curves[i], ref range, math.min(left, lengths[i]));
                            middle = MathUtils.Position(curves[i], range.max);
                            tangent = MathUtils.Tangent(curves[i], range.max);
                            width = widths[i];
                            break;
                        }
                        left -= lengths[i];
                    }
                    return true;
                }
                finally
                {
                    lengths.Dispose();
                    curves.Dispose();
                    widths.Dispose();
                }
            }
        }
    }
}
