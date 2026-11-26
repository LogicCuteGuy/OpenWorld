using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class BlockTests
    {
        private const string PathA = "Assets/OpenWorldTestTmp_BlockA.prefab";
        private const string PathB = "Assets/OpenWorldTestTmp_BlockB.prefab";
        private GameObject _root;
        private GameObject _prefabA; // no collider: stripped from builds
        private GameObject _prefabB; // collider: keeps its GameObject
        private Udon.OpenWorld _w;

        [SetUp]
        public void SetUp()
        {
            var a = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(a.GetComponent<Collider>());
            _prefabA = PrefabUtility.SaveAsPrefabAsset(a, PathA);
            Object.DestroyImmediate(a);
            var b = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _prefabB = PrefabUtility.SaveAsPrefabAsset(b, PathB);
            Object.DestroyImmediate(b);

            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 4;
            _w.chunksZ = 4;
            OpenWorldSettingsEditor.Of(_w).blockPrefabs = new[] { _prefabA, _prefabB };
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_root);
            AssetDatabase.DeleteAsset(PathA);
            AssetDatabase.DeleteAsset(PathB);
        }

        private GameObject Place(GameObject prefab, Vector3 pos, float yaw)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            go.transform.SetParent(_root.transform, false);
            go.transform.SetPositionAndRotation(pos, Quaternion.Euler(0f, yaw, 0f));
            go.transform.localScale = new Vector3(1f, 2f, 3f);
            return go;
        }

        [Test]
        public void Bake_SortsByChunk_TagsStrippable_AndDrawsOnlyActiveChunks()
        {
            var a1 = Place(_prefabA, new Vector3(2f, 0f, 2f), 10f);
            Place(_prefabA, new Vector3(5f, 0f, 5f), 20f);
            Place(_prefabA, new Vector3(8f, 0f, 3f), 30f);
            Place(_prefabA, new Vector3(15f, 0f, 5f), 40f);   // chunk (1,0)
            var b1 = Place(_prefabB, new Vector3(12f, 0f, 2f), 50f); // chunk (1,0)
            Place(_prefabB, new Vector3(18f, 1f, 8f), 60f);  // chunk (1,0)
            var plain = GameObject.CreatePrimitive(PrimitiveType.Cube); // not a block
            plain.transform.SetParent(_root.transform, false);
            plain.transform.position = new Vector3(3f, 0f, 3f);

            ChunkAssigner.Assign(_w);

            // Same cube mesh + default material => one type.
            Assert.AreEqual(1, _w.blockMeshes.Length);
            Assert.AreEqual(6, _w.blockTypeTotal[0]);
            Assert.AreEqual(0, _w.blockRange[0]);
            Assert.AreEqual(3, _w.blockRange[1]);  // chunk 0
            Assert.AreEqual(6, _w.blockRange[2]);  // chunk 1
            Assert.AreEqual(6, _w.blockRange[16]);
            Assert.AreEqual("EditorOnly", a1.tag);
            Assert.AreEqual("Untagged", b1.tag);
            Assert.AreEqual("Untagged", plain.tag);
            Assert.AreEqual(6, _w.blockSourceRenderers.Length);

            _w._Init(0, 0, 100);
            Assert.IsFalse(a1.GetComponent<Renderer>().enabled, "source renderers switched off");
            _w._Refresh(new Vector3(5f, 0f, 5f));
            _w._Process(100);
            _w._RebuildBlocks();
            Assert.AreEqual(3, _w.blockVisible[0]);
            Matrix4x4 m = _w.blockDrawBuffer[_w.blockTypeBase[0]];
            Matrix4x4 expect = a1.transform.localToWorldMatrix;
            for (int i = 0; i < 16; i++) Assert.AreEqual(expect[i], m[i], 1e-5f, "matrix element " + i);

            _w._Refresh(new Vector3(15f, 0f, 5f));
            _w._Process(100);
            _w._RebuildBlocks();
            Assert.AreEqual(3, _w.blockVisible[0], "chunk (1,0): one A + two B");

            _w._Refresh(new Vector3(-500f, 0f, -500f));
            _w._Process(100);
            _w._RebuildBlocks();
            Assert.AreEqual(0, _w.blockVisible[0]);
        }

        [Test]
        public void Culling_ClassesChunksByViewAndShadowDistance()
        {
            // 4 chunks of 100 m in a row, one block each; camera in chunk 0.
            _w.chunkSize = 100f;
            _w.chunksX = 4;
            _w.chunksZ = 1;
            for (int x = 0; x < 4; x++) Place(_prefabA, new Vector3(x * 100f + 50f, 0f, 50f), 0f);
            ChunkAssigner.Assign(_w);
            var camGo = new GameObject("CullCam");
            camGo.transform.SetParent(_root.transform, false);
            var cam = camGo.AddComponent<Camera>();
            cam.fieldOfView = 60f;
            _w.cullCamera = cam;
            _w.cullFovPadding = 0f;
            _w.shadowLight = null; // Assign fills it from the open scene; first check the light-less fallback
            float shadow = VRC.SDK3.Rendering.VRCQualitySettings.ShadowDistance;
            Assume.That(shadow > 100f && shadow < 250f, "test expects a shadow distance between chunk 1 and chunk 2");

            _w._Init(0, 10, 100);
            _w._Refresh(new Vector3(50f, 0f, 50f));
            _w._Process(100);

            // Chunk bounds are content bounds (here the one cube at x * 100 + 50); the camera stands 30 m before cube 0.
            cam.transform.SetPositionAndRotation(new Vector3(20f, 2f, 50f), Quaternion.LookRotation(Vector3.right));
            _w._UpdateCulling();
            Assert.AreEqual(Udon.OpenWorld.CullCast, _w.cullClass[0]);
            Assert.AreEqual(Udon.OpenWorld.CullCast, _w.cullClass[1], "130 m, in view, within the shadow distance");
            Assert.AreEqual(Udon.OpenWorld.CullNoShadow, _w.cullClass[2], "230 m, in view, beyond the shadow distance");
            Assert.AreEqual(Udon.OpenWorld.CullNoShadow, _w.cullClass[3]);
            _w._RebuildBlocks();
            Assert.AreEqual(4, _w.blockVisible[0]);
            Assert.AreEqual(2, _w.blockCast[0]);
            Assert.AreEqual(0, _w.blockShadowOnly[0]);

            cam.transform.rotation = Quaternion.LookRotation(Vector3.left);
            _w._UpdateCulling();
            Assert.AreEqual(Udon.OpenWorld.CullShadowOnly, _w.cullClass[0], "behind, within the shadow distance");
            Assert.AreEqual(Udon.OpenWorld.CullShadowOnly, _w.cullClass[1]);
            Assert.AreEqual(Udon.OpenWorld.CullSkip, _w.cullClass[2], "behind, beyond the shadow distance");
            Assert.AreEqual(Udon.OpenWorld.CullSkip, _w.cullClass[3]);
            _w._RebuildBlocks();
            Assert.AreEqual(0, _w.blockVisible[0]);
            Assert.AreEqual(2, _w.blockShadowOnly[0]);

            // With a sun: chunks behind the camera only cast when their swept shadow reaches the view.
            var sunGo = new GameObject("Sun");
            sunGo.transform.SetParent(_root.transform, false);
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            _w.shadowLight = sun;
            cam.transform.position = new Vector3(44f, 1f, 50f); // cube 0 (x 49.5..50.5, height 2) is 6 m behind
            sun.transform.rotation = Quaternion.LookRotation(Vector3.down); // noon: shadows stay under the cubes
            _w._UpdateCulling();
            Assert.AreEqual(Udon.OpenWorld.CullSkip, _w.cullClass[0], "noon shadow of a chunk behind stays behind");
            sun.transform.rotation = Quaternion.LookRotation(new Vector3(-1f, -0.3f, 0f)); // low sun shining the way the camera looks
            _w._UpdateCulling();
            Assert.AreEqual(Udon.OpenWorld.CullShadowOnly, _w.cullClass[0], "long shadow reaches into view");
        }

        [Test]
        public void StreamedPlacement_MatchesShipped_AndWorksWithoutShippedData()
        {
            _root.transform.position = new Vector3(3f, 1f, -2f); // translation is stored relative to the root
            Place(_prefabA, new Vector3(5f, 0f, 1f), 10f);
            Place(_prefabA, new Vector3(9f, 0.5f, 7f), 33f);
            Place(_prefabB, new Vector3(15f, 1f, 2f), 70f);
            Place(_prefabA, new Vector3(37f, 0f, 30f), 300f);
            ChunkAssigner.Assign(_w);
            // Through the streamed file format: exporter bytes → runtime texels.
            byte[] file = PlacementExporter.EncodeData(PlacementExporter.EncodePlacement(_w));
            var stream = _w.gameObject.AddComponent<Udon.OpenWorldStream>();
            LogAssert.ignoreFailingMessages = true; // Destroy() logs in edit mode
            Color32[] px = stream._ToPixels(file);
            Assert.IsNull(stream._ToPixels(new byte[file.Length - 4]), "partial row rejected");
            Object.DestroyImmediate(stream);

            _w._Init(0, 10, 100);
            _w._Refresh(new Vector3(20f, 0f, 20f));
            _w._Process(100);
            _w._RebuildBlocks();
            var shipped = new Matrix4x4[_w.blockVisible[0]];
            System.Array.Copy(_w.blockDrawBuffer, shipped, shipped.Length);

            Texture2D data = _w.blockData;
            _w.blockData = null; // build without shipped placement
            _w._Init(0, 10, 100);
            _w._Refresh(new Vector3(20f, 0f, 20f));
            _w._Process(100);
            _w._RebuildBlocks();
            Assert.AreEqual(0, _w.blockVisible[0], "no Blocks before the download");

            Assert.IsTrue(_w._SetPlacement(px));
            _w._RebuildBlocks();
            Assert.AreEqual(shipped.Length, _w.blockVisible[0]);
            Assert.AreEqual(4, shipped.Length);
            for (int k = 0; k < shipped.Length; k++)
                for (int i = 0; i < 16; i++)
                    Assert.AreEqual(shipped[k][i], _w.blockDrawBuffer[k][i], 2e-3f, "instance " + k + " element " + i);

            px[1] = new Color32(9, 0, 0, 0); // wrong type count
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("doesn't match"));
            Assert.IsFalse(_w._SetPlacement(px));
            _w.blockData = data;
        }

        [Test]
        public void RemovingPrefabFromList_RestoresTag_AndClearsBlocks()
        {
            var a1 = Place(_prefabA, new Vector3(2f, 0f, 2f), 0f);
            ChunkAssigner.Assign(_w);
            Assert.AreEqual("EditorOnly", a1.tag);

            OpenWorldSettingsEditor.Of(_w).blockPrefabs = new GameObject[0];
            ChunkAssigner.Assign(_w);
            Assert.AreEqual("Untagged", a1.tag);
            Assert.AreEqual(0, _w.blockMeshes.Length);
            Assert.IsNull(_w.blockData);
        }
    }
}
