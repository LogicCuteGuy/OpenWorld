using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Level = LogicCuteGuy.OpenWorld.Editor.WorldValidator.Level;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class ValidatorTests
    {
        private const string PathA = "Assets/OpenWorldTestTmp_ValidateBlock.prefab";
        private const string MatPath = "Assets/OpenWorldTestTmp_Validate.mat";
        private GameObject _root;
        private GameObject _prefab;
        private Material _mat;
        private Udon.OpenWorld _w;

        [SetUp]
        public void SetUp()
        {
            _mat = new Material(Shader.Find("Standard"));
            AssetDatabase.CreateAsset(_mat, MatPath);
            var a = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(a.GetComponent<Collider>());
            a.GetComponent<Renderer>().sharedMaterial = _mat;
            _prefab = PrefabUtility.SaveAsPrefabAsset(a, PathA);
            Object.DestroyImmediate(a);
            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 4;
            _w.chunksZ = 4;
            _w.nearRingsDesktop = _w.nearRingsMobile = 0;
            _w.midRingsDesktop = 1;
            _w.midRingsMobile = 0;
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_root);
            AssetDatabase.DeleteAsset(PathA);
            AssetDatabase.DeleteAsset(MatPath);
        }

        private GameObject Prop(Vector3 pos)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube); // 12 tris, 1 draw
            go.transform.SetParent(_root.transform, false);
            go.transform.position = pos;
            return go;
        }

        private GameObject Block(Vector3 pos)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(_prefab);
            go.transform.SetParent(_root.transform, false);
            go.transform.position = pos;
            return go;
        }

        private static bool Has(WorldValidator.Report r, Level l, string text) =>
            r.issues.Exists(i => i.level == l && i.message.Contains(text));

        [Test]
        public void Budgets_SumTheBusiestWindow_BlocksDrawnInstanced()
        {
            Prop(new Vector3(5f, 0f, 5f));
            Prop(new Vector3(15f, 0f, 5f));
            Prop(new Vector3(35f, 0f, 35f));
            OpenWorldSettingsEditor.Of(_w).blockPrefabs = new[] { _prefab };
            for (int i = 0; i < 1030; i++) Block(new Vector3(2f + i % 30 * 0.2f, 0f, 2f + i / 30 * 0.2f)); // chunk (0,0)
            ChunkAssigner.Assign(_w);

            WorldValidator.Report r = WorldValidator.Run(_w);
            Assert.AreEqual(1, r.draws[0], "Block sources are not GameObject draws");
            Assert.AreEqual(1030, r.blocks[0]);
            // PC, 1 ring: chunks (0,0) and (1,0) together; 1030 Blocks = 2 instanced draws.
            Assert.AreEqual(2 + 2, r.pc.draws);
            Assert.AreEqual(24 + 1030 * 12, r.pc.tris);
            // Quest, 0 rings: chunk (0,0) alone.
            Assert.AreEqual(0, r.quest.worstChunk);
            Assert.AreEqual(1 + 2, r.quest.draws);
            Assert.IsTrue(r.pc.Ok);
            Assert.AreEqual(0, r.Count(Level.Error), string.Join("\n", r.issues.ConvertAll(i => i.message)));
            Assert.IsTrue(Has(r, Level.Warning, "No impostors"));

            // Over budget: a 200k-triangle prop.
            var heavy = Prop(new Vector3(25f, 0f, 25f));
            var mesh = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32, vertices = new Vector3[3] };
            mesh.triangles = new int[600_000];
            heavy.GetComponent<MeshFilter>().sharedMesh = mesh;
            ChunkAssigner.Assign(_w);
            r = WorldValidator.Run(_w);
            Assert.AreEqual(2 * 4 + 2, r.quest.worstChunk);
            Assert.IsFalse(r.quest.Ok);
            Assert.IsTrue(Has(r, Level.Warning, "Quest: 200,000 triangles"), string.Join("\n", r.issues.ConvertAll(i => i.message)));
            Object.DestroyImmediate(mesh);
        }

        [Test]
        public void Rules_ReportWhatBreaksTheWorld()
        {
            OpenWorldSettingsEditor.Of(_w).blockPrefabs = new[] { _prefab };
            Block(new Vector3(5f, 0f, 5f));
            WorldValidator.Report r = WorldValidator.Run(_w);
            Assert.IsTrue(Has(r, Level.Error, "Chunk roots don't match"));
            Assert.IsTrue(Has(r, Level.Error, "not in a chunk root"));
            Assert.IsTrue(Has(r, Level.Error, "no Blocks are baked"));

            ChunkAssigner.Assign(_w);
            Assert.AreEqual(0, WorldValidator.Run(_w).Count(Level.Error));

            Block(new Vector3(15f, 0f, 5f)).transform.SetParent(_w.chunkRoots[0], true);
            _mat.enableInstancing = false;
            _w.nearRingsMobile = 1;
            _w.midRingsMobile = 3;
            r = WorldValidator.Run(_w);
            Assert.IsTrue(Has(r, Level.Error, "Block layout is stale: 2"));
            Assert.IsTrue(Has(r, Level.Error, "GPU Instancing off"));
            Assert.IsTrue(Has(r, Level.Warning, "Quest mid rings 3"));
            _w.midRingsMobile = 0;
            Assert.IsTrue(Has(WorldValidator.Run(_w), Level.Error, "Near rings must not exceed"));
        }
    }
}
