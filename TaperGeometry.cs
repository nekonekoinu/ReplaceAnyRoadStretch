using System.Collections.Generic;

using Colossal.Mathematics;

using Game.Net;

using Unity.Mathematics;

namespace SmoothRoadLaneTransitions
{
    /// <summary>
    /// Stretches the short node between two road segments into a long taper.
    ///
    /// Both segments are given "node-oriented": curve point a lies at the node mouth and the curves run
    /// away from the node. The near end of each segment is cut back, and the node geometry, which
    /// originally filled the quad between the two mouths, is remapped onto the longer region between the
    /// new mouths. Its sides become cubic curves that leave each segment along its own direction, so the
    /// road edge and every lane the game later builds from this geometry shift over the whole length.
    /// </summary>
    internal static class TaperGeometry
    {
        public enum Result
        {
            Applied,
            Bend,
            NoNodeGap,
            AlreadyLong,
            TooShort,
        }

        private struct Quad
        {
            public float3 AL;
            public float3 AR;
            public float3 BL;
            public float3 BR;

            public float3 At(float u, float v)
            {
                return math.lerp(math.lerp(AL, BL, u), math.lerp(AR, BR, u), v);
            }
        }

        private struct Remap
        {
            public Quad Old;
            public Bezier4x3 Left;
            public Bezier4x3 Right;

            public float3 Point(float3 p)
            {
                float2 p2 = p.xz;
                float2 axis = ((Old.BL + Old.BR) - (Old.AL + Old.AR)).xz * 0.5f;
                float u = math.saturate(math.dot(p2 - ((Old.AL + Old.AR) * 0.5f).xz, axis) / math.max(0.0001f, math.lengthsq(axis)));
                float v = 0.5f;
                for (int i = 0; i < 10; i++)
                {
                    float3 pl = math.lerp(Old.AL, Old.BL, u);
                    float3 pr = math.lerp(Old.AR, Old.BR, u);
                    float2 r = math.lerp(pl, pr, v).xz - p2;
                    float2 du = math.lerp(Old.BL - Old.AL, Old.BR - Old.AR, v).xz;
                    float2 dv = (pr - pl).xz;
                    float det = Cross(du, dv);
                    if (math.abs(det) < 0.0001f)
                    {
                        break;
                    }
                    float stepU = Cross(-r, dv) / det;
                    float stepV = Cross(du, -r) / det;
                    u = math.clamp(u + stepU, -0.5f, 1.5f);
                    v = math.clamp(v + stepV, -1f, 2f);
                    if (math.abs(stepU) + math.abs(stepV) < 0.00001f)
                    {
                        break;
                    }
                }
                u = math.saturate(u);
                float3 before = Old.At(u, v);
                float3 after = math.lerp(MathUtils.Position(Left, u), MathUtils.Position(Right, u), v);
                return p + (after - before);
            }

            public Bezier4x3 Curve(Bezier4x3 c)
            {
                return new Bezier4x3(Point(c.a), Point(c.b), Point(c.c), Point(c.d));
            }

            public Segment Strip(Segment s)
            {
                s.m_Left = Curve(s.m_Left);
                s.m_Right = Curve(s.m_Right);
                return Measure(s);
            }

            public EdgeNodeGeometry Node(EdgeNodeGeometry n)
            {
                n.m_Left = Strip(n.m_Left);
                n.m_Right = Strip(n.m_Right);
                n.m_Middle = Curve(n.m_Middle);
                Include(ref n.m_Bounds, n.m_Left);
                Include(ref n.m_Bounds, n.m_Right);
                Include(ref n.m_Bounds, n.m_Middle);
                return n;
            }
        }

        private static float Cross(float2 a, float2 b)
        {
            return a.x * b.y - a.y * b.x;
        }

        public static Segment Reverse(Segment s)
        {
            Bezier4x3 left = s.m_Left;
            s.m_Left = MathUtils.Invert(s.m_Right);
            s.m_Right = MathUtils.Invert(left);
            s.m_Length = s.m_Length.yx;
            return s;
        }

        private static Segment Measure(Segment s)
        {
            s.m_Length = new float2(MathUtils.Length(s.m_Left), MathUtils.Length(s.m_Right));
            return s;
        }

