using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    // The impostor shader repeats these formulas; if they break here, baked atlases and runtime sampling disagree.
    public class ImpostorMathTests
    {
        [Test]
        public void HemiOct_RoundTrips_OverUpperHemisphere()
        {
            var rng = new System.Random(7);
            for (int i = 0; i < 500; i++)
            {
                var v = new Vector3((float)rng.NextDouble() * 2 - 1, (float)rng.NextDouble(), (float)rng.NextDouble() * 2 - 1).normalized;
                Vector2 e = ImpostorBaker.VecToHemiOct(v);
                Assert.LessOrEqual(Mathf.Abs(e.x), 1.0001f);
                Assert.LessOrEqual(Mathf.Abs(e.y), 1.0001f);
                Assert.Less(Vector3.Distance(v, ImpostorBaker.HemiOctToVec(e)), 1e-4f);
            }
        }

        [Test]
        public void FrameGrid_CentreIsUp_CornersAreHorizon()
        {
            Assert.Less(Vector3.Distance(Vector3.up, ImpostorBaker.FrameDirection(4, 4, 9)), 1e-5f);
            Assert.AreEqual(0f, ImpostorBaker.FrameDirection(0, 0, 9).y, 1e-5f);
            Assert.AreEqual(0f, ImpostorBaker.FrameDirection(8, 8, 9).y, 1e-5f);
        }

        [Test]
        public void PageSizeFor_ShrinksPartPages_ToSmallestFittingPowerOfTwo()
        {
            Assert.AreEqual(2048, ImpostorBaker.PageSizeFor(64, 256)); // 8x8 tiles of 256
            Assert.AreEqual(1024, ImpostorBaker.PageSizeFor(16, 256)); // 4x4 fit 1024
            Assert.AreEqual(1024, ImpostorBaker.PageSizeFor(4, 512));  // 2x2 tiles of 512
            Assert.AreEqual(512, ImpostorBaker.PageSizeFor(1, 512));
            Assert.AreEqual(2048, ImpostorBaker.PageSizeFor(5, 512));  // 3 tiles per side don't fit 1024
        }

        [Test]
        public void FrameBasis_MatchesCaptureCameraAxes()
        {
            // The baker aims the camera with LookRotation(-d, up); the shader projects with (right, up).
            // Both must agree or every frame is mirrored.
            for (int iy = 0; iy < 8; iy++)
            for (int ix = 0; ix < 8; ix++)
            {
                Vector3 d = ImpostorBaker.FrameDirection(ix, iy, 8);
                ImpostorBaker.FrameBasis(d, out Vector3 right, out Vector3 up);
                Quaternion q = Quaternion.LookRotation(-d, up);
                Assert.Less(Vector3.Distance(q * Vector3.right, right), 1e-4f, "right " + ix + "," + iy);
                Assert.Less(Vector3.Distance(q * Vector3.up, up), 1e-4f, "up " + ix + "," + iy);
                Assert.AreEqual(0f, Vector3.Dot(right, d), 1e-4f);
            }
        }
    }
}
