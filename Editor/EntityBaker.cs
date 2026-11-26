using System.Collections.Generic;
using UdonSharpEditor;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Components;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Gives every <see cref="Udon.BlockEntity"/> in the chunk roots a slot in its region's
    /// <see cref="Udon.ChunkRegionState"/> ("Region_x_z" under the world's region root), creating managers for
    /// regions that gained entities and removing them from regions that lost all. In an Editable world every region
    /// also gets a <see cref="Udon.ChunkRegionEdits"/>. Run by Assign To Chunks.
    /// </summary>
    public static class EntityBaker
    {
        private const string UndoName = "Assign To Chunks";
        private const string RootName = "OpenWorld_Regions";

        private static void SetRegionEdits(Udon.OpenWorld world, Udon.ChunkRegionEdits[] edits)
        {
            Undo.RecordObject(world, UndoName);
            world.regionEdits = edits;
        }

        /// <summary>
        /// Manual sync for a region manager: U# applies a class's sync mode only in its inspector, so one added from
        /// code would keep Continuous (whose ~200 byte limit the synced arrays outgrow).
        /// </summary>
        private static void Manual(UdonSharp.UdonSharpBehaviour behaviour)
        {
            var backing = UdonSharpEditorUtility.GetBackingUdonBehaviour(behaviour);
            if (backing == null || backing.SyncMethod == VRC.SDKBase.Networking.SyncType.Manual) return;
            if (!ChunkAssigner.Temp) Undo.RecordObject(backing, UndoName);
            backing.SyncMethod = VRC.SDKBase.Networking.SyncType.Manual;
        }

        /// <summary>
        /// Binds every <see cref="Udon.ChunkEntity"/> in the world's scene to the world (for chunk culling) and fills
        /// each <see cref="Udon.ChunkEntityPool"/>'s VRC Object Pool with the entities under it.
        /// </summary>
        public static void BakeChunkEntities(Udon.OpenWorld world)
        {
            var all = new List<Udon.ChunkEntity>();
            foreach (Udon.ChunkEntity e in Object.FindObjectsOfType<Udon.ChunkEntity>(true))
            {
                if (e.gameObject.scene != world.gameObject.scene) continue;
                Undo.RecordObject(e, UndoName);
                e.world = world;
                e.pool = null;
                e.poolIndex = -1;
                all.Add(e);
            }
            foreach (Udon.ChunkEntityPool p in Object.FindObjectsOfType<Udon.ChunkEntityPool>(true))
            {
                if (p.gameObject.scene != world.gameObject.scene) continue;
                var objectPool = p.GetComponent<VRCObjectPool>();
                if (objectPool == null) objectPool = Undo.AddComponent<VRCObjectPool>(p.gameObject);
                Udon.ChunkEntity[] list = p.GetComponentsInChildren<Udon.ChunkEntity>(true);
                var objects = new GameObject[list.Length];
                for (int i = 0; i < list.Length; i++)
                {
                    list[i].pool = p;
                    list[i].poolIndex = i;
                    objects[i] = list[i].gameObject;
                }
                Undo.RecordObject(objectPool, UndoName);
                objectPool.Pool = objects;
                Undo.RecordObject(p, UndoName);
                p.objectPool = objectPool;
                p.entities = list;
            }
            foreach (Udon.ChunkEntity e in all) PrefabUtility.RecordPrefabInstancePropertyModifications(e);
            Undo.RecordObject(world, UndoName);
            world.entities = all.ToArray();
        }

        /// <summary>Returns how many entities were baked.</summary>
        public static int Bake(Udon.OpenWorld world)
        {
            int rc = Mathf.Max(1, world.regionChunks);
            int rx = (world.chunksX + rc - 1) / rc;
            int rz = (world.chunksZ + rc - 1) / rc;
            var perRegion = new List<Udon.BlockEntity>[rx * rz];
            var baked = new HashSet<Udon.BlockEntity>();
            int total = 0;
            for (int c = 0; c < world.chunkRoots.Length; c++)
            {
                Transform root = world.chunkRoots[c];
                if (root == null) continue;
                int r = (c % world.chunksX) / rc + (c / world.chunksX) / rc * rx;
                foreach (Udon.BlockEntity e in root.GetComponentsInChildren<Udon.BlockEntity>(true))
                {
                    if (perRegion[r] == null) perRegion[r] = new List<Udon.BlockEntity>();
                    perRegion[r].Add(e);
                    baked.Add(e);
                    total++;
                }
            }

            // Entities left directly under the world (outside the grid) can't sync: unbind them.
            foreach (Udon.BlockEntity e in world.GetComponentsInChildren<Udon.BlockEntity>(true))
            {
                if (baked.Contains(e) || (e.region == null && e.index < 0)) continue;
                Undo.RecordObject(e, UndoName);
                e.region = null;
                e.index = -1;
                Debug.LogWarning("[OpenWorld] Block Entity outside the grid keeps a local, unsynced state: " + e.name, e);
            }

            bool edits = world.editable;
            var regionEdits = new Udon.ChunkRegionEdits[edits ? rx * rz : 0];
            if (total == 0 && !edits && world.regionRoot == null)
            {
                SetRegionEdits(world, regionEdits);
                return 0;
            }
            if (world.regionRoot == null)
            {
                var go = new GameObject(RootName);
                Undo.RegisterCreatedObjectUndo(go, UndoName);
                go.transform.SetParent(world.transform, false);
                Undo.RecordObject(world, UndoName);
                world.regionRoot = go.transform;
            }

            var existing = new Dictionary<string, Transform>();
            foreach (Transform t in world.regionRoot) existing[t.name] = t;
            for (int r = 0; r < perRegion.Length; r++)
            {
                string name = "Region_" + (r % rx) + "_" + (r / rx);
                existing.TryGetValue(name, out Transform t);
                existing.Remove(name);
                List<Udon.BlockEntity> list = perRegion[r];
                if (list == null && !edits)
                {
                    if (t != null) Undo.DestroyObjectImmediate(t.gameObject);
                    continue;
                }
                if (t == null)
                {
                    var go = new GameObject(name);
                    Undo.RegisterCreatedObjectUndo(go, UndoName);
                    go.transform.SetParent(world.regionRoot, false);
                    t = go.transform;
                }
                var edit = t.GetComponent<Udon.ChunkRegionEdits>();
                if (edits)
                {
                    if (edit == null) edit = (Udon.ChunkRegionEdits)UdonSharpUndo.AddComponent(t.gameObject, typeof(Udon.ChunkRegionEdits));
                    Manual(edit);
                    Undo.RecordObject(edit, UndoName);
                    edit.world = world;
                    edit.regionIndex = r;
                    regionEdits[r] = edit;
                }
                else if (edit != null) UdonSharpUndo.DestroyImmediate(edit);
                var state = t.GetComponent<Udon.ChunkRegionState>();
                if (list == null)
                {
                    if (state != null) UdonSharpUndo.DestroyImmediate(state);
                    continue;
                }
                if (state == null) state = (Udon.ChunkRegionState)UdonSharpUndo.AddComponent(t.gameObject, typeof(Udon.ChunkRegionState));
                Manual(state);
                var initial = new byte[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    initial[i] = (byte)Mathf.Clamp(list[i].initialState, 0, 255);
                    Undo.RecordObject(list[i], UndoName);
                    list[i].region = state;
                    list[i].index = i;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(list[i]);
                }
                Undo.RecordObject(state, UndoName);
                state.entities = list.ToArray();
                state.initialStates = initial;
                state.states = (byte[])initial.Clone();
            }
            foreach (Transform stale in existing.Values) Undo.DestroyObjectImmediate(stale.gameObject);
            SetRegionEdits(world, regionEdits);
            if (total == 0 && !edits)
            {
                Undo.DestroyObjectImmediate(world.regionRoot.gameObject);
                Undo.RecordObject(world, UndoName);
                world.regionRoot = null;
            }
            return total;
        }
    }
}