        /// <summary>
        /// Moves a road half sideways by one move at each end (1.14.1): a and b by <paramref name="atA"/>, c and d by
        /// <paramref name="atD"/>. Each end and the control point next to it move alike, so the half still meets the
        /// pieces before and after it at the same angle when they are moved alike at that point.
        /// </summary>
        public static Segment ShiftEnds(Segment s, float3 atA, float3 atD)
        {
            s.m_Left = new Bezier4x3(s.m_Left.a + atA, s.m_Left.b + atA, s.m_Left.c + atD, s.m_Left.d + atD);
            s.m_Right = new Bezier4x3(s.m_Right.a + atA, s.m_Right.b + atA, s.m_Right.c + atD, s.m_Right.d + atD);
            return Measure(s);
        }

        /// <summary>Moves the node piece of a segment end sideways as a whole (1.14.1).</summary>
        public static EdgeNodeGeometry ShiftNodePiece(EdgeNodeGeometry n, float3 move)
        {
            n.m_Left = Translate(n.m_Left, move);
            n.m_Right = Translate(n.m_Right, move);
            n.m_Middle = new Bezier4x3(n.m_Middle.a + move, n.m_Middle.b + move, n.m_Middle.c + move, n.m_Middle.d + move);
            n.m_Bounds.min += move;
            n.m_Bounds.max += move;
            return n;
        }

        private static Segment Translate(Segment s, float3 move)
        {
            s.m_Left = new Bezier4x3(s.m_Left.a + move, s.m_Left.b + move, s.m_Left.c + move, s.m_Left.d + move);
            s.m_Right = new Bezier4x3(s.m_Right.a + move, s.m_Right.b + move, s.m_Right.c + move, s.m_Right.d + move);
            return s;
        }

        private static float3 Center(Segment s, float t)
        {
            return (MathUtils.Position(s.m_Left, t) + MathUtils.Position(s.m_Right, t)) * 0.5f;
        }

        internal static float CenterLength(Segment s)
        {
            const int Steps = 32;
            float length = 0f;
            float3 prev = Center(s, 0f);
            for (int i = 1; i <= Steps; i++)
            {
                float3 next = Center(s, (float)i / Steps);
                length += math.distance(prev, next);
                prev = next;
            }
            return length;
        }

        /// <summary>Curve parameter at which the centre line has covered the given distance from point a.</summary>
        private static float ParameterAt(Segment s, float meters)
        {
            const int Steps = 48;
            float covered = 0f;
            float3 prev = Center(s, 0f);
            for (int i = 1; i <= Steps; i++)
            {
                float t = (float)i / Steps;
                float3 next = Center(s, t);
                float step = math.distance(prev, next);
                if (covered + step >= meters && step > 0.0001f)
                {
                    return ((i - 1) + (meters - covered) / step) / Steps;
                }
                covered += step;
                prev = next;
            }
            return 1f;
        }

        private static Segment CutFront(Segment s, float meters)
        {
            if (meters <= 0.01f)
            {
                return s;
            }
            float t = math.saturate(ParameterAt(s, meters));
            s.m_Left = MathUtils.Cut(s.m_Left, new float2(t, 1f));
            s.m_Right = MathUtils.Cut(s.m_Right, new float2(t, 1f));
            return Measure(s);
        }

        /// <summary>Cuts the front (positive metres) or runs it on towards the node (negative).</summary>
        private static Segment MoveFront(Segment s, float meters)
        {
            return meters >= 0f ? CutFront(s, meters) : ExtendFront(s, -meters);
        }

        /// <summary>
        /// The opposite of CutFront: the segment starts the given distance further back, towards the node (points a
        /// and b of both edges move back along the segment's direction at a, so the start keeps its direction and
        /// the segment eases into its old shape further on).
        /// </summary>
        private static Segment ExtendFront(Segment s, float meters)
        {
            if (meters <= 0.01f)
            {
                return s;
            }
            float3 back = -math.normalizesafe(Center(s, 0.02f) - Center(s, 0f)) * meters;
            s.m_Left.a += back;
            s.m_Left.b += back;
            s.m_Right.a += back;
            s.m_Right.b += back;
            return Measure(s);
        }

