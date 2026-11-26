using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class EntityTests
    {
        private GameObject _root;
        private Udon.OpenWorld _w;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 4;
            _w.chunksZ = 4;
            _w.regionChunks = 2; // 2x2 regions
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_root);

        private Udon.BlockEntityToggle Entity(string name, Vector3 pos, int initial, out GameObject lamp)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(_root.transform, false);
            go.transform.position = pos;
            var e = go.AddComponent<Udon.BlockEntityToggle>();
            e.initialState = initial;
            lamp = new GameObject(name + "_Lamp");
            lamp.transform.SetParent(go.transform, false);
            e.onObjects = new[] { lamp };
            return e;
        }

        private static void Enable(Udon.BlockEntity e) =>
            typeof(Udon.BlockEntity).GetMethod("OnEnable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .Invoke(e, null);

        [Test]
        public void Assign_BakesOneManagerPerRegionWithEntities_AndRemovesEmptyOnes()
        {
            var a = Entity("A", new Vector3(5f, 0f, 5f), 1, out _);   // chunk (0,0) -> region (0,0)
            var b = Entity("B", new Vector3(15f, 0f, 15f), 0, out _); // chunk (1,1) -> region (0,0)
            var c = Entity("C", new Vector3(35f, 0f, 35f), 7, out _); // chunk (3,3) -> region (1,1)
            ChunkAssigner.Assign(_w);

            Assert.IsNotNull(_w.regionRoot);
            Assert.AreEqual(2, _w.regionRoot.childCount);
            Udon.ChunkRegionState r0 = _w.regionRoot.Find("Region_0_0").GetComponent<Udon.ChunkRegionState>();
            Udon.ChunkRegionState r3 = _w.regionRoot.Find("Region_1_1").GetComponent<Udon.ChunkRegionState>();
            Assert.AreEqual(2, r0.entities.Length);
            Assert.AreEqual(r0, a.region);
            Assert.AreEqual(r0, b.region);
            Assert.AreEqual(a, r0.entities[a.index]);
            Assert.AreEqual(b, r0.entities[b.index]);
            Assert.AreEqual(new byte[] { 7 }, r3.initialStates);
            Assert.AreEqual(0, c.index);

            Object.DestroyImmediate(c.gameObject);
            ChunkAssigner.Assign(_w);
            Assert.AreEqual(1, _w.regionRoot.childCount, "region (1,1) lost its only entity");
            Assert.IsNotNull(_w.regionRoot.Find("Region_0_0"));

            Object.DestroyImmediate(a.gameObject);
            Object.DestroyImmediate(b.gameObject);
            ChunkAssigner.Assign(_w);
            Assert.IsNull(_w.regionRoot, "no entities left: no managers");
        }

        [Test]
        public void State_ShowsOnActiveEntities_StreamedOutOnesCatchUpOnEnable_AndDeserializationApplies()
        {
            var a = Entity("A", new Vector3(5f, 0f, 5f), 1, out GameObject lampA);
            var b = Entity("B", new Vector3(15f, 0f, 15f), 0, out GameObject lampB);
            ChunkAssigner.Assign(_w);
            Udon.ChunkRegionState region = a.region;
            region._Init();
            Enable(a);
            Enable(b);
            Assert.IsTrue(lampA.activeSelf, "initial state 1");
            Assert.IsFalse(lampB.activeSelf);
            Assert.AreEqual(1, a._GetState());

            region._Set(b.index, 1); // owner-side change
            Assert.IsTrue(lampB.activeSelf);

            // A's chunk streams out; its state changes meanwhile; it catches up when the chunk comes back.
            a.transform.parent.gameObject.SetActive(false);
            region._Set(a.index, 0);
            Assert.IsTrue(lampA.activeSelf, "inactive entity is not touched");
            a.transform.parent.gameObject.SetActive(true);
            Enable(a);
            Assert.IsFalse(lampA.activeSelf);

            // A remote owner's serialization arrives.
            region.states[a.index] = 1;
            region.states[b.index] = 0;
            region.OnDeserialization();
            Assert.IsTrue(lampA.activeSelf);
            Assert.IsFalse(lampB.activeSelf);
            Assert.AreEqual(0, b._GetState());
        }

        [Test]
        public void EntityOutsideAnyRegion_KeepsLocalState()
        {
            var e = Entity("Far", new Vector3(500f, 0f, 500f), 0, out GameObject lamp); // outside the grid
            ChunkAssigner.Assign(_w);
            Assert.IsNull(e.region);
            e._SetState(1);
            Assert.AreEqual(1, e._GetState());
            Assert.IsTrue(lamp.activeSelf);
        }

        private Udon.ChunkEntity Mover(string name, Transform parent, Vector3 pos, out GameObject body)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = pos;
            var e = go.AddComponent<Udon.ChunkEntity>();
            body = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            body.transform.SetParent(go.transform, false);
            e.body = body;
            return e;
        }

        [Test]
        public void ChunkEntities_StayOutOfChunkRoots_AndPoolsAreBaked()
        {
            Entity("Switch", new Vector3(5f, 0f, 5f), 0, out _); // gives the grid a chunk root
            var free = Mover("Npc", _root.transform, new Vector3(15f, 0f, 5f), out _);
            var poolGo = new GameObject("Pool");
            poolGo.transform.SetParent(_root.transform, false);
            var pool = poolGo.AddComponent<Udon.ChunkEntityPool>();
            var p0 = Mover("P0", poolGo.transform, new Vector3(25f, 0f, 5f), out _);
            var p1 = Mover("P1", poolGo.transform, new Vector3(25f, 0f, 5f), out _);
            ChunkAssigner.Assign(_w);

            Assert.AreEqual(_root.transform, free.transform.parent, "a free entity is never put into a chunk root");
            Assert.AreEqual(_root.transform, poolGo.transform.parent, "nor is a pool of them");
            Assert.AreEqual(3, _w.entities.Length);
            Assert.AreEqual(_w, free.world);
            Assert.IsNull(free.pool);
            Assert.AreEqual(new[] { p0, p1 }, pool.entities);
            Assert.AreEqual(new[] { p0.gameObject, p1.gameObject }, pool.objectPool.Pool);
            Assert.AreEqual(pool, p1.pool);
            Assert.AreEqual(1, p1.poolIndex);
        }

        [Test]
        public void ChunkEntities_AreCulledByTheRings_AlsoInEmptyChunks()
        {
            Entity("Switch", new Vector3(5f, 0f, 5f), 0, out _);
            var near = Mover("Near", _root.transform, new Vector3(15f, 0f, 5f), out GameObject nearBody); // empty chunk (1,0)
            var mid = Mover("Mid", _root.transform, new Vector3(25f, 0f, 5f), out GameObject midBody);    // ring 2
            var far = Mover("Far", _root.transform, new Vector3(35f, 0f, 35f), out GameObject farBody);   // ring 3
            ChunkAssigner.Assign(_w);
            _w._Init(1, 2, 16);
            Assert.AreEqual(Udon.OpenWorld.StateOff, _w.StateAt(near.transform.position), "nothing is known before a refresh");
            _w._Refresh(new Vector3(5f, 0f, 5f));
            _w._CullEntities(_w.entities.Length);
            Assert.AreEqual(Udon.OpenWorld.StateNear, near.ring);
            Assert.AreEqual(Udon.OpenWorld.StateMid, mid.ring);
            Assert.AreEqual(Udon.OpenWorld.StateOff, far.ring);
            Assert.IsTrue(nearBody.activeSelf);
            Assert.IsTrue(midBody.activeSelf);
            Assert.IsFalse(farBody.activeSelf);

            // It walks next to the player: shown again; the check is round robin, so a few frames' worth.
            far.transform.position = new Vector3(5f, 0f, 15f);
            _w._CullEntities(1);
            _w._CullEntities(1);
            _w._CullEntities(1);
            Assert.AreEqual(Udon.OpenWorld.StateNear, far.ring);
            Assert.IsTrue(farBody.activeSelf);
        }
    }
}
