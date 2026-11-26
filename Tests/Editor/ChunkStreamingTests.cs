using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class ChunkStreamingTests
    {
        private const int PerFrame = 3;
        private GameObject _root;
        private Udon.OpenWorld _w;

        [SetUp]
        public void SetUp()
        {
            // 10x10 chunks of 10 m, one cube (with a BoxCollider) in every chunk.
            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 10;
            _w.chunksZ = 10;
            for (int z = 0; z < 10; z++)
            for (int x = 0; x < 10; x++)
            {
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube).transform;
                cube.SetParent(_root.transform, false);
                cube.position = new Vector3(x * 10f + 5f, 0f, z * 10f + 5f);
            }
            ChunkAssigner.Assign(_w);
            _w._Init(1, 2, PerFrame);
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_root);

        private static Vector3 At(int x, int z) => new Vector3(x * 10f + 5f, 0f, z * 10f + 5f);

        private void Drain()
        {
            for (int guard = 0; guard < 1000; guard++)
            {
                int applied = _w._Process(PerFrame);
                Assert.LessOrEqual(applied, PerFrame, "time slicing");
                if (applied == 0)
                {
                    _w._SyncColliders(int.MaxValue);
                    return;
                }
            }
            Assert.Fail("queue never drained");
        }

        private void AssertChunk(int x, int z, byte state)
        {
            int i = z * 10 + x;
            Assert.AreEqual(state, _w.state[i], "state of chunk " + x + "," + z);
            Transform root = _w.chunkRoots[i];
            Assert.AreEqual(state != Udon.OpenWorld.StateOff, root.gameObject.activeSelf, "active " + x + "," + z);
            if (state != Udon.OpenWorld.StateOff)
                Assert.AreEqual(state == Udon.OpenWorld.StateNear, root.GetComponentInChildren<Collider>(true).enabled,
                    "collider " + x + "," + z);
        }

        [Test]
        public void Init_TurnsEverythingOff_AndCollidersAreBaked()
        {
            Assert.AreEqual(101, _w.colliderStart.Length);
            Assert.AreEqual(100, _w.chunkColliders.Length);
            AssertChunk(0, 0, Udon.OpenWorld.StateOff);
        }

        [Test]
        public void Refresh_AppliesNearestFirst_ThenRings()
        {
            _w._Refresh(At(5, 5));
            Assert.AreEqual(1, _w._Process(1));
            AssertChunk(5, 5, Udon.OpenWorld.StateNear);

            Drain();
            AssertChunk(6, 6, Udon.OpenWorld.StateNear);
            AssertChunk(7, 5, Udon.OpenWorld.StateMid);
            AssertChunk(3, 3, Udon.OpenWorld.StateMid);
            AssertChunk(8, 5, Udon.OpenWorld.StateOff);
            AssertChunk(0, 0, Udon.OpenWorld.StateOff);
        }

        [Test]
        public void Moving_UpdatesOnlyChangedChunks()
        {
            _w._Refresh(At(5, 5));
            Drain();
            _w._Refresh(At(6, 6));
            while (_w._Process(1) > 0)
            {
                int active = 0;
                foreach (Transform r in _w.chunkRoots) if (r.gameObject.activeSelf) active++;
                Assert.LessOrEqual(active, 25, "leaving chunks go off before entering ones come on");
            }
            _w._Refresh(At(6, 5));
            Drain();
            AssertChunk(3, 5, Udon.OpenWorld.StateOff);
            AssertChunk(4, 5, Udon.OpenWorld.StateMid);
            AssertChunk(5, 5, Udon.OpenWorld.StateNear);
            AssertChunk(8, 5, Udon.OpenWorld.StateMid);

            _w._Refresh(At(6, 5));
            Assert.AreEqual(0, _w._Process(PerFrame), "same chunk: nothing queued");
        }

        [Test]
        public void FarOutsideGrid_TurnsEverythingOff()
        {
            _w._Refresh(At(5, 5));
            Drain();
            _w._Refresh(new Vector3(-500f, 0f, -500f));
            Drain();
            for (int z = 0; z < 10; z++)
            for (int x = 0; x < 10; x++)
                AssertChunk(x, z, Udon.OpenWorld.StateOff);
        }

        [Test]
        public void HeavyChunk_SplitsIntoParts_SwitchedOnOnePerFrame()
        {
            // 250 more cubes (500 renderers + colliders) in chunk 5,5: three parts of <= PartWeight.
            for (int k = 0; k < 250; k++)
            {
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube).transform;
                cube.SetParent(_root.transform, false);
                cube.position = At(5, 5) + new Vector3(k % 10 * 0.5f - 2f, 0f, k / 10 * 0.2f - 2f);
            }
            ChunkAssigner.Assign(_w);
            _w._Init(1, 2, PerFrame);
            int i = 55;
            Assert.AreEqual(3, _w.partStart[i + 1] - _w.partStart[i]);
            Assert.AreEqual(0, _w.partStart[i] - _w.partStart[0], "light chunks have none");
            GameObject part = _w.chunkParts[_w.partStart[i]];
            Assert.AreSame(_w.chunkRoots[i], part.transform.parent);
            Assert.IsFalse(part.activeSelf, "off until its chunk is on");

            _w._Refresh(At(5, 5));
            Drain();
            Assert.IsTrue(_w.chunkRoots[i].gameObject.activeSelf);
            Assert.IsFalse(part.activeSelf, "the chunk alone, parts follow");
            Assert.AreEqual(1, _w._ProcessParts(1));
            Assert.IsTrue(part.activeSelf);
            Assert.AreEqual(2, _w._ProcessParts(5));
            Assert.AreEqual(0, _w._ProcessParts(5));

            _w._Refresh(At(0, 9)); // chunk 5,5 off: its parts too, so the next switch-on spreads again
            Drain();
            Assert.IsFalse(_w.chunkRoots[i].gameObject.activeSelf);
            Assert.IsFalse(part.activeSelf);
            _w._Refresh(At(5, 5));
            Drain();
            Assert.AreEqual(3, _w._ProcessParts(5));

            // Colliders of a near chunk that isn't the player's switch over frames.
            _w._Refresh(At(7, 5)); // 5,5 mid: colliders off
            Drain();
            _w._Refresh(At(6, 5)); // 5,5 near
            while (_w._Process(PerFrame) > 0) { }
            _w._SyncColliders(64);
            int on = 0;
            for (int c = _w.colliderStart[i]; c < _w.colliderStart[i + 1]; c++) if (_w.chunkColliders[c].enabled) on++;
            Assert.LessOrEqual(on, 64);
            _w._SyncColliders(int.MaxValue);
            AssertChunk(5, 5, Udon.OpenWorld.StateNear);
            for (int c = _w.colliderStart[i]; c < _w.colliderStart[i + 1]; c++) Assert.IsTrue(_w.chunkColliders[c].enabled);
        }
    }
}
