using LogicCuteGuy.OpenWorld.Editor;
using LogicCuteGuy.DigHoleIt.Udon;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class TerrainTests
    {
        private GameObject _root;
        private Udon.OpenWorld _w;
        private DigZoneRuntime _zone;
        private Transform _chunks;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 4;
            _w.chunksZ = 4;
            var zone = new GameObject("Zone");
            zone.transform.SetParent(_root.transform, false);
            _zone = zone.AddComponent<DigZoneRuntime>();
            _zone.chunkCells = 4;
            _zone.voxelSize = 1f;
            _chunks = new GameObject("Chunks").transform;
            _chunks.SetParent(zone.transform, false);
            _zone.chunkTemplate = Chunk(Vector3.zero);
            _zone.chunkTemplate.SetActive(false);
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_root);

        private GameObject Chunk(Vector3 pos)
        {
            var go = new GameObject("Chunk");
            go.transform.SetParent(_chunks, false);
            go.transform.position = pos;
            go.AddComponent<MeshCollider>();
            return go;
        }

        private Renderer Detail(Vector3 pos)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(go.GetComponent<Collider>());
            go.transform.SetParent(_zone.transform, false);
            go.transform.position = pos;
            return go.GetComponent<Renderer>();
        }

        [Test]
        public void CollidersOnlyInNearRings_DetailsInsideMidRings_RuntimeChunksPickedUp()
        {
            Collider a = Chunk(new Vector3(0f, 0f, 0f)).GetComponent<Collider>();    // centre (2,2,2): chunk (0,0)
            Collider b = Chunk(new Vector3(12f, 0f, 2f)).GetComponent<Collider>();   // chunk (1,0)
            Collider c = Chunk(new Vector3(32f, 0f, 32f)).GetComponent<Collider>();  // chunk (3,3)
            Renderer d1 = Detail(new Vector3(15f, 0f, 5f));
            Renderer d2 = Detail(new Vector3(35f, 0f, 35f));
            _zone.detailRenderers = new[] { (MeshRenderer)d1, (MeshRenderer)d2 };
            var terrain = _root.AddComponent<Udon.ChunkTerrain>();
            terrain.world = _w;
            terrain.zones = new[] { _zone };

            _w.chunkRoots = new Transform[16]; // no chunk content: terrain only
            _w._Init(0, 1, 100);
            Assert.IsFalse(_w._HasCenter());
            _w._Refresh(new Vector3(5f, 0f, 5f)); // chunk (0,0): near; ring 1 mid; beyond off
            Assert.IsTrue(_w._HasCenter());
            terrain._Rebuild();
            terrain._Check(100);
            Assert.IsTrue(a.enabled);
            Assert.IsFalse(b.enabled, "mid ring: no collider");
            Assert.IsFalse(c.enabled);
            Assert.IsTrue(d1.enabled, "details drawn in the mid ring");
            Assert.IsFalse(d2.enabled);

            _w._Refresh(new Vector3(35f, 0f, 35f)); // chunk (3,3)
            terrain._Check(100);
            Assert.IsFalse(a.enabled);
            Assert.IsTrue(c.enabled);
            Assert.IsFalse(d1.enabled);
            Assert.IsTrue(d2.enabled);

            // The zone dug a new chunk: a copy of the template, far from the player now.
            var copy = Object.Instantiate(_zone.chunkTemplate, _chunks);
            copy.transform.position = new Vector3(4f, 0f, 0f);
            copy.SetActive(true);
            terrain._Rebuild();
            terrain._Check(100);
            Assert.IsFalse(copy.GetComponent<Collider>().enabled);
            Assert.IsTrue(c.enabled);
            Assert.IsTrue(_zone.chunkTemplate.GetComponent<Collider>().enabled, "template left alone");
        }

        [Test]
        public void Assign_KeepsTerrainAndZonesOutOfChunks_AndBindsChunkTerrain()
        {
            var ground = new GameObject("Terrain");
            ground.transform.SetParent(_root.transform, false);
            ground.transform.position = new Vector3(5f, 0f, 5f);
            ground.AddComponent<Terrain>();
            _zone.transform.position = new Vector3(15f, 0f, 15f);
            var prop = GameObject.CreatePrimitive(PrimitiveType.Cube);
            prop.transform.SetParent(_root.transform, false);
            prop.transform.position = new Vector3(5f, 0f, 5f);

            ChunkAssigner.Assign(_w);
            Assert.AreEqual(_root.transform, ground.transform.parent);
            Assert.AreEqual(_root.transform, _zone.transform.parent);
            Assert.AreEqual("Chunk_0_0", prop.transform.parent.name);
            var terrain = _root.GetComponent<Udon.ChunkTerrain>();
            Assert.IsNotNull(terrain);
            Assert.AreEqual(_w, terrain.world);
            Assert.AreEqual(new[] { _zone }, terrain.zones);

            Object.DestroyImmediate(_zone.gameObject);
            ChunkAssigner.Assign(_w);
            Assert.IsNull(_root.GetComponent<Udon.ChunkTerrain>(), "no zones left: removed");
        }
    }
}
