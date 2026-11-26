using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class TerrainTreeTests
    {
        private const string TreePath = "Assets/OpenWorldTestTmp_Tree.prefab";
        private GameObject _root;
        private GameObject _tree;
        private Udon.OpenWorld _w;
        private Terrain _terrain;

        [SetUp]
        public void SetUp()
        {
            // Tree with two LODs (cube, sphere) and a trunk collider (the Terrain keeps making that one).
            var t = new GameObject("Tree");
            t.AddComponent<CapsuleCollider>();
            var lod0 = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var lod1 = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            Object.DestroyImmediate(lod0.GetComponent<Collider>());
            Object.DestroyImmediate(lod1.GetComponent<Collider>());
            lod0.transform.SetParent(t.transform, false);
            lod1.transform.SetParent(t.transform, false);
            t.AddComponent<LODGroup>().SetLODs(new[]
            {
                new LOD(0.5f, new Renderer[] { lod0.GetComponent<Renderer>() }),
                new LOD(0.1f, new Renderer[] { lod1.GetComponent<Renderer>() }),
            });
            _tree = PrefabUtility.SaveAsPrefabAsset(t, TreePath);
            Object.DestroyImmediate(t);

            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 4;
            _w.chunksZ = 4;

            var data = new TerrainData { heightmapResolution = 33, size = new Vector3(40f, 10f, 40f) };
            data.treePrototypes = new[] { new TreePrototype { prefab = _tree } };
            data.SetTreeInstances(new[]
            {
                Tree(0.05f, 0.05f), Tree(0.2f, 0.1f),  // chunk (0,0)
                Tree(0.6f, 0.1f),                      // chunk (2,0)
                Tree(0.9f, 0.9f),                      // chunk (3,3)
            }, false);
            var go = Terrain.CreateTerrainGameObject(data);
            go.transform.SetParent(_root.transform, false);
            _terrain = go.GetComponent<Terrain>();
        }

        private static TreeInstance Tree(float x, float z) => new TreeInstance
        {
            position = new Vector3(x, 0f, z), prototypeIndex = 0, widthScale = 1f, heightScale = 2f,
            rotation = 0.5f, color = Color.white, lightmapColor = Color.white,
        };

        [TearDown]
        public void TearDown()
        {
            TerrainData data = _terrain.terrainData;
            Object.DestroyImmediate(_root);
            if (_terrain != null) Object.DestroyImmediate(_terrain.gameObject); // moved out of the world by a test
            Object.DestroyImmediate(data);
            AssetDatabase.DeleteAsset(TreePath);
        }

        [Test]
        public void Assign_TurnsTerrainTreesIntoLodBlocks_AndRegenerates()
        {
            ChunkAssigner.Assign(_w);
            ChunkAssigner.Assign(_w); // a second run replaces the trees, never duplicates them

            CollectionAssert.Contains(OpenWorldSettingsEditor.Of(_w).blockPrefabs, _tree);
            Assert.AreEqual(2, _w.blockMeshes.Length, "one type per LOD level (cube, sphere)");
            Assert.AreEqual(4, _w.blockTypeTotal[0]);
            Assert.AreEqual(4, _w.blockTypeTotal[1]);
            Assert.AreEqual(0f, _w.blockLodNear[0], "LOD 0 starts at the camera");
            Assert.Greater(_w.blockLodNear[1], 0f);
            Assert.AreEqual(_w.blockLodFar[0], _w.blockLodNear[1], 1e-4f, "LOD 1 starts where LOD 0 ends");
            Assert.AreEqual(_w.blockLodNear[1] * 5f, _w.blockLodFar[1], 1e-3f, "culled at height 0.1 vs 0.5");
            Assert.AreEqual(2, _w.blockRange[1]);           // chunk 0, LOD 0
            Assert.AreEqual(4, _w.blockRange[2]);           // chunk 0, LOD 1
            Assert.AreEqual(8, _w.blockRange[32]);
            Assert.AreEqual(8, _w.blockSourceRenderers.Length, "LOD 0 and LOD 1 renderers are switched off at runtime");
            Assert.IsNotNull(_w.chunkRoots[15], "a chunk holding only trees still gets a root, so it streams");
            Assert.AreEqual(_terrain.transform.parent, _root.transform, "the Terrain stays out of chunk roots");
            Transform tree = _w.chunkRoots[15].Find(TerrainTreeBaker.HolderName).GetChild(0);
            Assert.IsNull(tree.GetComponentInChildren<Collider>(true));
            Assert.AreEqual("EditorOnly", tree.tag, "collider-less instances are stripped from builds");

            Color c0 = _w.blockData.GetPixel(0, 0);
            Color c1 = _w.blockData.GetPixel(1, 0);
            Assert.AreEqual(2f, new Vector3(c1.r, c1.g, c1.b).magnitude, 1e-4f, "height scale");
            Assert.AreEqual(2f, c0.a, 1e-3f, "x = 0.05 * 40");
        }

        [Test]
        public void TerrainAsContentRoot_IsFound()
        {
            // Fit Grid To Terrains, the gizmo and the tree bake all read this list.
            _terrain.transform.SetParent(null, false);
            OpenWorldSettingsEditor.Of(_w).contentRoots = new[] { _terrain.gameObject };

            CollectionAssert.AreEqual(new[] { _terrain }, TerrainTreeBaker.Terrains(_w));
        }
    }
}