        /// <summary>
        /// Cubic from <paramref name="from"/> to <paramref name="to"/> leaving and arriving along the given curves.
        /// Its height stays between the two ends' (1.13.14): leaving each mouth along the road's slope, the
        /// cubic rose above both where the junction sits on a crest (and sank below both in a dip), by some
        /// 0.2 m on a 15 m taper. The ground under the junction was raised to it, the road was set on the
        /// raised ground (GroundHeightSystem), the game rebuilt the junction a little higher, the taper rose
        /// again: every frame, into a spike of ground at the junction (2026-12-14, nodes 759538 and 745861,
        /// "Taper check ... heights ... became" growing 0.1 m a frame). With the inner points kept between the
        /// end heights, the curve is too (it lies within its control points).
        /// </summary>
        private static Bezier4x3 Bridge(Bezier4x3 from, Bezier4x3 to)
        {
            float reach = math.distance(from.a, to.a) / 3f;
            float3 outA = math.normalizesafe(MathUtils.StartTangent(from));
            float3 outB = math.normalizesafe(MathUtils.StartTangent(to));
            var bridge = new Bezier4x3(from.a, from.a - outA * reach, to.a - outB * reach, to.a);
            float low = math.min(from.a.y, to.a.y);
            float high = math.max(from.a.y, to.a.y);
            bridge.b.y = math.clamp(bridge.b.y, low, high);
            bridge.c.y = math.clamp(bridge.c.y, low, high);
            return bridge;
        }

        /// <summary>
        /// Makes the two node pieces end on the same points, half way between where they end (1.13.20). The game's
        /// own pieces of two different roads need not meet: on 2026-12-14 one ran from its mouth to the node, the
        /// other stopped 1.84 m short of it. Too narrow to matter for the terrain (its squares are some 7 m), but the
        /// taper stretches the pieces to twice their length and more, the strip with them (3.76 m): there the ground
        /// was not flattened, and on raised land it stood up in a spike. The middle curve follows the pieces' inner
        /// curve where the two halves of a piece meet (TerrainSystem.AddNode then draws a half between its outer
        /// curve and the middle curve; a middle curve that ran back past the mouth left part of the piece out).
        /// </summary>
        private static void CloseGap(ref EdgeNodeGeometry a, ref EdgeNodeGeometry b)
        {
            // Outer edges: a's left edge meets b's right edge (b runs the other way), or whichever is nearer.
            bool crossed = math.distancesq(a.m_Left.m_Left.d, b.m_Right.m_Right.d) <= math.distancesq(a.m_Left.m_Left.d, b.m_Left.m_Left.d);
            if (crossed)
            {
                Meet(ref a.m_Left.m_Left, ref b.m_Right.m_Right);
                Meet(ref a.m_Right.m_Right, ref b.m_Left.m_Left);
            }
            else
            {
                Meet(ref a.m_Left.m_Left, ref b.m_Left.m_Left);
                Meet(ref a.m_Right.m_Right, ref b.m_Right.m_Right);
            }

            // Inner curves: where each piece's halves meet in one point, all four meet half way.
            bool aJoined = math.distancesq(a.m_Left.m_Right.d, a.m_Right.m_Left.d) < 0.0001f;
            bool bJoined = math.distancesq(b.m_Left.m_Right.d, b.m_Right.m_Left.d) < 0.0001f;
            if (aJoined && bJoined)
            {
                float3 middle = (a.m_Left.m_Right.d + b.m_Left.m_Right.d) * 0.5f;
                MoveEnd(ref a.m_Left.m_Right, middle);
                MoveEnd(ref a.m_Right.m_Left, middle);
                MoveEnd(ref b.m_Left.m_Right, middle);
                MoveEnd(ref b.m_Right.m_Left, middle);
                if (a.m_MiddleRadius <= 0f)
                {
                    a.m_Middle = a.m_Left.m_Right;
                }
                if (b.m_MiddleRadius <= 0f)
                {
                    b.m_Middle = b.m_Left.m_Right;
                }
            }
            else if (crossed)
            {
                Meet(ref a.m_Left.m_Right, ref b.m_Right.m_Left);
                Meet(ref a.m_Right.m_Left, ref b.m_Left.m_Right);
            }
            else
            {
                Meet(ref a.m_Left.m_Right, ref b.m_Left.m_Right);
                Meet(ref a.m_Right.m_Left, ref b.m_Right.m_Left);
            }
            a.m_Left = Measure(a.m_Left);
            a.m_Right = Measure(a.m_Right);
            b.m_Left = Measure(b.m_Left);
            b.m_Right = Measure(b.m_Right);
            Include(ref a.m_Bounds, a.m_Left);
            Include(ref a.m_Bounds, a.m_Right);
            Include(ref b.m_Bounds, b.m_Left);
            Include(ref b.m_Bounds, b.m_Right);
        }

        private static void Meet(ref Bezier4x3 x, ref Bezier4x3 y)
        {
            float3 middle = (x.d + y.d) * 0.5f;
            MoveEnd(ref x, middle);
            MoveEnd(ref y, middle);
        }

