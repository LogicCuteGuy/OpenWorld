using System.Collections.Generic;
using System.IO;
using UdonSharp;
using UdonSharpEditor;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    [CustomEditor(typeof(Udon.OpenWorld))]
    internal sealed class OpenWorldEditor : UnityEditor.Editor
    {
        // Normally hidden (its settings are edited on OpenWorld Settings); shown only if something un-hides it.
        private void OnEnable()
        {
            if (target is Udon.OpenWorld world) OpenWorldSettingsEditor.Prepare(world);
        }

        public override void OnInspectorGUI()
        {
            if (UdonSharpGUI.DrawDefaultUdonSharpBehaviourHeader(target)) return;
            EditorGUILayout.HelpBox("Edit this world on its OpenWorld Settings component.", MessageType.Info);
        }

        internal static void FitToTerrains(Udon.OpenWorld world)
        {
            List<Terrain> terrains = TerrainTreeBaker.Terrains(world);
            if (terrains.Count == 0)
            {
                Debug.LogWarning("[OpenWorld] No Terrain under this world or its Content Roots to fit.", world);
                return;
            }
            Vector3 min = terrains[0].transform.position;
            Vector3 max = min;
            foreach (Terrain t in terrains)
            {
                min = Vector3.Min(min, t.transform.position);
                max = Vector3.Max(max, t.transform.position + t.terrainData.size);
            }
            Transform root = world.transform;
            Vector3 delta = new Vector3(min.x, root.position.y, min.z) - root.position;
            Undo.RecordObject(root, "Fit Grid To Terrains");
            root.position += delta;
            foreach (Transform child in root)
            {
                Undo.RecordObject(child, "Fit Grid To Terrains");
                child.position -= delta;
            }
            Undo.RecordObject(world, "Fit Grid To Terrains");
            world.chunksX = Mathf.Max(1, Mathf.CeilToInt((max.x - min.x) / world.chunkSize - 0.001f));
            world.chunksZ = Mathf.Max(1, Mathf.CeilToInt((max.z - min.z) / world.chunkSize - 0.001f));
            PrefabUtility.RecordPrefabInstancePropertyModifications(world);
        }

        [DrawGizmo(GizmoType.Selected | GizmoType.NonSelected)]
        private static void DrawGrid(Udon.OpenWorld world, GizmoType type)
        {
            bool selected = (type & GizmoType.Selected) != 0;
            Vector3 o = world.transform.position;
            float s = world.chunkSize;
            float w = world.chunksX * s;
            float d = world.chunksZ * s;

            Gizmos.color = selected ? new Color(0.3f, 0.8f, 1f, 0.8f) : new Color(0.3f, 0.8f, 1f, 0.15f);
            for (int x = 0; x <= world.chunksX; x++)
                Gizmos.DrawLine(o + new Vector3(x * s, 0f, 0f), o + new Vector3(x * s, 0f, d));
            for (int z = 0; z <= world.chunksZ; z++)
                Gizmos.DrawLine(o + new Vector3(0f, 0f, z * s), o + new Vector3(w, 0f, z * s));

            var cfg = world.GetComponent<OpenWorldSettings>();
            if (cfg == null || cfg.showChunkBorders) DrawBorders(world, Camera.current);
            bool boxes = cfg == null || cfg.showChunkBoxes;
            bool details = selected && (cfg == null || cfg.showChunkDetails);
            if (!boxes && !details) return;
            Preview info = GetPreview(world);
            if (info == null) return;
            float range = cfg != null ? cfg.detailsDistance : 200f;
            Camera cam = Camera.current;
            for (int i = 0; i < info.used.Length; i++)
            {
                if (!info.used[i]) continue;
                if (boxes)
                {
                    Gizmos.color = BoxColor(info.state, i, selected);
                    Gizmos.DrawWireCube(info.center[i], info.size[i]);
                }
                if (details && cam != null && (info.center[i] - cam.transform.position).sqrMagnitude <= range * range)
                    Handles.Label(info.center[i] + Vector3.up * (info.size[i].y * 0.5f), Details(world, info, i));
            }
        }

        /// <summary>
        /// F3+G: walls of the camera's chunk, one chunk size above and below the camera's band. Yellow grid every
        /// chunk size / 8, blue every chunk size in height, red vertical lines at the neighbour chunks' corners.
        /// </summary>
        private static void DrawBorders(Udon.OpenWorld world, Camera cam)
        {
            if (cam == null) return;
            float s = world.chunkSize;
            Vector3 o = world.transform.position;
            Vector3 local = cam.transform.position - o;
            int cx = Mathf.FloorToInt(local.x / s), cz = Mathf.FloorToInt(local.z / s);
            if (cx < 0 || cz < 0 || cx >= world.chunksX || cz >= world.chunksZ) return;
            float y0 = (Mathf.Floor(local.y / s) - 1f) * s, y1 = y0 + 3f * s;
            Vector3 b = o + new Vector3(cx * s, 0f, cz * s);

            Gizmos.color = new Color(1f, 0.2f, 0.2f, 0.9f);
            for (int x = -1; x <= 2; x++)
            for (int z = -1; z <= 2; z++)
                if (x < 0 || x > 1 || z < 0 || z > 1)
                    Gizmos.DrawLine(b + new Vector3(x * s, y0, z * s), b + new Vector3(x * s, y1, z * s));

            float step = s / 8f;
            var yellow = new Color(1f, 0.9f, 0.2f, 0.8f);
            var blue = new Color(0.3f, 0.5f, 1f, 1f);
            // Vertical lines along each wall.
            Gizmos.color = yellow;
            for (int i = 0; i <= 8; i++)
            {
                float t = i * step;
                Gizmos.DrawLine(b + new Vector3(t, y0, 0f), b + new Vector3(t, y1, 0f));
                Gizmos.DrawLine(b + new Vector3(t, y0, s), b + new Vector3(t, y1, s));
                Gizmos.DrawLine(b + new Vector3(0f, y0, t), b + new Vector3(0f, y1, t));
                Gizmos.DrawLine(b + new Vector3(s, y0, t), b + new Vector3(s, y1, t));
            }
            // Horizontal rings around the walls.
            for (int i = 0; i <= 24; i++)
            {
                float y = y0 + i * step;
                Gizmos.color = i % 8 == 0 ? blue : yellow;
                Vector3 p0 = b + new Vector3(0f, y, 0f), p1 = b + new Vector3(s, y, 0f);
                Vector3 p2 = b + new Vector3(s, y, s), p3 = b + new Vector3(0f, y, s);
                Gizmos.DrawLine(p0, p1);
                Gizmos.DrawLine(p1, p2);
                Gizmos.DrawLine(p2, p3);
                Gizmos.DrawLine(p3, p0);
            }
        }

        /// <summary>Per chunk: content bounds (the flat chunk square when nothing renders) and counts.</summary>
        private sealed class Preview
        {
            public bool[] used;
            public Vector3[] center, size;
            public int[] objects, blocks, colliders, trees;
            public byte[] state; // Play mode ring per chunk, else null
            public double time;
        }

        private static readonly Dictionary<int, Preview> Previews = new Dictionary<int, Preview>();

        // ponytail: rebuilt at most once a second per world (a full partition of its content); event-driven if it gets slow.
        private static Preview GetPreview(Udon.OpenWorld world)
        {
            int n = world.chunksX * world.chunksZ;
            if (n <= 0) return null;
            double now = EditorApplication.timeSinceStartup;
            if (Previews.TryGetValue(world.GetInstanceID(), out Preview p) && p.used.Length == n && now - p.time < 1.0)
            {
                if (Application.isPlaying) p.state = States(world);
                return p;
            }
            p = new Preview
            {
                used = new bool[n], center = new Vector3[n], size = new Vector3[n], objects = new int[n],
                blocks = new int[n], colliders = new int[n], trees = new int[n], time = now,
            };
            var bounds = new Bounds[n];
            var hasBounds = new bool[n];
            void Grow(int c, Bounds b)
            {
                if (hasBounds[c]) bounds[c].Encapsulate(b);
                else bounds[c] = b;
                hasBounds[c] = true;
            }
            if (world.chunkRoots != null && world.chunkRoots.Length == n)
            {
                // Sorted (Play mode): the baked layout.
                int types = world.blockMeshes != null ? world.blockMeshes.Length : 0;
                for (int c = 0; c < n; c++)
                {
                    Transform root = world.chunkRoots[c];
                    if (root == null) continue;
                    p.used[c] = true;
                    p.objects[c] = root.childCount;
                    if (world.partStart != null) // a part counts as its items
                        for (int k = world.partStart[c]; k < world.partStart[c + 1]; k++)
                            if (world.chunkParts[k] != null) p.objects[c] += world.chunkParts[k].transform.childCount - 1;
                    if (types > 0 && world.blockRange != null && world.blockRange.Length > (c + 1) * types)
                        p.blocks[c] = world.blockRange[(c + 1) * types] - world.blockRange[c * types];
                    if (world.colliderStart != null && world.colliderStart.Length > c + 1)
                        p.colliders[c] = world.colliderStart[c + 1] - world.colliderStart[c];
                    Transform holder = root.Find(TerrainTreeBaker.HolderName);
                    if (holder != null) p.trees[c] = holder.childCount;
                    if (world.chunkBoundsExtents != null && world.chunkBoundsExtents.Length == n && world.chunkBoundsExtents[c] != Vector3.zero)
                        Grow(c, new Bounds(world.chunkBoundsCenter[c], world.chunkBoundsExtents[c] * 2f));
                }
                p.state = States(world);
            }
            else
            {
                // Edit scene: where a build would put each object.
                var prefabs = new HashSet<GameObject>(BlockPrefabs(world));
                foreach ((Transform item, int c) in ChunkAssigner.Partition(world, out _))
                {
                    if (c < 0) continue;
                    p.used[c] = true;
                    p.objects[c]++;
                    p.colliders[c] += item.GetComponentsInChildren<Collider>(true).Length;
                    foreach (Renderer r in item.GetComponentsInChildren<Renderer>()) Grow(c, r.bounds);
                    if (prefabs.Count > 0)
                        foreach (Transform t in item.GetComponentsInChildren<Transform>(true))
                            if (PrefabUtility.IsAnyPrefabInstanceRoot(t.gameObject)
                                && prefabs.Contains(PrefabUtility.GetCorrespondingObjectFromSource(t.gameObject)))
                                p.blocks[c]++;
                }
                foreach (Terrain terrain in TerrainTreeBaker.Terrains(world))
                {
                    TerrainData data = terrain.terrainData;
                    Vector3 origin = terrain.transform.position;
                    foreach (TreeInstance tree in data.treeInstances)
                    {
                        int c = world.ChunkIndexAt(Vector3.Scale(tree.position, data.size) + origin);
                        if (c < 0) continue;
                        p.used[c] = true;
                        p.trees[c]++;
                    }
                }
            }
            float s = world.chunkSize;
            for (int c = 0; c < n; c++)
            {
                p.center[c] = hasBounds[c] ? bounds[c].center : world.ChunkCenter(c);
                p.size[c] = hasBounds[c] ? bounds[c].size : new Vector3(s, 0.1f, s);
            }
            Previews[world.GetInstanceID()] = p;
            return p;
        }

        private static GameObject[] BlockPrefabs(Udon.OpenWorld world)
        {
            var cfg = world.GetComponent<OpenWorldSettings>();
            return cfg != null && cfg.blockPrefabs != null ? cfg.blockPrefabs : new GameObject[0];
        }

        /// <summary>Ring state per chunk in Play mode (it lives in the Udon VM, not the U# proxy); null in edit mode.</summary>
        private static byte[] States(Udon.OpenWorld world)
        {
            if (!Application.isPlaying) return null;
            VRC.Udon.UdonBehaviour backing = UdonSharpEditorUtility.GetBackingUdonBehaviour(world);
            if (backing != null && backing.GetProgramVariable("state") is byte[] s) return s;
            return world.state;
        }

        /// <summary>Play mode: ring colour (green near, yellow mid, grey off). Edit mode: green.</summary>
        private static Color BoxColor(byte[] state, int i, bool selected)
        {
            float a = selected ? 0.7f : 0.2f;
            if (state == null || i >= state.Length) return new Color(0.4f, 1f, 0.4f, a);
            switch (state[i])
            {
                case Udon.OpenWorld.StateNear: return new Color(0.3f, 1f, 0.3f, 0.9f);
                case Udon.OpenWorld.StateMid: return new Color(1f, 0.85f, 0.2f, 0.8f);
                default: return new Color(0.5f, 0.5f, 0.5f, a);
            }
        }

        private static string Details(Udon.OpenWorld world, Preview p, int i)
        {
            string text = ChunkAssigner.RootName(i % world.chunksX, i / world.chunksX) + "\nObjects " + p.objects[i] +
                          "  Blocks " + p.blocks[i] + "  Colliders " + p.colliders[i];
            if (p.trees[i] > 0) text += "\nTerrain trees " + p.trees[i];
            if (p.state != null && i < p.state.Length)
                text += "\n" + (p.state[i] == Udon.OpenWorld.StateNear ? "Near" : p.state[i] == Udon.OpenWorld.StateMid ? "Mid" : "Off");
            return text;
        }
    }

    /// <summary>
    /// Creates the UdonSharpProgramAsset next to each U# script in this package when the .asset file is missing.
    /// Never touches an existing file (same rule as DigHoleIt's generator).
    /// ChunkTerrain.asset is not shipped: without DigHoleIt its script isn't compiled, and a program asset for it
    /// would fail the whole U# compile. It is created here once DigHoleIt is in the project.
    /// </summary>
    [InitializeOnLoad]
    internal static class OpenWorldProgramAssetGenerator
    {
        private static readonly string[] UdonFolders =
        {
            "Packages/com.logiccuteguy.openworld/Runtime/Udon",
            "Packages/com.logiccuteguy.openworld/Runtime/Terrain",
        };

        static OpenWorldProgramAssetGenerator()
        {
            EditorApplication.delayCall += Generate;
        }

        [MenuItem("Tools/OpenWorld/Create Missing U# Program Assets")]
        private static void Generate()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                EditorApplication.delayCall += Generate;
                return;
            }
            if (!AssetDatabase.IsValidFolder(UdonFolders[0])) return;

            bool created = false;
            foreach (string guid in AssetDatabase.FindAssets("t:MonoScript", UdonFolders))
            {
                string scriptPath = AssetDatabase.GUIDToAssetPath(guid);
                string assetPath = Path.ChangeExtension(scriptPath, ".asset").Replace('\\', '/');
                if (File.Exists(Path.GetFullPath(assetPath))) continue;

                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(scriptPath);
                System.Type type = script != null ? script.GetClass() : null;
                if (type == null || type.IsAbstract || !typeof(UdonSharpBehaviour).IsAssignableFrom(type)) continue;

                var program = ScriptableObject.CreateInstance<UdonSharpProgramAsset>();
                if (MonoScript.FromScriptableObject(program) == null)
                {
                    Object.DestroyImmediate(program);
                    return;
                }
                program.sourceCsScript = script;
                AssetDatabase.CreateAsset(program, assetPath);
                Debug.Log("[OpenWorld] Created U# program asset " + assetPath);
                created = true;
            }

            if (!created) return;
            AssetDatabase.SaveAssets();
            UdonSharpProgramAsset.CompileAllCsPrograms();
        }
    }
}
