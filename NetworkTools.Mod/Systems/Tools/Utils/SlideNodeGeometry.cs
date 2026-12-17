namespace NetworkTools.Systems.Tools.Utils {
    using Colossal.Mathematics;
    using Unity.Mathematics;

    /// <summary>
    ///     Geometry of the Slide Node tool: moving the node between two edges along them.
    ///     Both curves are path-ordered: <c>before</c> ends at the node, <c>after</c> starts at it.
    ///     The edge the node slides into is cut, which keeps its shape exactly.
    ///     The other edge grows by the cut piece: one curve is fitted to the two.
    /// </summary>
    internal static class SlideNodeGeometry {
        /// <summary>
        ///     Shortest edge the slide leaves on either side of the node, in meters.
        /// </summary>
        public const float MinEdgeLength = 4f;

        /// <summary>
        ///     Samples taken on each of the two curves a fitted curve replaces.
        /// </summary>
        private const int SamplesPerCurve = 8;

        /// <summary>
        ///     Finds the place on the two curves closest to a point, in the XZ plane.
        /// </summary>
        /// <param name="before">Curve that ends at the node.</param>
        /// <param name="after">Curve that starts at the node.</param>
        /// <param name="point">The point to project.</param>
        /// <param name="onBefore">True when the place is on <paramref name="before" />.</param>
        /// <param name="t">Curve position of the place, kept away from the far nodes.</param>
        public static void Project(
            in Bezier4x3 before,
            in Bezier4x3 after,
            float2       point,
            out bool     onBefore,
            out float    t) {
            var distanceBefore = MathUtils.Distance(before.xz, point, out var tBefore);
            var distanceAfter  = MathUtils.Distance(after.xz, point, out var tAfter);

            onBefore = distanceBefore <= distanceAfter;
            t        = Clamp(in before, in after, onBefore, onBefore ? tBefore : tAfter);
        }

        /// <summary>
        ///     Keeps a slide position far enough from the far node for an edge to remain there.
        /// </summary>
        /// <param name="before">Curve that ends at the node.</param>
        /// <param name="after">Curve that starts at the node.</param>
        /// <param name="onBefore">True when the position is on <paramref name="before" />.</param>
        /// <param name="t">Curve position to clamp.</param>
        /// <returns>The clamped curve position.</returns>
        public static float Clamp(in Bezier4x3 before, in Bezier4x3 after, bool onBefore, float t) {
            if (onBefore) {
                var margin = Margin(MathUtils.Length(before));

                return math.clamp(t, margin, 1f);
            } else {
                var margin = Margin(MathUtils.Length(after));

                return math.clamp(t, 0f, 1f - margin);
            }
        }

        /// <summary>
        ///     Computes the two curves once the node is at a position on one of them.
        /// </summary>
        /// <param name="before">Curve that ends at the node.</param>
        /// <param name="after">Curve that starts at the node.</param>
        /// <param name="onBefore">True when the node slides onto <paramref name="before" />.</param>
        /// <param name="t">Curve position of the node on that curve.</param>
        /// <param name="newBefore">The curve that ends at the moved node.</param>
        /// <param name="newAfter">The curve that starts at the moved node.</param>
        public static void Slide(
            in Bezier4x3  before,
            in Bezier4x3  after,
            bool          onBefore,
            float         t,
            out Bezier4x3 newBefore,
            out Bezier4x3 newAfter) {
            t = math.saturate(t);

            if (onBefore) {
                if (t >= 1f) {
                    newBefore = before;
                    newAfter  = after;
                    return;
                }

                newBefore = MathUtils.Cut(before, new Bounds1(0f, t));
                newAfter  = Fit(MathUtils.Cut(before, new Bounds1(t, 1f)), in after);
            } else {
                if (t <= 0f) {
                    newBefore = before;
                    newAfter  = after;
                    return;
                }

                newBefore = Fit(in before, MathUtils.Cut(after, new Bounds1(0f, t)));
                newAfter  = MathUtils.Cut(after, new Bounds1(t, 1f));
            }
        }

        /// <summary>
        ///     Fits one curve to two consecutive ones.
        ///     It keeps their outer ends and the directions they have there.
        ///     Two halves of one curve give that curve back; anything else is the closer of that
        ///     reconstruction and a least-squares fit.
        /// </summary>
        /// <param name="first">The first curve.</param>
        /// <param name="second">The second curve, which starts where the first one ends.</param>
        /// <returns>The fitted curve.</returns>
        public static Bezier4x3 Fit(in Bezier4x3 first, in Bezier4x3 second) {
            var start = first.a;
            var end   = second.d;
            var chord = end - start;
            var span  = math.length(chord);

            if (span < 0.01f) {
                return new Bezier4x3(start, start, end, end);
            }

            var chordDirection = chord / span;
            var startDirection = Direction(first.b - first.a, first.c - first.a, first.d - first.a, chordDirection);
            var endDirection   = Direction(second.d - second.c, second.d - second.b, second.d - second.a, chordDirection);

            var fallback = Build(start, end, startDirection, endDirection, span / 3f, span / 3f);
            var best     = fallback;
            var bestError = Error(in fallback, in first, in second);

            if (TryRejoin(in first, in second, startDirection, endDirection, out var rejoined)) {
                var error = Error(in rejoined, in first, in second);
                if (error < bestError) {
                    best      = rejoined;
                    bestError = error;
                }
            }

            if (TryLeastSquares(in first, in second, startDirection, endDirection, out var fitted)) {
                var error = Error(in fitted, in first, in second);
                if (error < bestError) {
                    best = fitted;
                }
            }

            return best;
        }

        /// <summary>
        ///     Undoes a split: the curve whose two halves, cut where their handles say, are the two.
        /// </summary>
        private static bool TryRejoin(
            in Bezier4x3  first,
            in Bezier4x3  second,
            float3        startDirection,
            float3        endDirection,
            out Bezier4x3 curve) {
            curve = default;

            // The handles on each side of a split are in the ratio of the two parts.
            var inLength  = math.distance(first.c, first.d);
            var outLength = math.distance(second.a, second.b);
            var total     = inLength + outLength;

            if (total < 0.001f) {
                return false;
            }

            var split = inLength / total;

            if (split < 0.02f || split > 0.98f) {
                return false;
            }

            var startHandle = math.distance(first.a, first.b) / split;
            var endHandle   = math.distance(second.c, second.d) / (1f - split);

            curve = Build(first.a, second.d, startDirection, endDirection, startHandle, endHandle);
            return true;
        }

        /// <summary>
        ///     Least-squares handle lengths for fixed ends and end directions, over points sampled
        ///     on the two curves and placed by chord length.
        /// </summary>
        private static bool TryLeastSquares(
            in Bezier4x3  first,
            in Bezier4x3  second,
            float3        startDirection,
            float3        endDirection,
            out Bezier4x3 curve) {
            curve = default;

            var start = first.a;
            var end   = second.d;
            var count = SamplesPerCurve * 2;

            var total    = 0f;
            var previous = start;
            for (var i = 1; i <= count; i++) {
                var point = Sample(in first, in second, i);
                total    += math.distance(previous, point);
                previous =  point;
            }

            if (total < 0.01f) {
                return false;
            }

            var c11 = 0f;
            var c12 = 0f;
            var c22 = 0f;
            var x1  = 0f;
            var x2  = 0f;

            var travelled = 0f;
            previous = start;
            for (var i = 1; i < count; i++) {
                var point = Sample(in first, in second, i);
                travelled += math.distance(previous, point);
                previous  =  point;

                var u  = travelled / total;
                var v  = 1f - u;
                var b0 = v * v * v;
                var b1 = 3f * u * v * v;
                var b2 = 3f * u * u * v;
                var b3 = u * u * u;

                var a1   = startDirection * b1;
                var a2   = -endDirection * b2;
                var rest = point - (start * (b0 + b1)) - (end * (b2 + b3));

                c11 += math.dot(a1, a1);
                c12 += math.dot(a1, a2);
                c22 += math.dot(a2, a2);
                x1  += math.dot(a1, rest);
                x2  += math.dot(a2, rest);
            }

            var determinant = (c11 * c22) - (c12 * c12);

            if (math.abs(determinant) < 1e-6f) {
                return false;
            }

            var startHandle = ((x1 * c22) - (x2 * c12)) / determinant;
            var endHandle   = ((c11 * x2) - (c12 * x1)) / determinant;
            var shortest    = total * 0.01f;

            if (!(startHandle > shortest) || !(endHandle > shortest) || startHandle > total * 2f || endHandle > total * 2f) {
                return false;
            }

            curve = Build(start, end, startDirection, endDirection, startHandle, endHandle);
            return true;
        }

        /// <summary>
        ///     Summed squared XZ distance from the points sampled on the two curves to a candidate.
        /// </summary>
        private static float Error(in Bezier4x3 candidate, in Bezier4x3 first, in Bezier4x3 second) {
            var flat  = candidate.xz;
            var count = SamplesPerCurve * 2;
            var error = 0f;

            for (var i = 1; i < count; i++) {
                var point    = Sample(in first, in second, i);
                var distance = MathUtils.Distance(flat, point.xz, out var t);
                var height   = MathUtils.Position(candidate, t).y - point.y;

                error += (distance * distance) + (height * height);
            }

            return error;
        }

        /// <summary>
        ///     Point <paramref name="index" /> of the samples along the two curves, 0 at the start
        ///     of the first one and twice <see cref="SamplesPerCurve" /> at the end of the second.
        /// </summary>
        private static float3 Sample(in Bezier4x3 first, in Bezier4x3 second, int index) {
            return index <= SamplesPerCurve
                       ? MathUtils.Position(first, (float)index / SamplesPerCurve)
                       : MathUtils.Position(second, (float)(index - SamplesPerCurve) / SamplesPerCurve);
        }

        private static Bezier4x3 Build(
            float3 start,
            float3 end,
            float3 startDirection,
            float3 endDirection,
            float  startHandle,
            float  endHandle) {
            return new Bezier4x3(
                start,
                start + (startDirection * startHandle),
                end - (endDirection * endHandle),
                end);
        }

        /// <summary>
        ///     Direction of a curve at one end: the first of the given offsets that has a length.
        /// </summary>
        private static float3 Direction(float3 handle, float3 next, float3 chord, float3 fallback) {
            if (math.lengthsq(handle) > 1e-6f) {
                return math.normalize(handle);
            }

            if (math.lengthsq(next) > 1e-6f) {
                return math.normalize(next);
            }

            return math.normalizesafe(chord, fallback);
        }

        private static float Margin(float length) {
            return length > 0.01f ? math.min(0.5f, MinEdgeLength / length) : 0.5f;
        }
    }
}