        /// <summary>Moves a curve's end, its last inner control point along (the end keeps its direction).</summary>
        private static void MoveEnd(ref Bezier4x3 c, float3 to)
        {
            float3 delta = to - c.d;
            c.c += delta;
            c.d = to;
        }

        /// <summary>Heights kept within the range the junction had before (1.13.14; see Bridge).</summary>
        private static Bezier4x3 ClampHeights(Bezier4x3 c, float2 range)
        {
            c.a.y = math.clamp(c.a.y, range.x, range.y);
            c.b.y = math.clamp(c.b.y, range.x, range.y);
            c.c.y = math.clamp(c.c.y, range.x, range.y);
            c.d.y = math.clamp(c.d.y, range.x, range.y);
            return c;
        }

        private static Segment ClampHeights(Segment s, float2 range)
        {
            s.m_Left = ClampHeights(s.m_Left, range);
            s.m_Right = ClampHeights(s.m_Right, range);
            return Measure(s);
        }

        private static EdgeNodeGeometry ClampHeights(EdgeNodeGeometry n, float2 range)
        {
            n.m_Left = ClampHeights(n.m_Left, range);
            n.m_Right = ClampHeights(n.m_Right, range);
            n.m_Middle = ClampHeights(n.m_Middle, range);
            return n;
        }

        /// <summary>
        /// The game centres both roads on the node, so on a one-way road both edges step out by half the
        /// width difference. To keep one edge in line, the two mouths are moved sideways towards each other
        /// (half each). Only the mouth end of each segment moves (curve points a and b); its direction there
        /// is kept, so the segment eases back to its own line. The steepest point of that S is 1.5 times the
        /// move divided by the segment length, so a move of at most 4 % of what is left of the segment keeps
        /// it under about 3.5 degrees; a short segment lines up only partly rather than kinking.
        /// </summary>
        private const float MaxHold = 6f;   // metres: a larger sideways gap is not a lane added or dropped (1.13.27)

        /// <param name="hold">
        /// 1 or 2 (1.13.27): segment a or b is a stretch with the same lane change at its other end (a stretch replaced
        /// in the middle of a one-way road). It takes the whole move, over its whole half (all four control points), so
        /// it runs alongside its own line rather than easing back to it: with both its halves moved alike (each by its
        /// junction) the kept edge runs straight through the stretch. Easing back at both ends made a short stretch
        /// snake (2026-12-15, a 4-lane highway with 5 lanes put in for a stretch). <paramref name="held"/> is the move.
        /// </param>
        private static void AlignEdge(ref Segment a, ref Segment b, Quad old, float2 axis, float2 drivingDir, int keepSide, bool preferAligned, float moveShareA, float gapOverride, int hold, out float3 held, out float3 heldMiddle)
        {
            held = float3.zero;
            heldMiddle = float3.zero;
            float2 lateral = new float2(-axis.y, axis.x);
            float3 centerA = (old.AL + old.AR) * 0.5f;
            bool lIsDriverLeft = Cross(drivingDir, (old.AL - centerA).xz) > 0f;

            // Sideways gap between the two roads along each of the quad's sides.
            float gapL = math.dot((old.AL - old.BL).xz, lateral);
            float gapR = math.dot((old.AR - old.BR).xz, lateral);
            bool keepL = (keepSide > 0) == lIsDriverLeft;
            if (preferAligned)
            {
                const float Aligned = 0.3f;
                if (keepL && math.abs(gapL) > Aligned && math.abs(gapR) <= Aligned)
                {
                    keepL = false;
                }
                else if (!keepL && math.abs(gapR) > Aligned && math.abs(gapL) <= Aligned)
                {
                    keepL = true;
                }
            }
            float gap = float.IsNaN(gapOverride) ? (keepL ? gapL : gapR) : gapOverride;
            if (math.abs(gap) < 0.05f)
            {
                return;
            }

            if (hold != 0 && math.abs(gap) <= MaxHold)
            {
                // Closing the gap with one segment alone: b by +gap, or a by -gap (as the shares 0 and 1 below).
                float2 move = lateral * (hold == 2 ? gap : -gap);
                held = new float3(move.x, 0f, move.y);
                // At the segment's middle the move is the same distance to the left of the way there (1.14.4): on a
                // curved road the two junctions' sideways directions differ, and the halves moved by each would not
                // meet. 'gap' is the move to the left of the way into the stretch, from either side (lateral is the
                // left of the way into b; the way into a is the other way and -gap is taken along it).
                if (hold == 2)
                {
                    heldMiddle = LeftOf(MiddleWay(b)) * gap;
                    b = ShiftEnds(b, held, heldMiddle);
                }
                else
                {
                    heldMiddle = LeftOf(MiddleWay(a)) * gap;
                    a = ShiftEnds(a, held, heldMiddle);
                }
                return;
            }

            // a takes its share of the move (half by default), b the rest; whatever one segment cannot take
            // the other may.
            float limitA = CenterLength(a) * 0.04f;
            float limitB = CenterLength(b) * 0.04f;
            float moveB = math.clamp(gap * (1f - math.saturate(moveShareA)), -limitB, limitB);
            float moveA = math.clamp(moveB - gap, -limitA, limitA);
            moveB = math.clamp(gap + moveA, -limitB, limitB);
            Shift(ref a, lateral * moveA);
            Shift(ref b, lateral * moveB);
        }

