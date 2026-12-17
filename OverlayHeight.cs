using Colossal.Mathematics;

using Game.Rendering;
using Game.Simulation;

using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// How to draw an overlay on a road (1.13.24). A projected overlay is laid on the ground, which is right for a road
    /// on the ground (it follows the ground under it) but puts the overlay of an elevated road on the ground below it,
    /// hidden under the road (2026-12-14: the stretch's outline and the taper marks of a drag on an elevated road).
    /// Above the ground the overlay is drawn at the road's own height instead, as the game draws a road's course
    /// (GuideLinesSystem: no style flags), lifted a little so it is not inside the road's surface.
    /// </summary>
    internal static class OverlayHeight
    {
        private const float Above = 1.5f;   // metres above the ground (or water) for a point to count as elevated
        private const float Lift = 0.15f;

        public static bool IsAbove(TerrainSystem terrain, float3 point)
        {
            if (terrain == null)
            {
                return false;
            }
            TerrainHeightData heights = terrain.GetHeightData();
            return heights.isCreated && point.y - TerrainUtils.SampleHeight(ref heights, point) > Above;
        }

        /// <summary>Projected unless some of the curve (its ends or middle) is above the ground.</summary>
        public static OverlayRenderSystem.StyleFlags Style(TerrainSystem terrain, Bezier4x3 curve)
        {
            bool above = IsAbove(terrain, curve.a) || IsAbove(terrain, MathUtils.Position(curve, 0.5f)) || IsAbove(terrain, curve.d);
            return above ? 0 : OverlayRenderSystem.StyleFlags.Projected;
        }

        public static OverlayRenderSystem.StyleFlags Style(TerrainSystem terrain, float3 a, float3 b)
        {
            return IsAbove(terrain, a) || IsAbove(terrain, b) ? 0 : OverlayRenderSystem.StyleFlags.Projected;
        }

        public static Bezier4x3 Place(Bezier4x3 curve, OverlayRenderSystem.StyleFlags style)
        {
            if ((style & OverlayRenderSystem.StyleFlags.Projected) != 0)
            {
                return curve;
            }
            var up = new float3(0f, Lift, 0f);
            return new Bezier4x3(curve.a + up, curve.b + up, curve.c + up, curve.d + up);
        }

        public static Line3.Segment Place(Line3.Segment line, OverlayRenderSystem.StyleFlags style)
        {
            if ((style & OverlayRenderSystem.StyleFlags.Projected) != 0)
            {
                return line;
            }
            var up = new float3(0f, Lift, 0f);
            return new Line3.Segment(line.a + up, line.b + up);
        }
    }
}
