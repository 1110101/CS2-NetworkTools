namespace NetworkTools.Tests {
    using Colossal.Mathematics;

    using NetworkTools.Systems.Tools.Utils;

    using NUnit.Framework;

    using Unity.Mathematics;

    [TestFixture]
    public class SlideNodeGeometryTests {
        /// <summary>An S-shaped road that climbs, cut in two by a node.</summary>
        private static readonly Bezier4x3 Road = new Bezier4x3(
            new float3(0f, 10f, 0f),
            new float3(60f, 12f, 0f),
            new float3(40f, 16f, 80f),
            new float3(120f, 20f, 80f));

        [TestCase(0.5f, 0.3f)]
        [TestCase(0.5f, 0.8f)]
        [TestCase(0.25f, 0.6f)]
        [TestCase(0.7f, 0.2f)]
        public void SlidingANodeOnOneCurveKeepsThatCurve(float nodeAt, float slideTo) {
            Split(nodeAt, out var before, out var after);
            ToLocal(nodeAt, slideTo, out var onBefore, out var t);

            SlideNodeGeometry.Slide(in before, in after, onBefore, t, out var newBefore, out var newAfter);

            Split(slideTo, out var wantedBefore, out var wantedAfter);
            Assert.That(Deviation(newBefore, wantedBefore), Is.LessThan(0.01f));
            Assert.That(Deviation(newAfter, wantedAfter), Is.LessThan(0.01f));
        }

        [TestCase(true, 0.4f)]
        [TestCase(false, 0.6f)]
        public void TheTwoCurvesStayJoinedAndKeepTheirFarEnds(bool onBefore, float t) {
            // Two curves that meet at a corner, which no single curve gives back
            var before = Straight(new float3(0f, 0f, 0f), new float3(50f, 2f, 0f));
            var after  = Straight(new float3(50f, 2f, 0f), new float3(80f, 5f, 40f));

            SlideNodeGeometry.Slide(in before, in after, onBefore, t, out var newBefore, out var newAfter);

            var target = MathUtils.Position(onBefore ? before : after, t);
            Assert.That(math.distance(newBefore.a, before.a), Is.LessThan(0.0001f));
            Assert.That(math.distance(newAfter.d, after.d), Is.LessThan(0.0001f));
            Assert.That(math.distance(newBefore.d, target), Is.LessThan(0.001f));
            Assert.That(math.distance(newAfter.a, target), Is.LessThan(0.001f));

            // The edge that grew stays close to the corner it now holds
            var grown = onBefore ? newAfter : newBefore;
            Assert.That(MathUtils.Distance(grown.xz, before.d.xz, out _), Is.LessThan(6f));
        }

        [Test]
        public void ANodeLeftInPlaceChangesNothing() {
            Split(0.5f, out var before, out var after);

            SlideNodeGeometry.Slide(in before, in after, true, 1f, out var newBefore, out var newAfter);

            Assert.That(Deviation(newBefore, before), Is.EqualTo(0f));
            Assert.That(Deviation(newAfter, after), Is.EqualTo(0f));
        }

        [Test]
        public void ProjectionPicksTheCurveUnderThePointAndStaysOffTheFarNodes() {
            Split(0.5f, out var before, out var after);

            var onAfterPoint = MathUtils.Position(after, 0.5f);
            SlideNodeGeometry.Project(in before, in after, onAfterPoint.xz, out var onBefore, out var t);
            Assert.That(onBefore, Is.False);
            Assert.That(t, Is.EqualTo(0.5f).Within(0.01f));

            // A point past the far node of the first curve stops short of it
            SlideNodeGeometry.Project(in before, in after, new float2(-50f, 0f), out onBefore, out t);
            Assert.That(onBefore, Is.True);
            Assert.That(t, Is.GreaterThan(0f));
            var left = MathUtils.Length(MathUtils.Cut(before, new Bounds1(0f, t)));
            Assert.That(left, Is.GreaterThan(SlideNodeGeometry.MinEdgeLength * 0.5f));
        }

        private static void Split(float at, out Bezier4x3 before, out Bezier4x3 after) {
            before = MathUtils.Cut(Road, new Bounds1(0f, at));
            after  = MathUtils.Cut(Road, new Bounds1(at, 1f));
        }

        /// <summary>
        ///     Turns a position on the whole road into one on the half it falls on.
        /// </summary>
        private static void ToLocal(float nodeAt, float slideTo, out bool onBefore, out float t) {
            onBefore = slideTo <= nodeAt;
            t        = onBefore ? slideTo / nodeAt : (slideTo - nodeAt) / (1f - nodeAt);
        }

        private static Bezier4x3 Straight(float3 start, float3 end) {
            return new Bezier4x3(start, math.lerp(start, end, 1f / 3f), math.lerp(start, end, 2f / 3f), end);
        }

        /// <summary>
        ///     Largest distance between two curves at the same curve positions.
        /// </summary>
        private static float Deviation(Bezier4x3 curve, Bezier4x3 wanted) {
            var worst = 0f;
            for (var i = 0; i <= 20; i++) {
                var t = i / 20f;
                worst = math.max(worst, math.distance(MathUtils.Position(curve, t), MathUtils.Position(wanted, t)));
            }

            return worst;
        }
    }
}
