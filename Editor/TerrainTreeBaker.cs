using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Unity Terrain trees as Blocks. The TerrainData stays the source (paint with the Terrain's own Paint Trees tool):
    /// every Assign To Chunks puts one instance of the tree's prototype prefab per tree of each Terrain under the world
    /// into a "TerrainTrees" child of the chunk root holding it, and adds the prototypes to Block Prefabs, so
    /// <see cref="BlockBaker"/> instances them like hand-placed props (streamed, culled, in the impostors). Trees outside
    /// the grid are left out. Details stay with the Terrain; see <see cref="TerrainHandoff"/>.
    /// </summary>
    public static class TerrainTreeBaker
    {
        public const string HolderName = "TerrainTrees";
        private const string UndoName = "Assign To Chunks";

        /// <summary>Terrains whose trees and details OpenWorld takes over: the active ones under the world or its Content Roots.</summary>
        public static List<Terrain> Terrains(Udon.OpenWorld world)
        {
            var list = new List<Terrain>();
            foreach (Terrain t in world.GetComponentsInChildren<Terrain>())
                if (t.terrainData != null) list.Add(t);
            foreach (Transform r in ChunkAssigner.ContentRoots(world))
            foreach (Terrain t in r.GetComponentsInChildren<Terrain>())
                if (t.terrainData != null) list.Add(t);
            return list;
        }

        /// <summary>Removes the trees of the previous bake. Runs before the chunk roots are sorted.</summary>
        public static void Clear(Udon.OpenWorld world)
        {
            var holders = new List<GameObject>();
            foreach (Transform root in world.transform)
            {
                Transform h = root.Find(HolderName);
                if (h != null) holders.Add(h.gameObject);
            }
            foreach (GameObject h in holders) Undo.DestroyObjectImmediate(h);
        }

        /// <summary>Instantiates the trees into <paramref name="roots"/> (creating missing roots). Returns the tree count.</summary>
        public static int Generate(Udon.OpenWorld world, Transform[] roots)
        {
            var holders = new Transform[roots.Length];
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(world);
            var prefabs = new List<GameObject>(cfg.blockPrefabs ?? new GameObject[0]);
            int placed = 0;
            int outside = 0;
            foreach (Terrain terrain in Terrains(world))
            {
                TerrainData data = terrain.terrainData;
                TreePrototype[] protos = data.treePrototypes;
                Vector3 origin = terrain.transform.position;
                foreach (TreeInstance tree in data.treeInstances)
                {
                    GameObject prefab = tree.prototypeIndex < protos.Length ? protos[tree.prototypeIndex].prefab : null;
                    if (prefab == null) continue;
                    Vector3 pos = Vector3.Scale(tree.position, data.size) + origin;
                    int c = world.ChunkIndexAt(pos);
                    if (c < 0)
                    {
                        outside++;
                        continue;
                    }
                    if (holders[c] == null)
                    {
                        if (roots[c] == null) roots[c] = ChunkAssigner.CreateRoot(world, c);
                        var h = new GameObject(HolderName);
                        h.transform.SetParent(roots[c], false);
                        // Registered while empty: registering a holder already full of trees snapshots them all and overflows the undo stack.
                        Undo.RegisterCreatedObjectUndo(h, UndoName);
                        holders[c] = h.transform;
                    }
                    var go = (GameObject)PrefabUtility.InstantiatePrefab(prefab, holders[c]);
                    go.transform.SetPositionAndRotation(pos,
                        Quaternion.Euler(0f, tree.rotation * Mathf.Rad2Deg, 0f) * prefab.transform.rotation);
                    go.transform.localScale = Vector3.Scale(prefab.transform.localScale,
                        new Vector3(tree.widthScale, tree.heightScale, tree.widthScale));
                    // The Terrain keeps making the tree colliders; without its own the instance is stripped from builds.
                    foreach (Collider col in go.GetComponentsInChildren<Collider>(true)) Object.DestroyImmediate(col);
                    if (!prefabs.Contains(prefab)) prefabs.Add(prefab);
                    placed++;
                }
            }
            if (prefabs.Count != (cfg.blockPrefabs?.Length ?? 0))
            {
                Undo.RecordObject(cfg, UndoName);
                cfg.blockPrefabs = prefabs.ToArray();
            }
            if (outside > 0)
                Debug.LogWarning("[OpenWorld] " + outside + " terrain tree(s) are outside the grid and won't show at runtime.", world);
            return placed;
        }
    }

    /// <summary>
    /// Builds and Play mode only (the scene copy, never the saved scene): Terrains under a OpenWorld stop drawing their
    /// trees (the baked Blocks draw them; the Terrain still makes their colliders) and draw details (grass) no farther
    /// than the mid rings of the build platform.
    /// </summary>
    internal sealed class TerrainHandoff : IProcessSceneWithReport
    {
        public int callbackOrder => -1500;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            bool mobile = target == BuildTarget.Android || target == BuildTarget.iOS;
            foreach (GameObject root in scene.GetRootGameObjects())
            foreach (Udon.OpenWorld w in root.GetComponentsInChildren<Udon.OpenWorld>(true))
            {
                float detail = ((mobile ? w.midRingsMobile : w.midRingsDesktop) + 0.5f) * w.chunkSize;
                foreach (Terrain t in TerrainTreeBaker.Terrains(w))
                {
                    t.detailObjectDistance = Mathf.Min(t.detailObjectDistance, detail);
                    if (t.terrainData.treeInstanceCount > 0) t.treeDistance = 0f;
                }
            }
        }
    }
}
