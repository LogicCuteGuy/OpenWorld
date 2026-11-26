using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Checks a <see cref="Udon.OpenWorld"/> against its rules and the starting budgets (DESIGN.md section 10).
    /// Per chunk: draw calls and triangles of its GameObject content (LOD 0, Block sources excluded), Block instances,
    /// texture memory of its materials. Budgets are checked on the worst active window: the (2 x mid rings + 1)^2 chunks
    /// around the busiest chunk, all assumed in view, with Blocks drawn instanced (one draw per 1023 instances per type)
    /// and impostor pages added. Terrains, Dig Zones, entities and avatars are not counted.
    /// </summary>
    public static class WorldValidator
    {
        public enum Level { Info, Warning, Error }

        public sealed class Issue
        {
            public Level level;
            public string message;
            public Object context;
        }

        public sealed class Budget
        {
            public string name;
            public int rings;
            public int draws, drawLimit;
            public long tris, trisLimit;
            public long textureBytes;
            public long streamedBytes, streamedLimit;
            public int worstChunk = -1;
            public bool Ok => draws <= drawLimit && tris <= trisLimit && streamedBytes <= streamedLimit;
        }

        public sealed class Report
        {
            public int[] draws;
            public long[] tris;
            public int[] blocks;
            public long[] textureBytes;
            public Budget pc, quest;
            public readonly List<Issue> issues = new List<Issue>();
            public int Count(Level l) => issues.FindAll(i => i.level == l).Count;
        }

        // DESIGN.md section 10. Tune after profiling on a device.
        public const int QuestDraws = 150, PcDraws = 400;
        public const long QuestTris = 150_000, PcTris = 1_000_000;
        public const long QuestStreamed = 128L << 20, PcStreamed = 512L << 20;
        public const int QuestRings = 2, PcRings = 3;
        public const int InstancesPerDraw = 1023;

        public static Report Run(Udon.OpenWorld w)
        {
            var r = new Report();
            int n = w.chunksX * w.chunksZ;
            r.draws = new int[n];
            r.tris = new long[n];
            r.blocks = new int[n];
            r.textureBytes = new long[n];
            if (n <= 0 || w.chunkSize <= 0f)
            {
                Add(r, Level.Error, "Grid is empty: set Chunk Size, Chunks X and Chunks Z.", w);
                return r;
            }
            CheckRules(w, r, n);

            var blockSources = new HashSet<Renderer>();
            if (w.blockSourceRenderers != null)
                foreach (Renderer s in w.blockSourceRenderers) if (s != null) blockSources.Add(s);
            var textures = new List<HashSet<Texture>>();
            for (int c = 0; c < n; c++)
            {
                var set = new HashSet<Texture>();
                textures.Add(set);
                Transform root = w.chunkRoots != null && c < w.chunkRoots.Length ? w.chunkRoots[c] : null;
                if (root == null) continue;
                var hidden = HigherLods(root);
                foreach (Renderer rend in root.GetComponentsInChildren<Renderer>())
                {
                    if (!rend.enabled || blockSources.Contains(rend) || hidden.Contains(rend)) continue;
                    Mesh mesh = MeshOf(rend);
                    Material[] mats = rend.sharedMaterials;
                    r.draws[c] += mats.Length;
                    if (mesh != null) r.tris[c] += Tris(mesh, mats.Length);
                    Collect(mats, set);
                    if (rend.bounds.extents.x > w.chunkSize || rend.bounds.extents.z > w.chunkSize)
                        Add(r, Level.Warning, rend.name + " is wider than two chunks: it pops in and out with one chunk.", rend);
                }
            }
            int types = w.blockMeshes != null ? w.blockMeshes.Length : 0;
            int[,] perType = new int[n, types];
            if (types > 0 && w.blockRange != null && w.blockRange.Length == n * types + 1)
                for (int c = 0; c < n; c++)
                    for (int t = 0; t < types; t++)
                    {
                        int k = c * types + t;
                        perType[c, t] = w.blockRange[k + 1] - w.blockRange[k];
                        r.blocks[c] += perType[c, t];
                        if (perType[c, t] > 0 && w.blockMaterials[t] != null) Collect(new[] { w.blockMaterials[t] }, textures[c]);
                    }
            for (int c = 0; c < n; c++)
                foreach (Texture tex in textures[c]) r.textureBytes[c] += TextureBytes(tex);
            long[] typeTris = new long[types];
            for (int t = 0; t < types; t++)
                // Budgets count LOD 0: the higher LOD copies of the same Blocks are drawn instead of it, never with it.
                if (w.blockMeshes[t] != null && (w.blockLodNear == null || t >= w.blockLodNear.Length || w.blockLodNear[t] <= 0f))
                    typeTris[t] = w.blockMeshes[t].GetIndexCount(Mathf.Clamp(w.blockSubmeshes[t], 0, w.blockMeshes[t].subMeshCount - 1)) / 3;

            int impostorDraws = w.impostorRoot != null ? w.impostorRoot.GetComponentsInChildren<Renderer>().Length : 0;
            long streamed = StreamedBytes(w);
            r.pc = Window(w, r, textures, perType, typeTris, w.midRingsDesktop, impostorDraws, "PC", PcDraws, PcTris, PcStreamed, streamed);
            r.quest = Window(w, r, textures, perType, typeTris, w.midRingsMobile, impostorDraws, "Quest", QuestDraws, QuestTris, QuestStreamed, streamed);
            foreach (Budget b in new[] { r.pc, r.quest })
            {
                if (b.draws > b.drawLimit) Add(r, Level.Warning, b.name + ": " + b.draws + " draw calls in the busiest window (budget " + b.drawLimit + "). Merge meshes, turn props into Blocks or lower the mid rings.", w);
                if (b.tris > b.trisLimit) Add(r, Level.Warning, b.name + ": " + b.tris.ToString("N0") + " triangles in the busiest window (budget " + b.trisLimit.ToString("N0") + "). Use LODs or lighter meshes, or lower the mid rings.", w);
                if (b.streamedBytes > b.streamedLimit) Add(r, Level.Warning, b.name + ": up to " + Mb(b.streamedBytes) + " of streamed textures resident (budget " + Mb(b.streamedLimit) + "). Set a Load Distance on OpenWorldStream or ship smaller images.", w);
            }
            return r;
        }

        private static void CheckRules(Udon.OpenWorld w, Report r, int n)
        {
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(w);
            if (w.chunkRoots == null || w.chunkRoots.Length != n)
                Add(r, Level.Error, "Chunk roots don't match the grid. Click Assign To Chunks.", w);
            if (w.nearRingsDesktop > w.midRingsDesktop || w.nearRingsMobile > w.midRingsMobile)
                Add(r, Level.Error, "Near rings must not exceed the mid rings.", w);
            if (w.midRingsMobile > QuestRings)
                Add(r, Level.Warning, "Quest mid rings " + w.midRingsMobile + " > " + QuestRings + " (starting budget).", w);
            if (w.midRingsDesktop > PcRings)
                Add(r, Level.Warning, "PC mid rings " + w.midRingsDesktop + " > " + PcRings + " (starting budget).", w);
            if (w.changesPerFrameMobile > 1)
                Add(r, Level.Warning, "Quest applies " + w.changesPerFrameMobile + " chunk changes per frame; 1 avoids hitches.", w);
            if (cfg.impostorMergeRings * cfg.impostorBlockChunks + 1 <= Mathf.Max(w.midRingsDesktop, w.midRingsMobile))
                Add(r, Level.Error, "Merge Rings x Block Chunks + 1 must exceed the mid rings, or block impostors cover streamed chunks.", w);

            // Content left directly under the world (not kept there on purpose) is never streamed.
            foreach (Transform child in w.transform)
            {
                if (child == w.impostorRoot || child == w.regionRoot || child.name.StartsWith("Chunk_")) continue;
                if (child.GetComponentInChildren<Udon.ChunkEntity>(true) != null || child.GetComponentInChildren<Terrain>(true) != null
                    || TerrainBinder.IsZone(child)) continue;
                // A plain folder Assign To Chunks emptied.
                if (child.childCount == 0 && child.GetComponents<Component>().Length == 1) continue;
                if (w.ChunkIndexAt(child.position) >= 0)
                    Add(r, Level.Error, child.name + " is inside the grid but not in a chunk root. Click Assign To Chunks.", child);
            }

            int types = w.blockMeshes != null ? w.blockMeshes.Length : 0;
            // Block and Grid Prefabs: both become Block sources.
            var blockPrefabs = new HashSet<GameObject>();
            if (cfg.blockPrefabs != null) blockPrefabs.UnionWith(cfg.blockPrefabs);
            if (cfg.gridPrefabs != null)
                foreach (GridPrefab g in cfg.gridPrefabs)
                    if (g != null) blockPrefabs.Add(g.prefab);
            blockPrefabs.Remove(null);
            if (blockPrefabs.Count > 0)
            {
                if (types == 0 || w.blockRange == null)
                    Add(r, Level.Error, "Block Prefabs are set but no Blocks are baked. Click Assign To Chunks.", w);
                int sources = cfg.blockSourceRoots != null ? cfg.blockSourceRoots.Length : 0;
                int found = 0;
                Dictionary<GameObject, GameObject> recorded = PrefabSources.Map(cfg);
                foreach (Transform root in w.chunkRoots ?? new Transform[0])
                    if (root != null)
                        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                            if (PrefabSources.Outermost(t.gameObject, recorded, out GameObject p) == t.gameObject
                                && blockPrefabs.Contains(p) && t.GetComponentInChildren<Udon.BlockEntity>(true) == null) found++;
                if (found != sources)
                    Add(r, Level.Error, "Block layout is stale: " + found + " Block prefab instances in chunks, " + sources + " baked. Click Assign To Chunks.", w);
            }
            for (int t = 0; t < types; t++)
            {
                Material m = w.blockMaterials[t];
                if (m == null || w.blockMeshes[t] == null)
                    Add(r, Level.Error, "Block type " + t + " lost its mesh or material. Click Assign To Chunks.", w);
                else if (!m.enableInstancing)
                    Add(r, Level.Error, "Material " + m.name + " (Block type " + t + ") has GPU Instancing off; its Blocks won't draw.", m);
            }
            if (n > 1 && (w.impostorMaterials == null || w.impostorMaterials.Length == 0))
                Add(r, Level.Warning, "No impostors baked: chunks beyond the mid rings show nothing. Click Bake Impostors.", w);
            if (w.colliderStart == null || w.colliderStart.Length != n + 1)
                Add(r, Level.Error, "Chunk colliders aren't baked. Click Assign To Chunks.", w);
            if (w.editable && (w.regionEdits == null || w.regionEdits.Length != w.RegionsX() * w.RegionsZ()))
                Add(r, Level.Error, "Editable world without an edit manager per region. Click Assign To Chunks.", w);
        }

        private static Budget Window(Udon.OpenWorld w, Report r, List<HashSet<Texture>> textures, int[,] perType,
            long[] typeTris, int rings, int impostorDraws, string name, int drawLimit, long trisLimit, long streamedLimit, long streamed)
        {
            var b = new Budget { name = name, rings = rings, drawLimit = drawLimit, trisLimit = trisLimit, streamedLimit = streamedLimit, streamedBytes = streamed };
            int types = typeTris.Length;
            var counts = new int[types];
            long bestScore = -1;
            for (int cz = 0; cz < w.chunksZ; cz++)
                for (int cx = 0; cx < w.chunksX; cx++)
                {
                    int draws = impostorDraws;
                    long tris = 0;
                    System.Array.Clear(counts, 0, types);
                    for (int z = Mathf.Max(0, cz - rings); z <= Mathf.Min(w.chunksZ - 1, cz + rings); z++)
                        for (int x = Mathf.Max(0, cx - rings); x <= Mathf.Min(w.chunksX - 1, cx + rings); x++)
                        {
                            int c = z * w.chunksX + x;
                            draws += r.draws[c];
                            tris += r.tris[c];
                            for (int t = 0; t < types; t++) counts[t] += perType[c, t];
                        }
                    for (int t = 0; t < types; t++)
                    {
                        draws += (counts[t] + InstancesPerDraw - 1) / InstancesPerDraw;
                        tris += counts[t] * typeTris[t];
                    }
                    // Busiest = most over budget, measured relative to each limit.
                    long score = (long)draws * 1_000_000 / drawLimit + tris * 1_000_000 / trisLimit;
                    if (score <= bestScore) continue;
                    bestScore = score;
                    b.draws = draws;
                    b.tris = tris;
                    b.worstChunk = cz * w.chunksX + cx;
                }
            if (b.worstChunk >= 0)
            {
                var set = new HashSet<Texture>();
                int wx = b.worstChunk % w.chunksX, wz = b.worstChunk / w.chunksX;
                for (int z = Mathf.Max(0, wz - rings); z <= Mathf.Min(w.chunksZ - 1, wz + rings); z++)
                    for (int x = Mathf.Max(0, wx - rings); x <= Mathf.Min(w.chunksX - 1, wx + rings); x++)
                        set.UnionWith(textures[z * w.chunksX + x]);
                foreach (Texture t in set) b.textureBytes += TextureBytes(t);
            }
            return b;
        }

        /// <summary>
        /// Downloaded textures resident at worst: all of them when Load Distance is 0, else the most whose users lie
        /// within Load Distance x Unload Factor of one chunk centre. RGBA32 with mips, as VRChat's image downloader keeps them.
        /// </summary>
        private static long StreamedBytes(Udon.OpenWorld w)
        {
            long best = 0;
            foreach (Udon.OpenWorldStream s in Object.FindObjectsOfType<Udon.OpenWorldStream>(true))
            {
                if (s.world != w || s.entryTargetStart == null || s.entryCenter == null) continue;
                int entries = s.entryCenter.Length;
                var size = new long[entries];
                for (int e = 0; e < entries && e + 1 < s.entryTargetStart.Length; e++)
                {
                    int t = s.entryTargetStart[e];
                    if (t >= s.entryTargetStart[e + 1] || s.targetMaterials[t] == null) continue;
                    Texture tex = s.targetMaterials[t].GetTexture(s.targetProperties[t]);
                    if (tex != null) size[e] = (long)tex.width * tex.height * 4 * 4 / 3;
                }
                float reach = s.loadDistance * Mathf.Max(1f, s.unloadFactor);
                int n = s.loadDistance > 0f ? w.chunksX * w.chunksZ : 1;
                for (int c = 0; c < n; c++)
                {
                    long sum = 0;
                    Vector3 p = w.ChunkCenter(c);
                    for (int e = 0; e < entries; e++)
                    {
                        if (s.loadDistance > 0f)
                        {
                            var b = new Bounds(s.entryCenter[e], s.entryExtents[e] * 2f);
                            p.y = s.entryCenter[e].y;
                            if (b.SqrDistance(p) > reach * reach) continue;
                        }
                        sum += size[e];
                    }
                    if (sum > best) best = sum;
                }
            }
            return best;
        }

        internal static HashSet<Renderer> HigherLods(Transform root)
        {
            var set = new HashSet<Renderer>();
            foreach (LODGroup g in root.GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] lods = g.GetLODs();
                for (int i = 1; i < lods.Length; i++)
                    foreach (Renderer r in lods[i].renderers) if (r != null) set.Add(r);
            }
            return set;
        }

        private static Mesh MeshOf(Renderer r)
        {
            if (r is SkinnedMeshRenderer s) return s.sharedMesh;
            var f = r.GetComponent<MeshFilter>();
            return f != null ? f.sharedMesh : null;
        }

        private static long Tris(Mesh mesh, int materials)
        {
            long tris = 0;
            int subs = mesh.subMeshCount;
            for (int i = 0; i < Mathf.Max(materials, 1); i++)
                tris += mesh.GetIndexCount(Mathf.Min(i, subs - 1)) / 3;
            return tris;
        }

        private static void Collect(Material[] mats, HashSet<Texture> set)
        {
            foreach (Material m in mats)
            {
                if (m == null) continue;
                foreach (int id in m.GetTexturePropertyNameIDs())
                {
                    Texture t = m.GetTexture(id);
                    if (t != null) set.Add(t);
                }
            }
        }

        private static System.Reflection.MethodInfo _storageSize;

        /// <summary>Memory of a texture as imported for the active build target (Unity's own estimate).</summary>
        public static long TextureBytes(Texture t)
        {
            if (_storageSize == null)
                _storageSize = typeof(EditorWindow).Assembly.GetType("UnityEditor.TextureUtil")?.GetMethod("GetStorageMemorySizeLong",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (_storageSize != null) return (long)_storageSize.Invoke(null, new object[] { t });
            return UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t);
        }

        public static string Mb(long bytes) => (bytes / 1048576f).ToString("0.0") + " MB";

        private static void Add(Report r, Level l, string message, Object context) =>
            r.issues.Add(new Issue { level = l, message = message, context = context });
    }
}