        /// <summary>The way along a node-oriented road half at its far end (the segment's middle), away from the node.</summary>
        private static float3 MiddleWay(Segment s)
        {
            return (s.m_Left.d - s.m_Left.c) + (s.m_Right.d - s.m_Right.c);
        }

        /// <summary>Unit vector to the left of a direction, in the ground plane (as 'lateral' is to the axis).</summary>
        private static float3 LeftOf(float3 direction)
        {
            float2 left = math.normalizesafe(new float2(-direction.z, direction.x));
            return new float3(left.x, 0f, left.y);
        }

        private static void Shift(ref Segment s, float2 offset)
        {
            float3 shift = new float3(offset.x, 0f, offset.y);
            s.m_Left.a += shift;
            s.m_Left.b += shift;
            s.m_Right.a += shift;
            s.m_Right.b += shift;
            s = Measure(s);
        }

        /// <summary>
        /// Sanity check of one leg after tapering (diagnostics, 1.12.0): heights outside the range they had,
        /// a road or node half turned over (its outline winds the other way), or a node piece so short that
        /// the terrain (TerrainSystem.CullRoadsJob) skips it. Null when nothing looks wrong.
        /// </summary>
        public static string Check(Segment roadBefore, EdgeNodeGeometry nodeBefore, Segment roadAfter, EdgeNodeGeometry nodeAfter)
        {
            // 1.13.21: no height check any more. A taper outside the stretch replaced runs one road's pieces into the
            // other road, higher or lower, so a leg's heights leave its own range as they should: it warned at every
            // such junction.
            var problems = new List<string>();
            Turned(roadBefore, roadAfter, "road", problems);
            Turned(nodeBefore.m_Left, nodeAfter.m_Left, "node left half", problems);
            Turned(nodeBefore.m_Right, nodeAfter.m_Right, "node right half", problems);
            if (!math.any(nodeAfter.m_Left.m_Length > 0.05f) && !math.any(nodeAfter.m_Right.m_Length > 0.05f))
            {
                problems.Add("node piece shorter than 0.05 m (the terrain skips it)");
            }
            return problems.Count == 0 ? null : string.Join("; ", problems);
        }

