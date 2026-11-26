using System.Collections.Generic;
using System.Text.RegularExpressions;
using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using VRC.SDKBase;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class GridTests
    {
        private const string PathA = "Assets/OpenWorldTestTmp_GridA.prefab";
        private const string PathB = "Assets/OpenWorldTestTmp_GridB.prefab";
        private const int FloorLayer = 31;
        private GameObject _root;
        private GameObject _prefabA; // layer 0, Snap Y
        private GameObject _prefabB; // layer 1, Snap Y to floor
        private Udon.OpenWorld _w;

        [SetUp]
        public void SetUp()
        {
            foreach ((string path, int i) in new[] { (PathA, 0), (PathB, 1) })
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Object.DestroyImmediate(go.GetComponent<Collider>());
                GameObject prefab = PrefabUtility.SaveAsPrefabAsset(go, path);
                Object.DestroyImmediate(go);
                if (i == 0) _prefabA = prefab;
                else _prefabB = prefab;
            }

            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 32f; // 0.5 m cells
            _w.chunksX = 2;
            _w.chunksZ = 2;
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(_w);
            cfg.gridLayers = GridLayer.Defaults();
            cfg.gridLayers[0] = new GridLayer { name = "Snap", baseY = 0f, step = 0.25f };
            // The open scene's colliders must not count as floor: the test floor gets a layer of its own.
            cfg.gridLayers[1] = new GridLayer { name = "Floor", snapToFloor = true, baseY = 50f, step = 0.25f, floorMask = 1 << FloorLayer };
            cfg.gridPrefabs = new[]
            {
                new GridPrefab { prefab = _prefabA, layer = 0 },
                new GridPrefab { prefab = _prefabB, layer = 1 },
            };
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
            return go;
        }

        /// <summary>A plain box (not a Grid Block) whose top is at y = 2 over x, z in 0..10.</summary>
        private void PlaceFloor()
        {
            var floor = new GameObject("Floor") { layer = FloorLayer };
            floor.transform.SetParent(_root.transform, false);
            var box = floor.AddComponent<BoxCollider>();
            box.center = new Vector3(5f, 1.5f, 5f);
            box.size = new Vector3(10f, 1f, 10f);
        }

        private Matrix4x4[] Visible()
        {
            _w._Init(0, 10, 100);
            _w._Refresh(new Vector3(16f, 0f, 16f));
            _w._Process(100);
            _w._DecodeGrid(int.MaxValue);
            _w._RebuildBlocks();
            var m = new Matrix4x4[_w.blockVisible[0]];
            System.Array.Copy(_w.blockDrawBuffer, _w.blockTypeBase[0], m, 0, m.Length);
            return m;
        }

        private static void AssertDrawn(Matrix4x4[] drawn, Matrix4x4 expect, string what)
        {
            foreach (Matrix4x4 m in drawn)
            {
                bool same = true;
                for (int i = 0; i < 16; i++) same &= Mathf.Abs(m[i] - expect[i]) < 1e-4f;
                if (same) return;
            }
            Assert.Fail(what + " not drawn at " + expect.GetColumn(3));
        }

        [Test]
        public void Bake_StoresCellsNotFreeBlocks_AndDecodesTheSameMatrices()
        {
            PlaceFloor();
            var a1 = Place(_prefabA, new Vector3(1f, 0.5f, 2.5f), 90f);   // Snap Y: 2 steps
            var a2 = Place(_prefabA, new Vector3(40f, 0f, 3f), 22.5f);    // chunk (1, 0)
            var b1 = Place(_prefabB, new Vector3(3.5f, 2.25f, 4f), 0f);   // 1 step above the floor at 2 m

            ChunkAssigner.Assign(_w);

            Assert.AreEqual(1, _w.blockMeshes.Length, "both prefabs: cube mesh + default material");
            Assert.AreEqual(0, _w.blockTypeTotal[0], "Grid Blocks are not free Blocks");
            Assert.AreEqual(1, _w.gridRegionData.Length);
            Assert.IsNotNull(_w.gridRegionData[0]);
            Assert.AreEqual(GridBaker.Width, _w.gridRegionData[0].width);
            Assert.AreEqual("EditorOnly", a1.tag, "no collider: stripped from builds");

            Matrix4x4[] drawn = Visible();
            Assert.AreEqual(3, drawn.Length);
            Assert.IsFalse(a1.GetComponent<Renderer>().enabled, "source renderers switched off");
            AssertDrawn(drawn, a1.transform.localToWorldMatrix, "a1");
            AssertDrawn(drawn, a2.transform.localToWorldMatrix, "a2");
            AssertDrawn(drawn, b1.transform.localToWorldMatrix, "b1 on the floor");
        }

        [Test]
        public void SetGridRegion_ReplacesClearsAndRejectsForeignData()
        {
            Place(_prefabA, new Vector3(1f, 0f, 1f), 0f);
            Place(_prefabA, new Vector3(2f, 0f, 1f), 0f);
            ChunkAssigner.Assign(_w);
            Color32[] px = _w.gridRegionData[0].GetPixels32();
            Assert.AreEqual(2, Visible().Length);

            Assert.IsTrue(_w._SetGridRegion(0, null));
            _w._DecodeGrid(int.MaxValue);
            _w._RebuildBlocks();
            Assert.AreEqual(0, _w.blockVisible[0], "region emptied");

            Assert.IsTrue(_w._SetGridRegion(0, px));
            _w._DecodeGrid(int.MaxValue);
            _w._RebuildBlocks();
            Assert.AreEqual(2, _w.blockVisible[0], "downloaded region drawn");

            var bad = (Color32[])px.Clone();
            bad[1].r = 32; // other cell count
            LogAssert.Expect(LogType.Warning, new Regex("doesn't match"));
            Assert.IsFalse(_w._SetGridRegion(0, bad));
        }

        [Test]
        public void DecodeGrid_SlicedOverFrames_EndsWithTheSameMatrices()
        {
            for (int i = 0; i < 6; i++) Place(_prefabA, new Vector3(1f + i, 0f, 1f + i), 0f);
            ChunkAssigner.Assign(_w);
            Matrix4x4[] whole = Visible();
            Assert.AreEqual(6, whole.Length);
            Color32[] px = _w.gridRegionData[0].GetPixels32();
            _w._SetGridRegion(0, null);
            _w._DecodeGrid(int.MaxValue);

            // One chunk holds the cells: scanning its layer (4096 cells) at 100 a frame takes 41 frames.
            _w._SetGridRegion(0, px);
            int frames = 0;
            for (; frames < 100; frames++)
            {
                _w._DecodeGrid(100);
                _w._RebuildBlocks();
                if (_w.blockVisible[0] > 0) break;
                // Meanwhile the chunk keeps its earlier (here empty) decode.
            }
            Assert.Greater(frames, 30, "spread over frames");
            Assert.Less(frames, 100);
            var sliced = new Matrix4x4[_w.blockVisible[0]];
            System.Array.Copy(_w.blockDrawBuffer, _w.blockTypeBase[0], sliced, 0, sliced.Length);
            Assert.AreEqual(whole, sliced);
        }

        [Test]
        public void Bake_SnapsOffGridInstances_AndDropsSecondInOneCell()
        {
            var d1 = Place(_prefabA, new Vector3(1f, 0f, 1f), 0f);
            Place(_prefabA, new Vector3(1.1f, 0f, 1f), 0f);
            var d3 = Place(_prefabA, new Vector3(5.12f, 0f, 1f), 0f);
            LogAssert.Expect(LogType.Warning, new Regex("off the 0.5 m grid"));
            LogAssert.Expect(LogType.Warning, new Regex("shares a cell"));
            LogAssert.Expect(LogType.Warning, new Regex("off the 0.5 m grid"));

            ChunkAssigner.Assign(_w);

            Matrix4x4[] drawn = Visible();
            Assert.AreEqual(2, drawn.Length);
            AssertDrawn(drawn, d1.transform.localToWorldMatrix, "d1");
            AssertDrawn(drawn, Matrix4x4.Translate(new Vector3(5f, 0f, 1f)), "d3 snapped");
        }

        [Test]
        public void Bake_StacksAPrefabOnItsFurtherLayers_BottomToTop()
        {
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(_w);
            cfg.gridLayers[2] = new GridLayer { name = "Upper", baseY = 3f, step = 0.25f };
            cfg.gridPrefabs[0].alsoOn = 1 << 2 | 1 << 0; // its own first layer is ignored in the mask
            var hi = Place(_prefabA, new Vector3(1f, 3f, 1f), 0f); // placed first, still goes on after lo
            var lo = Place(_prefabA, new Vector3(1f, 0f, 1f), 0f);
            Place(_prefabA, new Vector3(1f, 3.5f, 1f), 0f);
            LogAssert.Expect(LogType.Warning, new Regex("shares a cell of layer 0.*no other layer fits either"));

            ChunkAssigner.Assign(_w);

            Assert.AreEqual(0 | (1 << 2) << 3, _w.gridPrefabLayers[0]);
            Assert.AreEqual(new List<int> { 0, 2 }, GridBaker.LayerOrder(_w.gridPrefabLayers[0]));
            Matrix4x4[] drawn = Visible();
            Assert.AreEqual(2, drawn.Length);
            AssertDrawn(drawn, lo.transform.localToWorldMatrix, "lo on layer 0");
            AssertDrawn(drawn, hi.transform.localToWorldMatrix, "hi on layer 2");
        }

        [Test]
        public void Bake_FootprintsTakeTheirCells_TurnedWithYaw()
        {
            OpenWorldSettingsEditor.Of(_w).gridPrefabs[0].footprint = new Vector2Int(2, 1);
            var a1 = Place(_prefabA, new Vector3(1f, 0f, 1f), 0f);      // cells x 2-3, z 2
            Place(_prefabA, new Vector3(1.5f, 0f, 1f), 0f);             // x 3-4: overlaps a1
            var a3 = Place(_prefabA, new Vector3(2f, 0f, 1f), 0f);      // x 4-5
            Place(_prefabA, new Vector3(3f, 0f, 1.5f), 180f);           // anchor (6, 3) turned: x 4-5, z 2 = a3's
            Place(_prefabA, new Vector3(1f, 0f, 1f), 90f);              // a1's anchor (its cells x 2, z 0-1 are free)
            for (int i = 0; i < 3; i++) LogAssert.Expect(LogType.Warning, new Regex("shares a cell"));

            ChunkAssigner.Assign(_w);

            Assert.AreEqual(2 | 1 << 4, _w.gridPrefabFootprint[0]);
            Assert.AreEqual(new RectInt(-2, -1, 2, 1), GridBaker.Footprint(_w.gridPrefabFootprint[0], 8));
            Assert.AreEqual(new RectInt(0, 0, 1, 1), GridBaker.Footprint(1 | 1 << 4, 4), "1 x 1 doesn't turn");
            Matrix4x4[] drawn = Visible();
            Assert.AreEqual(2, drawn.Length);
            AssertDrawn(drawn, a1.transform.localToWorldMatrix, "a1");
            AssertDrawn(drawn, a3.transform.localToWorldMatrix, "a3");
        }

        private int Pick(float x, float z) => _w._PickBlock(new Vector3(x, 10f, z), Vector3.down, 50f);

        private void Decode()
        {
            _w._DecodeGrid(int.MaxValue);
            _w._RebuildBlocks();
        }

        [Test]
        public void RuntimeEdits_PickPlaceMoveRemoveGridBlocks_WithFootprintsAndFloors()
        {
            _w.editable = true;
            OpenWorldSettingsEditor.Of(_w).gridPrefabs[0].footprint = new Vector2Int(2, 1);
            PlaceFloor();
            Place(_prefabA, new Vector3(1f, 0f, 1f), 0f);             // cells x 2-3, z 2
            Place(_prefabB, new Vector3(3.5f, 2.25f, 4f), 0f);        // gives chunk 0 a floor plane on layer 1
            ChunkAssigner.Assign(_w);
            Assert.AreEqual(2, Visible().Length);
            Udon.ChunkRegionEdits region = _w.regionEdits[0];

            int a = Pick(1f, 1f);
            Assert.Less(a, 0, "a Grid Block reference");
            Assert.AreEqual(0, _w.GridPrefabOf(a));
            Assert.AreEqual(0, _w.BlockChunk(a));
            Assert.AreEqual(0, _w.BlockType(a));
            Assert.AreEqual(new Vector3(1f, 0f, 1f), (Vector3)_w.BlockMatrix(a).GetColumn(3));

            _w._PlaceGridBlock(0, new Vector3(1.5f, 0.1f, 1f), 0f);   // over a's footprint: refused
            Assert.AreEqual(0, region.gridKey.Length);
            _w._PlaceGridBlock(0, new Vector3(2.1f, 0.1f, 0.9f), 10f); // snaps to (2, 0, 1), yaw 0: x 4-5
            Assert.AreEqual(1, region.gridKey.Length);
            Decode();
            Assert.AreEqual(3, _w.blockVisible[0]);
            int b = Pick(2f, 1f);
            Assert.AreEqual(new Vector3(2f, 0f, 1f), (Vector3)_w.BlockMatrix(b).GetColumn(3));

            // On the floor layer: 2 steps above the floor at 2 m.
            _w._PlaceGridBlock(1, new Vector3(6f, 2.5f, 6f), 0f);
            Decode();
            int f = Pick(6f, 6f);
            Assert.AreEqual(1, _w.GridPrefabOf(f));
            Assert.AreEqual(new Vector3(6f, 2.5f, 6f), (Vector3)_w.BlockMatrix(f).GetColumn(3));

            // Removing a frees its cells: turned 180° another fits on x 0-1 now.
            _w._RemoveBlock(a);
            Decode();
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(1f, 1f));
            Assert.AreEqual(-1, _w.BlockChunk(a), "removed");
            _w._PlaceGridBlock(0, new Vector3(1f, 0f, 1f), 180f);
            Decode();
            Assert.AreEqual(0, _w.GridPrefabOf(Pick(1f, 1f)));

            // Move = remove + place of the same prefab; the cell's entry is reused when it changes again.
            _w._MoveBlock(b, new Vector3(10f, 0f, 10f), Quaternion.identity);
            Decode();
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(2f, 1f));
            Assert.AreEqual(new Vector3(10f, 0f, 10f), (Vector3)_w.BlockMatrix(Pick(10f, 10f)).GetColumn(3));
            Assert.AreEqual(4, _w.blockVisible[0]);
            Assert.AreEqual(4, region.gridKey.Length, "b's cell, f's, a's (emptied, then the turned one), b's new cell");

            Assert.IsFalse(region.GridPlace(7, new Vector3(20f, 0f, 20f), 0f), "bad prefab");
            Assert.IsFalse(region.GridRemove(12345), "empty cell");
        }

        [Test]
        public void Bake_MatchesRecordedPrefabs_WhenPrefabLinksAreGone()
        {
            var a = Place(_prefabA, new Vector3(1f, 0f, 1f), 0f);
            Assert.IsTrue(PrefabSources.Record(_w));
            Assert.IsFalse(PrefabSources.Record(_w), "unchanged record leaves the scene clean");
            // As in the scene copies of Play mode and builds.
            PrefabUtility.UnpackPrefabInstance(a, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);

            ChunkAssigner.Assign(_w);

            Matrix4x4[] drawn = Visible();
            Assert.AreEqual(1, drawn.Length);
            AssertDrawn(drawn, a.transform.localToWorldMatrix, "a");
        }

        [Test]
        public void Manifest_AsksOnlyForChangedOrUnshippedRegions_NearestFirst()
        {
            var go = new GameObject("Stream");
            try
            {
                var s = go.AddComponent<Udon.OpenWorldStream>();
                s.world = _w;
                _w.chunksX = 16; // 2 regions of 8 x 8 chunks side by side
                _w.chunksZ = 8;
                _w.gridRegionData = new[] { new Texture2D(1, 1), null };
                s.gridUrls = new[] { new VRCUrl("https://example.github.io/grid_0_0.png"), new VRCUrl("https://example.github.io/grid_1_0.png") };
                s.gridVersions = new[] { "a", "" };
                s._Init();

                s._ReadManifest("{\"format\":1,\"placement\":\"\",\"grid\":[\"a\",\"b\"]}");
                Assert.IsFalse(s._GridWanted(0), "shipped region is current");
                Assert.IsTrue(s._GridWanted(1), "region filled after upload");

                s._ReadManifest("{\"format\":1,\"placement\":\"\",\"grid\":[\"c\",\"d\"]}");
                Assert.AreEqual(1, s._PickGrid(new Vector3(400f, 0f, 100f)), "nearest region first");
                Assert.AreEqual(0, s._PickGrid(new Vector3(10f, 0f, 100f)));

                s._ReadManifest("{\"format\":1,\"placement\":\"\"}");
                Assert.IsFalse(s._GridWanted(0), "old manifest without grid: keep the shipped layout");
                Assert.AreEqual(-1, s._PickGrid(Vector3.zero));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }
    }
}
