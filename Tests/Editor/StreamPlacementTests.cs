using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using VRC.SDKBase;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class StreamPlacementTests
    {
        [Test]
        public void Manifest_GatesDownloads_AndAsksForPlacementOnlyWhenChanged()
        {
            var go = new GameObject("Stream");
            try
            {
                var s = go.AddComponent<Udon.OpenWorldStream>();
                s.world = go.AddComponent<Udon.OpenWorld>();
                s.world.blockData = new Texture2D(1, 1);
                s.entryUrls = new[] { new VRCUrl("https://example.github.io/a.png") };
                s.entryCenter = new[] { Vector3.zero };
                s.entryExtents = new[] { Vector3.one };
                s.placementUrl = new VRCUrl("https://example.github.io/blocks.bin");
                s.placementVersion = "abc";
                s._Init();
                Assert.AreEqual(Udon.OpenWorldStream.ManifestPending, s.manifestState);
                Assert.AreEqual(-1, s._Step(Vector3.zero), "nothing downloads before the manifest");

                s._ReadManifest("{\"format\":1,\"placement\":\"abc\"}");
                Assert.AreEqual(Udon.OpenWorldStream.ManifestOk, s.manifestState);
                Assert.IsFalse(s._PlacementWanted(), "shipped layout is current");

                s._ReadManifest("{\"format\":1,\"placement\":\"def\"}");
                Assert.IsTrue(s._PlacementWanted(), "layout changed after upload");

                s.world.blockData = null;
                s._ReadManifest("{\"format\":1,\"placement\":\"abc\"}");
                Assert.IsTrue(s._PlacementWanted(), "build shipped no layout");

                LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("Unknown stream manifest"));
                s._ReadManifest("<html>404</html>");
                Assert.AreEqual(Udon.OpenWorldStream.ManifestFailed, s.manifestState);
                Assert.AreEqual(Udon.OpenWorldStream.StateFailed, s.state[0], "offline: no image requests");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

    }
}
