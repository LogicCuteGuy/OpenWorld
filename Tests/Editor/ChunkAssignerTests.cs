using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class ChunkAssignerTests
    {
        private GameObject _root;

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_root);

        private Udon.OpenWorld MakeWorld()
        {
            _root = new GameObject("World");
            _root.transform.position = new Vector3(100f, 0f, 100f);
            var world = _root.AddComponent<Udon.OpenWorld>();
            world.chunkSize = 10f;
            world.chunksX = 4;
            world.chunksZ = 3;
            return world;
        }

        private Transform Add(string name, Vector3 worldPos)
        {
            var t = new GameObject(name).transform;
            t.SetParent(_root.transform, false);
            t.position = worldPos;
            return t;
        }

        [Test]
        public void ChunkIndexAt_UsesOriginAndRejectsOutside()
        {
            var w = MakeWorld();
            Assert.AreEqual(0, w.ChunkIndexAt(new Vector3(100.1f, 0f, 100.1f)));
            Assert.AreEqual(2 * 4 + 3, w.ChunkIndexAt(new Vector3(139.9f, 5f, 129.9f)));
            Assert.AreEqual(-1, w.ChunkIndexAt(new Vector3(99.9f, 0f, 105f)));
            Assert.AreEqual(-1, w.ChunkIndexAt(new Vector3(140f, 0f, 105f)));
        }

        [Test]
        public void Assign_KeepsTheWorldMatrixOfASkewedItem()
        {
            var w = MakeWorld();
            var scaled = new GameObject("Scaled").transform;
            scaled.SetParent(_root.transform, false);
            scaled.position = new Vector3(105f, 0f, 105f);
            scaled.localRotation = Quaternion.Euler(0f, 90f, 0f);
            scaled.localScale = new Vector3(0.64f, 0.92f, 0.64f);
            var folder = new GameObject("Folder").transform;
            folder.SetParent(scaled, false);
            var item = new GameObject("Item").transform;
            item.SetParent(folder, false);
            item.localRotation = Quaternion.Euler(82f, 90f, 90f);
            Matrix4x4 before = item.localToWorldMatrix;

            bool? checkedAll = null;
            ChunkAssigner.WithTempAssign(w, false, () =>
            {
                Assert.IsTrue(item.IsChildOf(w.chunkRoots[0]), "sorted into its chunk");
                Assert.AreNotEqual(folder, item.parent);
                AssertSame(before, item.localToWorldMatrix);
                checkedAll = true;
            });

            Assert.IsTrue(checkedAll);
            Assert.AreEqual(folder, item.parent);
            AssertSame(before, item.localToWorldMatrix);
        }

        private static void AssertSame(Matrix4x4 expected, Matrix4x4 actual)
        {
            for (int i = 0; i < 16; i++) Assert.AreEqual(expected[i], actual[i], 1e-4f, "matrix element " + i);
        }

        [Test]
        public void TempAssign_SortsForTheAction_ThenLeavesTheHierarchyAsAuthored()
        {
            var w = MakeWorld();
            var a = Add("A", new Vector3(105f, 0f, 105f));
            var b = Add("B", new Vector3(125f, 0f, 115f));
            int rootsSeen = -1;
            string parentDuring = null;

            ChunkAssigner.WithTempAssign(w, true, () =>
            {
                rootsSeen = System.Array.FindAll(w.chunkRoots, r => r != null).Length;
                parentDuring = a.parent.name;
            });

            Assert.AreEqual(2, rootsSeen);
            Assert.AreEqual(ChunkAssigner.RootName(0, 0), parentDuring);
            Assert.AreEqual(_root.transform, a.parent);
            Assert.AreEqual(_root.transform, b.parent);
            Assert.AreEqual(2, _root.transform.childCount, "no chunk roots left behind");
            Assert.IsTrue(w.chunkRoots == null || w.chunkRoots.Length == 0, "baked fields undone");

            var parts = ChunkAssigner.Partition(w, out int outside);
            Assert.AreEqual(0, outside);
            Assert.AreEqual(0, parts.Find(x => x.item == a).chunk);
            Assert.AreEqual(1 * 4 + 2, parts.Find(x => x.item == b).chunk);
        }

        [Test]
        public void TempAssign_PutsEveryItemBackExactly_InEveryChunk()
        {
            var w = MakeWorld();
            var folder = Add("Folder", Vector3.zero);
            var items = new System.Collections.Generic.List<Transform>();
            for (int x = 0; x < 4; x++)
            for (int z = 0; z < 3; z++)
            for (int i = 0; i < 3; i++)
            {
                Transform t = Add("I", new Vector3(101.3f + x * 10f + i, 0.7f, 102.1f + z * 10f));
                t.SetParent(folder, true);
                t.localRotation = Quaternion.Euler(0f, 37f * i, 0f);
                items.Add(t);
            }
            var local = items.ConvertAll(t => (t.localPosition, t.localRotation, t.GetSiblingIndex()));

            ChunkAssigner.WithTempAssign(w, false, () => Assert.AreEqual(12, System.Array.FindAll(w.chunkRoots, r => r != null).Length));

            Assert.AreEqual(1, _root.transform.childCount, "no chunk roots left behind");
            for (int i = 0; i < items.Count; i++)
            {
                Assert.IsTrue(items[i] != null, "item " + i + " still exists");
                Assert.AreEqual(folder, items[i].parent);
                Assert.AreEqual(local[i], (items[i].localPosition, items[i].localRotation, items[i].GetSiblingIndex()), "item " + i + " exactly back");
            }
        }

        [Test]
        public void Mask_LayersAndAreasKeepObjectsActive_FarObjectsGetTheirOwnRoot()
        {
            var w = MakeWorld();
            var inArea = Add("InArea", new Vector3(105f, 0f, 105f));             // chunk (0,0)
            var outArea = Add("OutArea", new Vector3(125f, 0f, 115f));           // chunk (2,1), outside the area
            var offLayer = Add("OffLayer", new Vector3(106f, 0f, 106f));         // chunk (0,0), layer not chunked
            offLayer.gameObject.layer = 5;
            var wall = Add("Wall", new Vector3(135f, 0f, 125f)).gameObject;      // chunk (3,2)
            wall.transform.SetParent(inArea, true);                              // nested: still found
            wall.AddComponent<OpenWorldObject>().extraRings = 2;
            OpenWorldSettingsEditor.Of(w).chunkLayers = ~(1 << 5);
            var area = new GameObject("Area").AddComponent<OpenWorldArea>();
            try
            {
                area.transform.position = new Vector3(110f, 0f, 110f);
                area.size = new Vector3(20f, 20f, 20f);

                ChunkAssigner.Assign(w);

                Assert.AreEqual(ChunkAssigner.RootName(0, 0), inArea.parent.name);
                Assert.AreEqual(_root.transform, outArea.parent, "outside every area");
                Assert.AreEqual(_root.transform, offLayer.parent, "off the Chunk Layers");
                Assert.AreEqual(1, w.farRoots.Length);
                Assert.AreEqual(w.farRoots[0], wall.transform.parent);
                Assert.AreEqual(2 * 4 + 3, w.farChunk[0]);
                Assert.AreEqual(2, w.farRings[0]);

                // Mid ring 1 from chunk (0,0): the wall's chunk (3,2) is ring 3 = mid + 2, so it shows; one more chunk away it doesn't.
                w._Init(1, 1, 99);
                w._Refresh(new Vector3(105f, 0f, 105f));
                Assert.IsTrue(w.farRoots[0].gameObject.activeSelf);
                w._Refresh(new Vector3(95f, 0f, 105f));
                Assert.IsFalse(w.farRoots[0].gameObject.activeSelf);
            }
            finally
            {
                Object.DestroyImmediate(area.gameObject);
            }
        }

        [Test]
        public void Unpack_PutsAnOldSortedWorldBack()
        {
            var w = MakeWorld();
            var a = Add("A", new Vector3(105f, 0f, 105f));
            ChunkAssigner.Assign(w); // as the old in-editor button left it
            Assert.AreNotEqual(_root.transform, a.parent);

            Assert.IsTrue(ChunkAssigner.Unpack(w));
            Assert.AreEqual(_root.transform, a.parent);
            Assert.AreEqual(1, _root.transform.childCount);
            Assert.IsNull(w.chunkRoots);
            Assert.IsFalse(ChunkAssigner.Unpack(w), "nothing left to unpack");
        }

        [Test]
        public void Assign_SortsIntoChunkRoots_AndResortsMovedObjects()
        {
            var w = MakeWorld();
            var a = Add("A", new Vector3(105f, 0f, 105f));   // chunk (0,0)
            var b = Add("B", new Vector3(125f, 0f, 115f));   // chunk (2,1)
            var c = Add("C", new Vector3(50f, 0f, 50f));     // outside

            Assert.AreEqual(1, ChunkAssigner.Assign(w));
            Assert.AreEqual(ChunkAssigner.RootName(0, 0), a.parent.name);
            Assert.AreEqual(ChunkAssigner.RootName(2, 1), b.parent.name);
            Assert.AreEqual(_root.transform, c.parent);
            Assert.AreEqual(12, w.chunkRoots.Length);
            Assert.AreEqual(b.parent, w.chunkRoots[1 * 4 + 2]);
            Assert.AreEqual(new Vector3(125f, 0f, 115f), b.position, "world position kept");

            // Move A into B's chunk: A's old root becomes empty and is removed.
            a.position = new Vector3(122f, 0f, 112f);
            ChunkAssigner.Assign(w);
            Assert.AreEqual(b.parent, a.parent);
            Assert.IsTrue(w.chunkRoots[0] == null);
            Assert.AreEqual(2, _root.transform.childCount, "one chunk root + outside object C");
        }

        [Test]
        public void Assign_OpensPlainFolders_KeepsObjectsWithComponentsTogether()
        {
            var w = MakeWorld();
            var folder = Add("Folder", new Vector3(105f, 0f, 105f));
            var sub = Add("Sub", new Vector3(105f, 0f, 105f));
            sub.SetParent(folder, true);
            var a = Add("A", new Vector3(105f, 0f, 105f));   // chunk (0,0)
            var b = Add("B", new Vector3(125f, 0f, 115f));   // chunk (2,1)
            a.SetParent(sub, true);
            b.SetParent(folder, true);
            var group = Add("Group", new Vector3(105f, 0f, 105f));
            group.gameObject.AddComponent<BoxCollider>();      // not a plain folder
            var c = Add("C", new Vector3(125f, 0f, 115f));
            c.SetParent(group, true);

            ChunkAssigner.Assign(w);
            Assert.AreEqual(ChunkAssigner.RootName(0, 0), a.parent.name, "nested folders opened");
            Assert.AreEqual(ChunkAssigner.RootName(2, 1), b.parent.name);
            Assert.AreEqual(ChunkAssigner.RootName(0, 0), group.parent.name);
            Assert.AreEqual(group, c.parent, "kept with its group");
        }

        [Test]
        public void ContentRoots_OutsideTheWorld_AreChunkedOnlyWhileAssigned()
        {
            var w = MakeWorld();
            var folder = new GameObject("02 Locations").transform;           // a scene root, not under the world
            try
            {
                var a = new GameObject("A").transform;
                a.SetParent(folder, false);
                a.position = new Vector3(105f, 0f, 105f);                   // chunk (0,0)
                OpenWorldSettingsEditor.Of(w).contentRoots = new[] { folder.gameObject, _root };

                Assert.AreEqual(0, ChunkAssigner.Partition(w, out _).Find(x => x.item == a).chunk, "previewed in place");
                string parentDuring = null;
                Transform folderParentDuring = folder;
                ChunkAssigner.WithTempAssign(w, false, () =>
                {
                    parentDuring = a.parent.name;
                    folderParentDuring = folder.parent;
                });

                Assert.AreEqual(ChunkAssigner.RootName(0, 0), parentDuring);
                Assert.IsNull(folderParentDuring, "no empty folder left under the world (the validator rejects it)");
                Assert.AreEqual(folder, a.parent, "edit hierarchy kept");
                Assert.IsNull(folder.parent);
            }
            finally
            {
                Object.DestroyImmediate(folder.gameObject);
            }
        }
    }
}
