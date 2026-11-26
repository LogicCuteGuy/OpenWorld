using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Turns instances of <see cref="OpenWorldSettings.blockPrefabs"/> under the chunk roots into Block data: one type
    /// per (mesh, submesh, material, LOD level), one matrix per instance renderer (every LOD level; OpenWorld draws
    /// each in its LODGroup distance band), sorted by chunk then type into a float texture
    /// (3 texels per instance: localToWorld columns 0-2 in rgb, translation x/y/z in alpha). Source instances without
    /// colliders are tagged EditorOnly (left out of builds); the rest keep their colliders and have their renderers
    /// switched off at runtime. Grid prefabs (<see cref="OpenWorldSettings.gridPrefabs"/>) add their parts as types
    /// and their instances go to <see cref="GridBaker"/> instead. Called by <see cref="ChunkAssigner.Assign"/>.
    /// Returns the number of free Block instances.
    /// </summary>
    public static class BlockBaker
    {
        private const string UndoName = "Assign To Chunks";
        private const int DataWidth = 1024;

        /// <summary>Where Block data and mesh copies go. Set by <see cref="OpenWorldBuild"/> while it processes a scene.</summary>
        internal enum AssetMode
        {
            Save,   // editor: written next to the scene
            Memory, // Play mode: live objects, nothing written
            Reuse,  // build: no asset may be written, so the ones the pre-build bake wrote must match
        }

        internal static AssetMode Assets = AssetMode.Save;

        private struct Instance
        {
            public int type;
            public Matrix4x4 matrix;
        }

        public static int Bake(Udon.OpenWorld world)
        {
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(world);
            // Sources of the previous bake get their tag back, in case they are no longer blocks.
            if (cfg.blockSourceRoots != null)
                foreach (GameObject go in cfg.blockSourceRoots)
                    if (go != null && go.CompareTag("EditorOnly"))
                    {
                        Undo.RecordObject(go, UndoName);
                        go.tag = "Untagged";
                    }

            var prefabs = new HashSet<GameObject>();
            if (cfg.blockPrefabs != null)
                foreach (GameObject p in cfg.blockPrefabs)
                    if (p != null) prefabs.Add(p);

            int chunks = world.chunksX * world.chunksZ;
            var typeIndex = new Dictionary<(Mesh, int, Material, int), int>();
            var types = new List<(Mesh mesh, int sub, Material mat, int lod)>();
            // Per type: sums of the instances' LOD band (size / screen height), averaged below.
            var lodNear = new List<float>();
            var lodFar = new List<float>();
            var lodCount = new List<int>();
            var perChunk = new List<Instance>[chunks];
            var sourceRoots = new HashSet<GameObject>();
            var sourceRenderers = new HashSet<Renderer>();

            int TypeOf(Mesh mesh, int sub, Material mat, int lod, float near, float far)
            {
                var key = (mesh, sub, mat, lod);
                if (!typeIndex.TryGetValue(key, out int t))
                {
                    t = types.Count;
                    typeIndex[key] = t;
                    types.Add(key);
                    lodNear.Add(0f);
                    lodFar.Add(0f);
                    lodCount.Add(0);
                }
                lodNear[t] += near;
                lodFar[t] += far;
                lodCount[t]++;
                return t;
            }

            // Grid prefabs: their parts become Block types (whether or not they have instances, so a streamed
            // layout can place them), their instances become grid cells (GridBaker), never free Blocks.
            var gridIndex = new Dictionary<GameObject, int>();
            var gridPrefabs = new List<GameObject>();
            var gridEntries = new List<GridPrefab>();
            var partStart = new List<int>();
            var partType = new List<int>();
            var partMatrix = new List<Vector4>();
            var prefabRadius = new List<float>();
            if (cfg.gridPrefabs != null)
                foreach (GridPrefab g in cfg.gridPrefabs)
                {
                    if (g == null || g.prefab == null || gridIndex.ContainsKey(g.prefab)) continue;
                    gridIndex[g.prefab] = gridPrefabs.Count;
                    gridPrefabs.Add(g.prefab);
                    gridEntries.Add(g);
                    partStart.Add(partType.Count);
                    Transform pr = g.prefab.transform;
                    Matrix4x4 toAnchor = Matrix4x4.TRS(pr.position, pr.rotation, Vector3.one).inverse;
                    float radius = 0f;
                    foreach (MeshRenderer r in g.prefab.GetComponentsInChildren<MeshRenderer>(false))
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        if (mf == null || mf.sharedMesh == null || !r.enabled) continue;
                        Matrix4x4 m = toAnchor * r.localToWorldMatrix;
                        Bounds mb = mf.sharedMesh.bounds;
                        float scale = Mathf.Max(((Vector3)m.GetColumn(0)).magnitude, ((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude);
                        radius = Mathf.Max(radius, m.MultiplyPoint3x4(mb.center).magnitude + mb.extents.magnitude * scale);
                        Material[] mats = r.sharedMaterials;
                        int lod = LodBand(r, out float near, out float far);
                        for (int sub = 0; sub < mf.sharedMesh.subMeshCount; sub++)
                        {
                            Material mat = mats.Length == 0 ? null : mats[Mathf.Min(sub, mats.Length - 1)];
                            if (mat == null) continue;
                            partType.Add(TypeOf(mf.sharedMesh, sub, mat, lod, near, far));
                            partMatrix.Add(new Vector4(m.m00, m.m10, m.m20, m.m03));
                            partMatrix.Add(new Vector4(m.m01, m.m11, m.m21, m.m13));
                            partMatrix.Add(new Vector4(m.m02, m.m12, m.m22, m.m23));
                        }
                    }
                    prefabRadius.Add(radius);
                }
            partStart.Add(partType.Count);
            var gridInstances = new List<GameObject>();
            var gridPrefabOf = new Dictionary<GameObject, int>();
            Dictionary<GameObject, GameObject> recorded = PrefabSources.Map(cfg);

            for (int c = 0; c < chunks && prefabs.Count + gridIndex.Count > 0; c++)
            {
                Transform root = world.chunkRoots[c];
                if (root == null) continue;
                foreach (MeshRenderer r in root.GetComponentsInChildren<MeshRenderer>(true))
                {
                    GameObject inst = PrefabSources.Outermost(r.gameObject, recorded, out GameObject source);
                    if (inst == null) continue;
                    bool grid = gridIndex.TryGetValue(source, out int gp);
                    if (!grid && !prefabs.Contains(source)) continue;
                    // Block Entities need their GameObject (behaviour, state); they are never instanced.
                    if (inst.GetComponentInChildren<Udon.BlockEntity>(true) != null) continue;
                    if (grid)
                    {
                        if (!gridPrefabOf.ContainsKey(inst))
                        {
                            gridPrefabOf[inst] = gp;
                            gridInstances.Add(inst);
                        }
                        sourceRenderers.Add(r);
                        sourceRoots.Add(inst);
                        continue;
                    }
                    var mf = r.GetComponent<MeshFilter>();
                    if (mf == null || mf.sharedMesh == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    Material[] mats = r.sharedMaterials;
                    int lod = LodBand(r, out float near, out float far);
                    for (int sub = 0; sub < mf.sharedMesh.subMeshCount; sub++)
                    {
                        Material mat = mats.Length == 0 ? null : mats[Mathf.Min(sub, mats.Length - 1)];
                        if (mat == null) continue;
                        int t = TypeOf(mf.sharedMesh, sub, mat, lod, near, far);
                        if (perChunk[c] == null) perChunk[c] = new List<Instance>();
                        perChunk[c].Add(new Instance { type = t, matrix = r.localToWorldMatrix });
                    }
                    sourceRenderers.Add(r);
                    sourceRoots.Add(inst);
                }
            }

            int typeCount = types.Count;
            var range = new int[chunks * typeCount + 1];
            var typeTotal = new int[typeCount];
            var sorted = new List<Matrix4x4>();
            var probeAt = new List<Vector3>();
            for (int c = 0; c < chunks; c++)
            for (int t = 0; t < typeCount; t++)
            {
                range[c * typeCount + t] = sorted.Count;
                if (perChunk[c] == null) continue;
                foreach (Instance i in perChunk[c])
                    if (i.type == t)
                    {
                        sorted.Add(i.matrix);
                        // Where a MeshRenderer samples its probe: the centre of its world bounds.
                        probeAt.Add(i.matrix.MultiplyPoint3x4(types[t].mesh.bounds.center));
                        typeTotal[t]++;
                    }
            }
            range[chunks * typeCount] = sorted.Count;

            Texture2D data = null;
            if (sorted.Count > 0)
            {
                int width = Mathf.Min(DataWidth, sorted.Count * 3);
                int height = (sorted.Count * 3 + width - 1) / width;
                var px = new Color[width * height];
                for (int k = 0; k < sorted.Count; k++)
                {
                    Matrix4x4 m = sorted[k];
                    px[k * 3] = new Color(m.m00, m.m10, m.m20, m.m03);
                    px[k * 3 + 1] = new Color(m.m01, m.m11, m.m21, m.m13);
                    px[k * 3 + 2] = new Color(m.m02, m.m12, m.m22, m.m23);
                }
                data = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true)
                {
                    name = "BlockData", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
                };
                data.SetPixels(px);
                data.Apply(false, false); // stays readable: OpenWorld reads it with GetPixels
                data = SaveAsset(world, data, "BlockData.asset");
            }

            foreach ((Mesh _, int _, Material mat, int _) in types)
                if (!mat.enableInstancing)
                {
                    // Not undoable on purpose: a temporary layout (ChunkAssigner.WithTempAssign) must not turn it off again.
                    mat.enableInstancing = true;
                    EditorUtility.SetDirty(mat);
                    Debug.Log("[OpenWorld] Enabled GPU Instancing on material " + mat.name + " (needed for Blocks).", mat);
                }

            foreach (GameObject inst in sourceRoots)
            {
                // A kept source must not draw its other LODs over the instanced LOD 0 either.
                sourceRenderers.UnionWith(WorldValidator.HigherLods(inst.transform));
                if (inst.GetComponentInChildren<Collider>(true) == null)
                {
                    if (!ChunkAssigner.Temp) Undo.RecordObject(inst, UndoName);
                    inst.tag = "EditorOnly";
                }
            }

            Undo.RecordObject(world, UndoName);
            Undo.RecordObject(cfg, UndoName);
            world.blockMeshes = new Mesh[typeCount];
            world.blockSubmeshes = new int[typeCount];
            world.blockMaterials = new Material[typeCount];
            world.blockLodNear = new float[typeCount];
            world.blockLodFar = new float[typeCount];
            var meshCopies = new Dictionary<Mesh, Mesh>();
            for (int t = 0; t < typeCount; t++)
            {
                world.blockMeshes[t] = AsProjectAsset(world, types[t].mesh, meshCopies);
                world.blockSubmeshes[t] = types[t].sub;
                world.blockMaterials[t] = types[t].mat;
                // ponytail: one band per type from the instances' mean scale; per-instance bands if scales vary a lot.
                world.blockLodNear[t] = lodNear[t] / lodCount[t];
                world.blockLodFar[t] = lodFar[t] / lodCount[t];
            }
            world.blockTypeTotal = typeTotal;
            world.blockRange = range;
            world.blockData = data;
            BakeLight(world, range, typeCount, probeAt);
            world.blockSourceRenderers = new List<Renderer>(sourceRenderers).ToArray();
            cfg.blockSourceRoots = new List<GameObject>(sourceRoots).ToArray();
            bool hasGrid = gridPrefabs.Count > 0;
            world.gridPartStart = hasGrid ? partStart.ToArray() : null;
            world.gridPartType = hasGrid ? partType.ToArray() : null;
            world.gridPartMatrix = hasGrid ? partMatrix.ToArray() : null;
            world.gridPrefabRadius = hasGrid ? prefabRadius.ToArray() : null;
            if (hasGrid) GridBaker.Bake(world, cfg, gridInstances, gridPrefabOf, gridEntries);
            else
            {
                world.gridRegionData = null;
                world.gridPrefabLayers = null;
                world.gridPrefabFootprint = null;
            }
            return sorted.Count;
        }

        /// <summary>
        /// Samples the scene's baked light probes for every Block (blockLight, OpenWorld.LightTexels texels each, in the
        /// shader's unity_SH* / unity_ProbesOcclusion layout) and per chunk (chunkLight: the mean of its Blocks, or the
        /// probe at its centre). Without light probes both stay null and Blocks use Unity's per-batch probe.
        /// </summary>
        private static void BakeLight(Udon.OpenWorld world, int[] range, int typeCount, List<Vector3> probeAt)
        {
            const int n = Udon.OpenWorld.LightTexels;
            int chunks = world.chunksX * world.chunksZ;
            world.blockLight = null;
            world.chunkLight = null;
            LightProbes probes = LightmapSettings.lightProbes;
            if (probes == null || probes.count == 0 || typeCount == 0) return;

            int count = probeAt.Count;
            Vector4[] vectors = Probe(probeAt.ToArray());
            float meanY = world.transform.position.y;
            if (count > 0)
            {
                meanY = 0f;
                foreach (Vector3 p in probeAt) meanY += p.y;
                meanY /= count;
            }
            var centers = new Vector3[chunks];
            for (int c = 0; c < chunks; c++)
            {
                Vector3 cc = world.ChunkCenter(c);
                centers[c] = new Vector3(cc.x, meanY, cc.z);
            }
            Vector4[] centerVectors = Probe(centers);
            var chunkLight = new Vector4[chunks * n];
            for (int c = 0; c < chunks; c++)
            {
                int from = range[c * typeCount];
                int to = range[(c + 1) * typeCount];
                for (int v = 0; v < n; v++)
                {
                    if (to <= from)
                    {
                        chunkLight[c * n + v] = centerVectors[c * n + v];
                        continue;
                    }
                    Vector4 sum = Vector4.zero;
                    for (int k = from; k < to; k++) sum += vectors[k * n + v];
                    chunkLight[c * n + v] = sum / (to - from);
                }
            }
            world.chunkLight = chunkLight;
            if (count == 0) return;

            int width = Mathf.Min(DataWidth, count * n);
            int height = (count * n + width - 1) / width;
            var px = new Color[width * height];
            for (int i = 0; i < count * n; i++) px[i] = vectors[i];
            var tex = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true)
            {
                name = "BlockLight", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            tex.SetPixels(px);
            tex.Apply(false, false); // stays readable: OpenWorld reads it with GetPixels
            world.blockLight = SaveAsset(world, tex, "BlockLight.asset");
        }

        /// <summary>Interpolated probe at each position as LightTexels vectors (unity_SHAr .. SHC, ProbesOcclusion).</summary>
        internal static Vector4[] Probe(Vector3[] positions)
        {
            const int n = Udon.OpenWorld.LightTexels;
            var sh = new UnityEngine.Rendering.SphericalHarmonicsL2[positions.Length];
            var occ = new Vector4[positions.Length];
            if (positions.Length > 0) LightProbes.CalculateInterpolatedLightAndOcclusionProbes(positions, sh, occ);
            var o = new Vector4[positions.Length * n];
            for (int i = 0; i < positions.Length; i++)
            {
                UnityEngine.Rendering.SphericalHarmonicsL2 s = sh[i];
                // Same packing as MaterialPropertyBlock.CopySHCoefficientArraysFrom.
                for (int ch = 0; ch < 3; ch++)
                {
                    o[i * n + ch] = new Vector4(s[ch, 3], s[ch, 1], s[ch, 2], s[ch, 0] - s[ch, 6]);
                    o[i * n + 3 + ch] = new Vector4(s[ch, 4], s[ch, 5], s[ch, 6] * 3f, s[ch, 7]);
                }
                o[i * n + 6] = new Vector4(s[0, 8], s[1, 8], s[2, 8], 1f);
                o[i * n + 7] = occ[i];
            }
            return o;
        }

        /// <summary>
        /// LOD level of <paramref name="r"/> in its LODGroup (-1 without one) and the band it is drawn in, as world size
        /// / screen height: OpenWorld multiplies both by LOD bias / (2 tan(fov / 2)) to get metres. Near = where the
        /// previous level ends (0 for LOD 0), far = the level's own transition (0 = never culled).
        /// </summary>
        internal static int LodBand(Renderer r, out float near, out float far)
        {
            near = 0f;
            far = 0f;
            LODGroup group = r.GetComponentInParent<LODGroup>(true);
            if (group == null) return -1;
            LOD[] lods = group.GetLODs();
            int first = -1;
            int last = -1;
            for (int i = 0; i < lods.Length; i++)
                if (System.Array.IndexOf(lods[i].renderers, r) >= 0)
                {
                    if (first < 0) first = i;
                    last = i;
                }
            if (first < 0) return -1;
            Vector3 s = group.transform.lossyScale;
            float size = group.size * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            if (first > 0) near = size / Mathf.Max(lods[first - 1].screenRelativeTransitionHeight, 1e-4f);
            if (lods[last].screenRelativeTransitionHeight > 0f) far = size / lods[last].screenRelativeTransitionHeight;
            return first;
        }

        /// <summary>
        /// Saves next to the impostors when the scene is saved (otherwise the texture lives in the scene). Returns the
        /// texture to use: <paramref name="data"/>, or in a build the identical saved one.
        /// </summary>
        internal static Texture2D SaveAsset(Udon.OpenWorld world, Texture2D data, string file)
        {
            if (Assets == AssetMode.Memory) return data;
            string folder = Folder(world);
            if (folder == null) return data;
            string path = folder + "/" + file;
            if (Assets == AssetMode.Reuse)
            {
                var saved = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (saved == null || saved.width != data.width || saved.height != data.height
                    || !Same(saved.GetPixels(), data.GetPixels()))
                    throw new UnityEditor.Build.BuildFailedException("[OpenWorld] " + file + " changed after the pre-build bake. Build again.");
                return saved;
            }
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(data, path);
            return data;
        }

        private static bool Same(Color[] a, Color[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>
        /// Udon's serializer drops references to Unity's built-in meshes ("Library/unity default resources") and to
        /// meshes that only live in a scene, so those are copied to a project asset. Imported meshes are used as is.
        /// </summary>
        private static Mesh AsProjectAsset(Udon.OpenWorld world, Mesh mesh, Dictionary<Mesh, Mesh> copies)
        {
            string path = AssetDatabase.GetAssetPath(mesh);
            if (path.StartsWith("Assets/") || path.StartsWith("Packages/")) return mesh;
            if (copies.TryGetValue(mesh, out Mesh copy)) return copy;
            string folder = Folder(world);
            if (folder == null) return mesh;
            string copyPath = folder + "/BlockMesh_" + mesh.name + ".asset";
            // ponytail: Play mode writes nothing, so it uses the copy of an earlier bake; without one that type draws nothing.
            if (Assets == AssetMode.Memory)
            {
                copy = AssetDatabase.LoadAssetAtPath<Mesh>(copyPath);
                return copy != null ? copy : mesh;
            }
            if (Assets == AssetMode.Reuse)
            {
                copy = AssetDatabase.LoadAssetAtPath<Mesh>(copyPath);
                if (copy == null)
                    throw new UnityEditor.Build.BuildFailedException("[OpenWorld] Missing " + copyPath + " from the pre-build bake. Build again.");
                copies[mesh] = copy;
                return copy;
            }
            copy = Object.Instantiate(mesh);
            copy.name = mesh.name;
            AssetDatabase.DeleteAsset(copyPath);
            AssetDatabase.CreateAsset(copy, copyPath);
            copies[mesh] = copy;
            return copy;
        }

        private static string Folder(Udon.OpenWorld world)
        {
            string scenePath = world.gameObject.scene.path;
            if (string.IsNullOrEmpty(scenePath)) return null;
            string folder = Path.GetDirectoryName(scenePath).Replace('\\', '/') + "/" +
                            Path.GetFileNameWithoutExtension(scenePath) + "_OpenWorld";
            if (Assets == AssetMode.Save && !AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder(Path.GetDirectoryName(folder).Replace('\\', '/'), Path.GetFileName(folder));
            return folder;
        }
    }
}
