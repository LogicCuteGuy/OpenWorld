using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class EditTests
    {
        private const string PathA = "Assets/OpenWorldTestTmp_EditBlock.prefab";
        private GameObject _root;
        private GameObject _prefab;
        private Udon.OpenWorld _w;

        [SetUp]
        public void SetUp()
        {
            var a = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(a.GetComponent<Collider>());
            _prefab = PrefabUtility.SaveAsPrefabAsset(a, PathA);
            Object.DestroyImmediate(a);
            _root = new GameObject("World");
            _w = _root.AddComponent<Udon.OpenWorld>();
            _w.chunkSize = 10f;
            _w.chunksX = 4;
            _w.chunksZ = 4;
            _w.regionChunks = 2; // 2x2 regions
            _w.editable = true;
            _w.maxAddsPerRegion = 3;
            OpenWorldSettingsEditor.Of(_w).blockPrefabs = new[] { _prefab };
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_root);
            AssetDatabase.DeleteAsset(PathA);
        }

        private GameObject Block(Vector3 pos)
        {
            var go = (GameObject)PrefabUtility.InstantiatePrefab(_prefab);
            go.transform.SetParent(_root.transform, false);
            go.transform.position = pos;
            return go;
        }

        private void StartWorld()
        {
            _w._Init(0, 1, 100);
            _w._Refresh(new Vector3(5f, 0f, 5f)); // chunk (0,0)
            _w._Process(100);
            _w._RebuildBlocks();
        }

        private int Pick(float x, float z) => _w._PickBlock(new Vector3(x, 10f, z), Vector3.down, 50f);

        [Test]
        public void Bake_EditableWorldGetsAnEditManagerPerRegion_AndLosesThemWhenStatic()
        {
            Block(new Vector3(5f, 0f, 5f));
            ChunkAssigner.Assign(_w);
            Assert.AreEqual(4, _w.regionEdits.Length);
            for (int r = 0; r < 4; r++)
            {
                Assert.IsNotNull(_w.regionEdits[r]);
                Assert.AreEqual(r, _w.regionEdits[r].regionIndex);
                Assert.AreEqual(_w, _w.regionEdits[r].world);
                Assert.AreEqual(VRC.SDKBase.Networking.SyncType.Manual,
                    _w.regionEdits[r].GetComponent<VRC.Udon.UdonBehaviour>().SyncMethod, "synced arrays need Manual");
            }

            _w.editable = false;
            ChunkAssigner.Assign(_w);
            Assert.AreEqual(0, _w.regionEdits.Length);
            Assert.IsNull(_w.regionRoot, "no entities and not editable: no managers");
        }

        [Test]
        public void PickRemovePlaceMove_ChangeWhatIsDrawn()
        {
            Block(new Vector3(2f, 0f, 2f));
            Block(new Vector3(7f, 0f, 7f));
            Block(new Vector3(15f, 0f, 5f)); // chunk (1,0), mid ring
            ChunkAssigner.Assign(_w);
            StartWorld();
            Assert.AreEqual(3, _w.blockVisible[0]);

            int a = Pick(2f, 2f);
            Assert.GreaterOrEqual(a, 0, "baked Block picked by its mesh bounds");
            Assert.AreEqual(0, _w.BlockType(a));
            Assert.AreEqual(new Vector3(2f, 0f, 2f), (Vector3)_w.BlockMatrix(a).GetColumn(3));
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(15f, 5f), "mid-ring Blocks can't be picked");
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(4f, 4f));

            _w._RemoveBlock(a);
            Assert.IsTrue(_w._IsRemoved(a));
            Assert.AreEqual(new[] { a }, _w.regionEdits[0].removed);
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(2f, 2f));
            _w._RebuildBlocks();
            int zero = 0;
            for (int i = 0; i < 3; i++)
                if (_w.blockDrawBuffer[_w.blockTypeBase[0] + i] == Matrix4x4.zero) zero++;
            Assert.AreEqual(1, zero, "removed Block drawn as nothing");
            _w._RemoveBlock(a); // twice: ignored
            Assert.AreEqual(1, _w.regionEdits[0].removed.Length);

            // Added into an empty chunk (1,1) in the mid ring: drawn by ring alone; one in region (1,1), out of the rings: not.
            _w._PlaceBlock(0, new Vector3(15f, 0f, 15f), Quaternion.identity, Vector3.one);
            _w._PlaceBlock(0, new Vector3(35f, 0f, 35f), Quaternion.identity, Vector3.one);
            Assert.AreEqual(0, _w.regionEdits[0].addType[0]);
            Assert.AreEqual(0, _w.regionEdits[3].addType[0]);
            _w._RebuildBlocks();
            Assert.AreEqual(4, _w.blockVisible[0]);

            // Move a baked Block: it goes, an added one with its scale arrives.
            int b = Pick(7f, 7f);
            _w._MoveBlock(b, new Vector3(3f, 0f, 8f), Quaternion.Euler(0f, 90f, 0f));
            Assert.IsTrue(_w._IsRemoved(b));
            int moved = Pick(3f, 8f);
            Assert.Less(moved, 0, "an added Block");
            Assert.AreEqual(new Vector3(3f, 0f, 8f), (Vector3)_w.BlockMatrix(moved).GetColumn(3));

            // Move it again (added -> added), then remove it: its slot is free again.
            _w._MoveBlock(moved, new Vector3(4f, 0f, 4f), Quaternion.identity);
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(3f, 8f));
            int again = Pick(4f, 4f);
            Assert.Less(again, 0);
            _w._RemoveBlock(again);
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(4f, 4f));

            // Region (0,0) holds one added Block (15,15) of 3 slots: the 3rd new one fills it, the 4th is refused.
            _w._PlaceBlock(0, new Vector3(1f, 0f, 1f), Quaternion.identity, Vector3.one);
            _w._PlaceBlock(0, new Vector3(1f, 0f, 3f), Quaternion.identity, Vector3.one);
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("no free slot"));
            _w._PlaceBlock(0, new Vector3(1f, 0f, 5f), Quaternion.identity, Vector3.one);
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(1f, 5f));

            // Invalid requests are dropped by the owner.
            Assert.IsFalse(_w.regionEdits[3].Place(5, new Vector3(35f, 0f, 35f), Quaternion.identity, Vector3.one), "bad type");
            Assert.IsFalse(_w.regionEdits[3].Place(0, new Vector3(5f, 0f, 5f), Quaternion.identity, Vector3.one), "other region");
            Assert.IsFalse(_w.regionEdits[3].Place(0, new Vector3(35f, 0f, 35f), new Quaternion(0f, 0f, 0f, 0f), Vector3.one));
            Assert.IsFalse(_w.regionEdits[3].Place(0, new Vector3(35f, 0f, 35f), Quaternion.identity, Vector3.zero));
        }

        [Test]
        public void RemoteEdits_ApplyOnDeserialization_AlsoWhenTheyArriveBeforeTheWorldStarts()
        {
            Block(new Vector3(2f, 0f, 2f));
            Block(new Vector3(7f, 0f, 7f));
            ChunkAssigner.Assign(_w);
            Udon.ChunkRegionEdits region = _w.regionEdits[0];

            // A late joiner: the owner's arrays arrive before OpenWorld.Start.
            region._Init();
            region.removed = new[] { 1 };
            region.addType[2] = 0;
            region.addPosition[2] = new Vector3(4f, 0f, 6f);
            region.addRotation[2] = Quaternion.identity;
            region.addScale[2] = Vector3.one;
            region.OnDeserialization();

            StartWorld();
            Assert.IsTrue(_w._IsRemoved(1));
            Assert.AreEqual(-(0 * 3 + 2) - 1, Pick(4f, 6f), "added slot 2 of region 0");
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(7f, 7f));

            // Later serializations: the added Block is gone, another baked one removed.
            region.addType[2] = -1;
            region.removed = new[] { 1, 0 };
            region.OnDeserialization();
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(4f, 6f));
            Assert.AreEqual(Udon.OpenWorld.NoBlock, Pick(2f, 2f));
        }
    }
}