        /// <summary>
        /// How far apart the two node pieces of a junction end where they should meet (1.13.17): every curve of a
        /// node piece ends (point d) at the junction's middle, on a point of the other piece. On 2026-12-14 one
        /// piece of a tapered junction had been stretched to the middle of the taper and the other only moved
        /// along with its road's mouth, 3.7 m short of it: nothing covered the strip between, the terrain under it
        /// was not flattened, and the raised ground the road cuts through stood up in a spike. That piece came
        /// from an earlier taper (the junction was rebuilt by the game only in part, again and again).
        /// </summary>
        public static float PieceGap(EdgeNodeGeometry a, EdgeNodeGeometry b)
        {
            float3[] endsA = { a.m_Left.m_Left.d, a.m_Left.m_Right.d, a.m_Right.m_Left.d, a.m_Right.m_Right.d };
            float3[] endsB = { b.m_Left.m_Left.d, b.m_Left.m_Right.d, b.m_Right.m_Left.d, b.m_Right.m_Right.d };
            return math.max(Farthest(endsA, endsB), Farthest(endsB, endsA));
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

        /// <summary>A leg's road start and node piece, control points relative to <paramref name="o"/> (1.13.18).</summary>
        public static string DescribeShape(Segment road, EdgeNodeGeometry piece, float3 o)
        {
            return $"road L {C(road.m_Left, o)} R {C(road.m_Right, o)}; piece LL {C(piece.m_Left.m_Left, o)} LR {C(piece.m_Left.m_Right, o)} RL {C(piece.m_Right.m_Left, o)} RR {C(piece.m_Right.m_Right, o)} M {C(piece.m_Middle, o)} radius {piece.m_MiddleRadius:F2}";
        }

        private static float Farthest(float3[] from, float3[] to)
        {
            float worst = 0f;
            foreach (float3 p in from)
            {
                float nearest = float.MaxValue;
                foreach (float3 q in to)
                {
                    nearest = math.min(nearest, math.distance(p, q));
                }
                worst = math.max(worst, nearest);
            }
            return worst;
        }

        /// <summary>A short description of a leg's shape for the log: lengths and heights.</summary>
        public static string Describe(Segment road, EdgeNodeGeometry node)
        {
            float2 h = HeightRange(road, node);
            return $"road {road.m_Length.x:F1}/{road.m_Length.y:F1} m, node {node.m_Left.m_Length.x:F1}/{node.m_Left.m_Length.y:F1}+{node.m_Right.m_Length.x:F1}/{node.m_Right.m_Length.y:F1} m, "
                + $"area {Area(road):F0}/{Area(node.m_Left):F0}/{Area(node.m_Right):F0} m², heights {h.x:F2}..{h.y:F2} m";
        }

        private static float2 HeightRange(Segment road, EdgeNodeGeometry node)
        {
            Bounds3 b = new Bounds3(new float3(float.MaxValue), new float3(float.MinValue));
            Include(ref b, road);
            Include(ref b, node.m_Left);
            Include(ref b, node.m_Right);
            Include(ref b, node.m_Middle);
            return new float2(b.min.y, b.max.y);
        }

        /// <summary>Signed area of a segment's outline (left side forward, right side back), in the xz plane.</summary>
        private static float Area(Segment s)
        {
            const int Steps = 8;
            float sum = 0f;
            float2 first = MathUtils.Position(s.m_Left, 0f).xz;
            float2 prev = first;
            for (int i = 1; i <= Steps; i++)
            {
                float2 p = MathUtils.Position(s.m_Left, i / (float)Steps).xz;
                sum += prev.x * p.y - p.x * prev.y;
                prev = p;
            }
            for (int i = Steps; i >= 0; i--)
            {
                float2 p = MathUtils.Position(s.m_Right, i / (float)Steps).xz;
                sum += prev.x * p.y - p.x * prev.y;
                prev = p;
            }
            sum += prev.x * first.y - first.x * prev.y;
            return sum * 0.5f;
        }

        private static void Turned(Segment before, Segment after, string name, List<string> problems)
        {
            float a = Area(before);
            float b = Area(after);
            if (math.abs(a) > 0.5f && math.abs(b) > 0.01f && math.sign(a) != math.sign(b))
            {
                problems.Add($"{name} turned over (area {a:F1} -> {b:F1} m²)");
            }
            else if (math.abs(a) > 0.5f && math.abs(b) <= 0.01f)
            {
                problems.Add($"{name} squashed flat (area {a:F1} -> {b:F2} m²)");
            }
        }

        /// <summary>
        /// Moves the split between a segment's two halves away from the junction (1.17.0): the half next to the junction
        /// becomes <paramref name="nearLength"/> metres long (along the middle of the road) and the other half keeps the
        /// rest, its far end exactly as it was. A taper outside the stretch replaced can then take up to 78 % of most of
        /// the segment instead of 78 % of its half. Halves are given as stored (edge-oriented); <paramref name="atStart"/>:
        /// the junction is at the segment's start. The near half is a new cubic per side from the junction's end to the
        /// new split, leaving and arriving along the old sides; the far half is a cut of the old far half.
        /// </summary>
        public static bool Resplit(Segment near, Segment far, bool atStart, float nearLength, out Segment newNear, out Segment newFar)
        {
            newNear = near;
            newFar = far;
            Segment n = atStart ? near : Reverse(near);   // from the junction outwards
            Segment f = atStart ? far : Reverse(far);     // from the old split outwards
            float nearNow = CenterLength(n);
            float farNow = CenterLength(f);
            float need = nearLength - nearNow;
            if (need <= 0.01f || need >= farNow - 0.5f)
            {
                return false;
            }
            // Where along the far half the new split goes: by the length along its middle.
            Bezier4x3 middle = MathUtils.Lerp(f.m_Left, f.m_Right, 0.5f);
            float lo = 0f, hi = 1f;
            for (int i = 0; i < 40; i++)
            {
                float mid = (lo + hi) * 0.5f;
                if (MathUtils.Length(MathUtils.Cut(middle, new Bounds1(0f, mid))) < need)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }
            float u = (lo + hi) * 0.5f;
            var outer = new Segment
            {
                m_Left = MathUtils.Cut(f.m_Left, new Bounds1(u, 1f)),
                m_Right = MathUtils.Cut(f.m_Right, new Bounds1(u, 1f)),
            };
            var inner = new Segment
            {
                m_Left = Bridge(n.m_Left, f.m_Left, u),
                m_Right = Bridge(n.m_Right, f.m_Right, u),
            };
            inner = Measure(inner);
            outer = Measure(outer);
            newNear = atStart ? inner : Reverse(inner);
            newFar = atStart ? outer : Reverse(outer);
            return true;
        }

        /// <summary>One cubic from the start of <paramref name="first"/> to <paramref name="second"/> at <paramref name="u"/>, along both.</summary>
        private static Bezier4x3 Bridge(Bezier4x3 first, Bezier4x3 second, float u)
        {
            float3 p0 = first.a;
            float3 p3 = MathUtils.Position(second, u);
            float3 t0 = math.normalizesafe(MathUtils.StartTangent(first));
            float3 t3 = math.normalizesafe(MathUtils.Tangent(second, u));
            float length = MathUtils.Length(first) + MathUtils.Length(MathUtils.Cut(second, new Bounds1(0f, u)));
            float handle = length / 3f;
            return new Bezier4x3(p0, p0 + t0 * handle, p3 - t3 * handle, p3);
        }

        private static void Include(ref Bounds3 bounds, Bezier4x3 c)
        {
            bounds.min = math.min(bounds.min, math.min(math.min(c.a, c.b), math.min(c.c, c.d)));
            bounds.max = math.max(bounds.max, math.max(math.max(c.a, c.b), math.max(c.c, c.d)));
        }

        public static void Include(ref Bounds3 bounds, Segment s)
        {
            Include(ref bounds, s.m_Left);
            Include(ref bounds, s.m_Right);
        }

        /// <summary>
        /// Lengthens the transition between segment <paramref name="a"/> and segment <paramref name="b"/>
        /// (both node-oriented) to <paramref name="length"/> metres. <paramref name="shareA"/> is the part
        /// of the extra length taken out of segment a (0..1); the rest comes out of b, and whatever a
        /// short segment cannot give is taken from the other one.
        /// </summary>
        /// <param name="drivingDir">For one-way roads: the direction traffic drives in (xz). Ignored when <paramref name="keepSide"/> is 0.</param>
        /// <param name="keepSide">One-way roads: +1 keeps the driver's left road edge in line across the junction
        /// (lanes are added or dropped on the right), -1 keeps the right edge, 0 widens both sides evenly.</param>
        /// <param name="preferAligned">If one edge already lines up and the requested one does not, keep that one instead.</param>
        /// <param name="alignShareA">Part of the sideways move segment a takes when lining up an edge (0..1; b takes the rest).</param>
        /// <param name="alignGap">If given, the sideways offset of a from b (along the junction's left, looking from a to b) to
        /// close instead of the road edge's: used to line up two lanes rather than the road edges.</param>
        /// <param name="pull">
        /// 1 or 2: segment a or b runs on up to the node (its mouth moves to <paramref name="nodePosition"/>), so the
        /// transition starts at the node itself on that side rather than at the edge of the node area. For a stretch
        /// replaced with the taper outside it (1.13.5): the new road keeps its width right up to where it was split.
        /// </param>
        public static Result Apply(ref Segment a, ref Segment b, ref EdgeNodeGeometry nodeA, ref EdgeNodeGeometry nodeB, float length, float shareA, out float achieved, out float3 held, out float3 heldMiddle,
            float2 drivingDir = default, int keepSide = 0, bool preferAligned = false, float alignShareA = 0.5f, float alignGap = float.NaN,
            int pull = 0, float3 nodePosition = default, int hold = 0, Segment? pullIdeal = null)
        {
            achieved = 0f;
            held = float3.zero;
            heldMiddle = float3.zero;

            // Mouth corners. "Left" is the left side looking from the node into segment a; for segment b,
            // which runs the other way, that is its right side.
            var old = new Quad
            {
                AL = a.m_Left.a,
                AR = a.m_Right.a,
                BL = b.m_Right.a,
                BR = b.m_Left.a,
            };
            float3 centerA = (old.AL + old.AR) * 0.5f;
            float3 centerB = (old.BL + old.BR) * 0.5f;
            float2 dirA = math.normalizesafe((Center(a, 0.25f) - centerA).xz);
            float2 dirB = math.normalizesafe((Center(b, 0.25f) - centerB).xz);
            if (math.dot(dirA, dirB) > -0.75f)
            {
                return Result.Bend;
            }

            float2 axis = math.normalizesafe(dirB - dirA);
            float gap = math.dot((centerB - centerA).xz, axis);
            float sideGap = math.min(math.dot((old.BL - old.AL).xz, axis), math.dot((old.BR - old.AR).xz, axis));
            if (sideGap < 0.25f)
            {
                return Result.NoNodeGap;
            }
            if (gap >= length - 1f)
            {
                return Result.AlreadyLong;
            }

            // Pulling a mouth to the node shortens the transition there; the other side then gives the rest. Where it
            // cannot give it all (at most 78 % of its half of the segment, the other half being the next junction's),
            // the pulled side gives what is missing, measured from the node (1.13.6: 1.13.5 then pulled nothing, and
            // the taper started at the edge of the node area, further in than needed).
            float pullA = pull == 1 ? math.clamp(math.dot((nodePosition - centerA).xz, -dirA), 0f, gap * 0.9f) : 0f;
            float pullB = pull == 2 ? math.clamp(math.dot((nodePosition - centerB).xz, -dirB), 0f, gap * 0.9f) : 0f;
            float maxA = CenterLength(a) * 0.78f;
            float maxB = CenterLength(b) * 0.78f;
            float open = gap - pullA - pullB;
            float extra = length - open;
            float cutA = math.min(extra * math.saturate(shareA), maxA);
            float cutB = math.min(extra - cutA, maxB);
            cutA = math.min(extra - cutB, maxA);
            if (cutA + cutB < 2f)
            {
                return Result.TooShort;
            }

            // The heights the junction had (both roads and both node pieces): the taper stays within them.
            Bounds3 before = new Bounds3(new float3(float.MaxValue), new float3(float.MinValue));
            Include(ref before, a);
            Include(ref before, b);
            Include(ref before, nodeA.m_Left);
            Include(ref before, nodeA.m_Right);
            Include(ref before, nodeB.m_Left);
            Include(ref before, nodeB.m_Right);
            float2 heights = new float2(before.min.y, before.max.y);

            // Each mouth moves by its cut, less what it was pulled towards the node (cut back, or run on).
            // The side pulled to the node (pull) takes its shape from its own curve when given (pullIdeal, 1.17.9): from
            // the node, cut by what of the taper it takes. Extending its mouth along the way it pointed (ExtendFront)
            // carried any bend the game gave it near the node further sideways: on a 21 m stretch moved 4 m to the
            // cursor's side, its mouths ended 4.5 m off its line and the stretch pinched (2026-12-17).
            a = pull == 1 && pullIdeal.HasValue ? MoveFront(pullIdeal.Value, cutA) : MoveFront(a, cutA - pullA);
            b = pull == 2 && pullIdeal.HasValue ? MoveFront(pullIdeal.Value, cutB) : MoveFront(b, cutB - pullB);

            if (keepSide != 0 && math.lengthsq(drivingDir) > 0.5f)
            {
                AlignEdge(ref a, ref b, old, axis, drivingDir, keepSide, preferAligned, alignShareA, alignGap, hold, out held, out heldMiddle);
            }

            var remap = new Remap
            {
                Old = old,
                Left = Bridge(a.m_Left, b.m_Right),
                Right = Bridge(a.m_Right, b.m_Left),
            };
            nodeA = remap.Node(nodeA);
            nodeB = remap.Node(nodeB);
            CloseGap(ref nodeA, ref nodeB);
            // Running a mouth on towards the node follows the road's slope at the mouth, which past a crest is
            // above the road; a node piece point keeps its height above the old mouths' plane. Neither may lift
            // the junction above (or sink it below) what it was.
            a = ClampHeights(a, heights);
            b = ClampHeights(b, heights);
            nodeA = ClampHeights(nodeA, heights);
            nodeB = ClampHeights(nodeB, heights);
            achieved = open + cutA + cutB;
            return Result.Applied;
        }
    }
}
