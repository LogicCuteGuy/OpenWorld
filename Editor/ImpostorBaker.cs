using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Bakes hemi-octahedral impostors at two levels: one per chunk (level 0, small frames, shown just outside the
    /// streamed rings) and one per block of impostorBlockChunks x impostorBlockChunks chunks (level 1, shown farther
    /// out). Each is frames x frames orthographic captures over the upper hemisphere, lit by the scene (lighting is
    /// baked into the colour; fog is applied at runtime). Impostors are packed into atlas pages of at most 2048;
    /// each page becomes one mesh + material = one draw call. Assets go to "&lt;scene folder&gt;/&lt;scene name&gt;_OpenWorld/";
    /// the pages are listed in OpenWorldSettings and become objects only in builds and Play mode (<see cref="Place"/>).
    /// The shader OpenWorld/Impostor must use the same direction mapping and frame basis as the helpers here.
    /// </summary>
    public static class ImpostorBaker
    {
        public const int PageSize = 2048;
        private const int CaptureLayer = 31;
        private const string RootName = "Impostors";
        private const string UndoName = "Bake Impostors";

        public static Vector2 VecToHemiOct(Vector3 v)
        {
            float l1 = Mathf.Abs(v.x) + Mathf.Abs(v.y) + Mathf.Abs(v.z);
            v.x /= l1;
            v.z /= l1;
            return new Vector2(v.x + v.z, v.x - v.z);
        }

        public static Vector3 HemiOctToVec(Vector2 e)
        {
            var t = new Vector2(e.x + e.y, e.x - e.y) * 0.5f;
            return new Vector3(t.x, 1f - Mathf.Abs(t.x) - Mathf.Abs(t.y), t.y).normalized;
        }

        /// <summary>Right/up of the capture plane for direction <paramref name="d"/> (centre towards camera).</summary>
        public static void FrameBasis(Vector3 d, out Vector3 right, out Vector3 up)
        {
            Vector3 up0 = Mathf.Abs(d.y) > 0.999f ? Vector3.forward : Vector3.up;
            right = Vector3.Cross(d, up0).normalized;
            up = Vector3.Cross(right, d);
        }

        public static Vector3 FrameDirection(int ix, int iy, int frames) =>
            HemiOctToVec(new Vector2(ix / (frames - 1f) * 2f - 1f, iy / (frames - 1f) * 2f - 1f));

        /// <summary>Smallest power-of-two page (tile..2048) that holds <paramref name="count"/> tiles.</summary>
        public static int PageSizeFor(int count, int tile)
        {
            int size = PageSize;
            while (size / 2 >= tile && (size / 2 / tile) * (size / 2 / tile) >= count) size /= 2;
            return size;
        }

        /// <summary>Bakes both impostor levels. Returns a summary, or throws with the reason it can't.</summary>
        public static string Bake(Udon.OpenWorld world)
        {
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(world);
            int b = cfg.impostorBlockChunks;
            if (b < 1) throw new System.ArgumentException("Impostor Block Chunks must be at least 1.");
            int maxMid = Mathf.Max(world.midRingsDesktop, world.midRingsMobile);
            // A block drawn as one impostor must never contain a chunk that is still streamed as real geometry.
            if (cfg.impostorMergeRings * b + 1 <= maxMid)
                throw new System.ArgumentException("Merge Rings x Block Chunks + 1 must be greater than the mid rings (" + maxMid + ").");
            string scenePath = world.gameObject.scene.path;
            if (string.IsNullOrEmpty(scenePath)) throw new System.InvalidOperationException("Save the scene first.");

            string folder = Path.GetDirectoryName(scenePath).Replace('\\', '/') + "/" +
                            Path.GetFileNameWithoutExtension(scenePath) + "_OpenWorld";
            if (!AssetDatabase.IsValidFolder(folder))
                AssetDatabase.CreateFolder(Path.GetDirectoryName(folder).Replace('\\', '/'), Path.GetFileName(folder));
            // Only this world's pages: the folder is per scene, and other worlds in it keep theirs.
            DeletePages(cfg);
            // ponytail: two worlds with the same name in one scene still share page names; rename one.
            string prefix = "ImpostorPage_" + string.Join("_", world.name.Split(Path.GetInvalidFileNameChars())) + "_";

            var meshes = new List<Mesh>();
            var materials = new List<Material>();
            string summary = null;
            // Captured from the chunk layout of a build, which the edit scene gets only for the bake.
            ChunkAssigner.WithTempAssign(world, false, () =>
                summary = BakeSorted(world, cfg, folder, prefix, meshes, materials));

            Undo.RecordObject(cfg, UndoName);
            cfg.impostorPageMeshes = meshes.ToArray();
            cfg.impostorPageMaterials = materials.ToArray();
            EditorUtility.SetDirty(cfg);
            EditorSceneManager.MarkSceneDirty(world.gameObject.scene);
            return summary;
        }

        private static string BakeSorted(Udon.OpenWorld world, OpenWorldSettings cfg, string folder, string prefix, List<Mesh> meshes,
            List<Material> materials)
        {
            int b = cfg.impostorBlockChunks;
            // Level 0: chunks with something visible. Level 1: blocks holding at least one such chunk.
            var chunkItems = new List<Item>();
            int blocksX = (world.chunksX + b - 1) / b;
            int blocksZ = (world.chunksZ + b - 1) / b;
            var blockRoots = new List<Transform>[blocksX * blocksZ];
            for (int i = 0; i < world.chunkRoots.Length; i++)
            {
                // The chunk root plus its far roots (OpenWorld Objects), so far objects stay in the impostor.
                var roots = new List<Transform>();
                if (world.chunkRoots[i] != null) roots.Add(world.chunkRoots[i]);
                if (world.farRoots != null)
                    for (int k = 0; k < world.farRoots.Length; k++)
                        if (world.farChunk[k] == i && world.farRoots[k] != null) roots.Add(world.farRoots[k]);
                if (!roots.Exists(r => r.GetComponentInChildren<Renderer>() != null)) continue;
                int x = i % world.chunksX, z = i / world.chunksX;
                chunkItems.Add(new Item { roots = roots.ToArray(), coord = new Vector2(x, z) });
                int bi = z / b * blocksX + x / b;
                if (blockRoots[bi] == null) blockRoots[bi] = new List<Transform>();
                blockRoots[bi].AddRange(roots);
            }
            var blockItems = new List<Item>();
            for (int i = 0; i < blockRoots.Length; i++)
                if (blockRoots[i] != null)
                    blockItems.Add(new Item { roots = blockRoots[i].ToArray(), coord = new Vector2(i % blocksX, i / blocksX) });

            bool fog = RenderSettings.fog;
            ShadowQuality shadows = QualitySettings.shadows;
            // Far chunks are past the shadow distance at runtime, so capture without realtime shadows (lightmaps
            // still show). Fog is applied by the impostor shader. Ambient is refreshed because a scene opened a
            // moment ago may not have computed it yet, which bakes in light without sky ambient.
            RenderSettings.fog = false;
            QualitySettings.shadows = ShadowQuality.Disable;
            DynamicGI.UpdateEnvironment();
            long texels;
            try
            {
                texels = BakeLevel(world, 0, chunkItems, cfg.impostorFrames, cfg.impostorFrameSize, folder, prefix, meshes, materials)
                       + BakeLevel(world, 1, blockItems, cfg.blockImpostorFrames, cfg.blockImpostorFrameSize, folder, prefix, meshes, materials);
            }
            finally
            {
                RenderSettings.fog = fog;
                QualitySettings.shadows = shadows;
                EditorUtility.ClearProgressBar();
                AssetDatabase.SaveAssets();
            }

            return chunkItems.Count + " chunk + " + blockItems.Count + " block impostor(s) on " + materials.Count +
                   " page(s), " + texels / 1024 + " K texels, in " + folder;
        }

        private struct Item
        {
            public Transform[] roots;
            public Vector2 coord; // chunk coordinate (level 0) or block coordinate (level 1)
        }

        /// <summary>Captures <paramref name="items"/> into pages, one mesh + material each. Returns texels used.</summary>
        private static long BakeLevel(Udon.OpenWorld world, int level, List<Item> items, int frames, int frameSize,
            string folder, string prefix, List<Mesh> meshes, List<Material> materials)
        {
            if (items.Count == 0) return 0;
            int tile = frames * frameSize;
            string label = level == 0 ? "Chunk" : "Block";
            if (frames < 2) throw new System.ArgumentException(label + " impostor frames must be at least 2.");
            if (tile > PageSize) throw new System.ArgumentException(label + " impostor frames x frame size must be at most " + PageSize + ".");
            int perSide = PageSize / tile;
            // Each page takes one perSide x perSide square of the grid, so its mesh bounds stay compact and Unity
            // culls whole pages that are behind the camera.
            items.Sort((a, b) =>
            {
                int pa = PageKey(a.coord, perSide), pb = PageKey(b.coord, perSide);
                if (pa != pb) return pa.CompareTo(pb);
                return a.coord.y != b.coord.y ? a.coord.y.CompareTo(b.coord.y) : a.coord.x.CompareTo(b.coord.x);
            });

            var cameraGo = new GameObject("ImpostorCapture") { hideFlags = HideFlags.HideAndDontSave };
            var cam = cameraGo.AddComponent<Camera>();
            cam.enabled = false;
            cam.orthographic = true;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.cullingMask = 1 << CaptureLayer;
            cam.allowHDR = false;
            cam.allowMSAA = true;
            var rt = new RenderTexture(frameSize, frameSize, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 8 };
            var depthRt = new RenderTexture(frameSize, frameSize, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Shader depthShader = Shader.Find("Hidden/OpenWorld/ImpostorDepth");
            var read = new Texture2D(frameSize, frameSize, TextureFormat.RGBA32, false, false);
            long texels = 0;
            try
            {
                int first = 0;
                for (int page = 0; first < items.Count; page++)
                {
                    // One page per grid square (items are sorted by square); a part-filled square's page shrinks.
                    int key = PageKey(items[first].coord, perSide);
                    int count = 0;
                    while (first + count < items.Count && PageKey(items[first + count].coord, perSide) == key) count++;
                    int size = PageSizeFor(count, tile);
                    int side = size / tile;
                    texels += (long)size * size;

                    string name = prefix + (level == 0 ? "c" : "b") + page;
                    var pixels = new Color32[size * size];
                    var verts = new List<Vector3>();
                    var uv0 = new List<Vector4>();
                    var uv1 = new List<Vector4>();
                    var uv2 = new List<Vector2>();
                    var tris = new List<int>();
                    float maxRadius = 0f;

                    for (int slot = 0; slot < count; slot++)
                    {
                        Item item = items[first + slot];
                        if (EditorUtility.DisplayCancelableProgressBar(UndoName, label + " " + item.coord,
                                (first + slot) / (float)items.Count))
                            throw new System.OperationCanceledException("Impostor bake cancelled.");
                        Bounds bounds = Capture(item.roots, cam, rt, depthRt, depthShader, read, frames, frameSize,
                            pixels, size, slot % side * tile, slot / side * tile);
                        float r = bounds.extents.magnitude;
                        maxRadius = Mathf.Max(maxRadius, r);

                        var rect = new Vector4(slot % side * tile / (float)size, slot / side * tile / (float)size,
                            tile / (float)size, tile / (float)size);
                        Vector3 local = world.transform.InverseTransformPoint(bounds.center); // pages sit at the world's origin
                        int v0 = verts.Count;
                        for (int k = 0; k < 4; k++)
                        {
                            verts.Add(local);
                            uv0.Add(new Vector4(k == 1 || k == 2 ? 1 : -1, k >= 2 ? 1 : -1, r, 0));
                            uv1.Add(rect);
                            uv2.Add(item.coord);
                        }
                        tris.AddRange(new[] { v0, v0 + 2, v0 + 1, v0, v0 + 3, v0 + 2 });
                    }

                    Dilate(pixels, size, 8);
                    string texPath = folder + "/" + name + ".png";
                    var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, false);
                    tex.SetPixels32(pixels);
                    File.WriteAllBytes(texPath, tex.EncodeToPNG());
                    Object.DestroyImmediate(tex);
                    AssetDatabase.ImportAsset(texPath);
                    ConfigureImporter(texPath);

                    var mesh = new Mesh { name = name };
                    mesh.SetVertices(verts);
                    mesh.SetUVs(0, uv0);
                    mesh.SetUVs(1, uv1);
                    mesh.SetUVs(2, uv2);
                    mesh.SetTriangles(tris, 0);
                    Bounds mb = mesh.bounds;
                    mb.Expand(maxRadius * 2.5f);
                    mesh.bounds = mb;
                    AssetDatabase.CreateAsset(mesh, folder + "/" + name + ".asset");

                    var mat = new Material(Shader.Find("OpenWorld/Impostor")) { name = name };
                    mat.SetTexture("_MainTex", AssetDatabase.LoadAssetAtPath<Texture2D>(texPath));
                    mat.SetFloat("_Frames", frames);
                    mat.SetFloat("_Level", level);
                    mat.SetVector("_ChunkOrigin", world.transform.position);
                    mat.SetFloat("_ChunkSize", world.chunkSize);
                    mat.SetFloat("_MidRings", world.midRingsDesktop);
                    OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(world);
                    mat.SetFloat("_BlockChunks", cfg.impostorBlockChunks);
                    mat.SetFloat("_MergeRings", cfg.impostorMergeRings);
                    AssetDatabase.CreateAsset(mat, folder + "/" + name + ".mat");
                    meshes.Add(mesh);
                    materials.Add(mat);
                    first += count;
                }
            }
            finally
            {
                cam.targetTexture = null;
                Object.DestroyImmediate(cameraGo);
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(depthRt);
                Object.DestroyImmediate(read);
            }
            return texels;
        }

        /// <summary>
        /// Builds and Play mode (and temporary layouts): one object per baked page under an "Impostors" child of the
        /// world, set as its impostorRoot / impostorMaterials. Nothing when no pages are baked.
        /// </summary>
        public static void Place(Udon.OpenWorld world)
        {
            var cfg = world.GetComponent<OpenWorldSettings>();
            if (cfg == null || cfg.impostorPageMeshes == null || cfg.impostorPageMeshes.Length == 0) return;
            var root = new GameObject(RootName);
            Undo.RegisterCreatedObjectUndo(root, UndoName);
            root.transform.SetParent(world.transform, false);
            for (int i = 0; i < cfg.impostorPageMeshes.Length; i++)
            {
                Mesh mesh = cfg.impostorPageMeshes[i];
                if (mesh == null) continue;
                var page = new GameObject(mesh.name);
                page.transform.SetParent(root.transform, false);
                page.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = page.AddComponent<MeshRenderer>();
                mr.sharedMaterial = cfg.impostorPageMaterials[i];
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.lightProbeUsage = LightProbeUsage.Off;
                mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            }
            Undo.RecordObject(world, UndoName);
            world.impostorRoot = root.transform;
            world.impostorMaterials = cfg.impostorPageMaterials;
        }

        /// <summary>Deletes the page assets (mesh, material, texture) listed in <paramref name="cfg"/>.</summary>
        private static void DeletePages(OpenWorldSettings cfg)
        {
            var paths = new HashSet<string>();
            if (cfg.impostorPageMeshes != null)
                foreach (Mesh m in cfg.impostorPageMeshes)
                    if (m != null) paths.Add(AssetDatabase.GetAssetPath(m));
            if (cfg.impostorPageMaterials != null)
                foreach (Material m in cfg.impostorPageMaterials)
                {
                    if (m == null) continue;
                    paths.Add(AssetDatabase.GetAssetPath(m));
                    if (m.mainTexture != null) paths.Add(AssetDatabase.GetAssetPath(m.mainTexture));
                }
            foreach (string path in paths)
                if (!string.IsNullOrEmpty(path)) AssetDatabase.DeleteAsset(path);
        }

        /// <summary>Lists the pages of an impostor object made by an older bake in the settings (see ChunkAssigner.Unpack).</summary>
        public static void KeepPages(Udon.OpenWorld world, OpenWorldSettings cfg)
        {
            var meshes = new List<Mesh>();
            var materials = new List<Material>();
            foreach (MeshRenderer mr in world.impostorRoot.GetComponentsInChildren<MeshRenderer>(true))
            {
                var mf = mr.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                meshes.Add(mf.sharedMesh);
                materials.Add(mr.sharedMaterial);
            }
            cfg.impostorPageMeshes = meshes.ToArray();
            cfg.impostorPageMaterials = materials.ToArray();
        }

        /// <summary>Index of the side x side square of the grid that <paramref name="coord"/> falls in.</summary>
        public static int PageKey(Vector2 coord, int side) => (int)coord.y / side * 4096 + (int)coord.x / side;

        /// <summary>
        /// DXT5 + crunch on PC (crunch shrinks the download, not VRAM); ASTC 6x6 on Android/Quest: 3.56 bits per
        /// texel instead of DXT5's 8.
        /// </summary>
        private static void ConfigureImporter(string texPath)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(texPath);
            importer.sRGBTexture = true;
            importer.alphaIsTransparency = false; // alpha is depth, not opacity; colour is already dilated
            importer.mipmapEnabled = true;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.maxTextureSize = PageSize;
            importer.textureCompression = TextureImporterCompression.Compressed;
            importer.crunchedCompression = true;
            importer.compressionQuality = 75;
            // Mobile: half-size ASTC 8x8 (2 bits per texel). VRChat caps a mobile world download at 100 MB and these
            // pages were ~2.4 MB each at 2048 / 6x6. iOS gets the same; it used to ship the PC settings.
            foreach (string platform in new[] { "Android", "iPhone" })
                importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings
                {
                    name = platform,
                    overridden = true,
                    maxTextureSize = PageSize / 2,
                    format = TextureImporterFormat.ASTC_8x8,
                });
            importer.SaveAndReimport();
        }

        /// <summary>
        /// Renders all frames of a group of chunk roots into its tile of the page. Returns the group's renderer bounds.
        /// Pixel: rgb = lit colour; a = 0 where empty, else 1 + 254 * depth, depth = (eye - r) / 2r with the camera
        /// 2r from the centre (so 0.5 = the plane through the centre). The shader uses it to correct parallax.
        /// </summary>
        private static Bounds Capture(Transform[] roots, Camera cam, RenderTexture rt, RenderTexture depthRt,
            Shader depthShader, Texture2D read, int frames, int frameSize, Color32[] page, int pageSize, int tileX, int tileY)
        {
            var wasActive = new bool[roots.Length];
            var all = new List<Transform>();
            for (int i = 0; i < roots.Length; i++)
            {
                wasActive[i] = roots[i].gameObject.activeSelf;
                roots[i].gameObject.SetActive(true);
                all.AddRange(roots[i].GetComponentsInChildren<Transform>(true));
            }
            var layers = new int[all.Count];
            for (int i = 0; i < all.Count; i++)
            {
                layers[i] = all[i].gameObject.layer;
                all[i].gameObject.layer = CaptureLayer;
            }

            bool any = false;
            var b = new Bounds();
            foreach (Transform root in roots)
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>())
            {
                if (any) b.Encapsulate(r.bounds);
                else b = r.bounds;
                any = true;
            }
            float rad = Mathf.Max(b.extents.magnitude, 0.01f);
            cam.orthographicSize = rad;
            cam.nearClipPlane = rad * 0.5f;
            cam.farClipPlane = rad * 3.5f;
            Shader.SetGlobalFloat("_ImpostorDepthNear", rad);
            Shader.SetGlobalFloat("_ImpostorDepthFar", rad * 3f);

            try
            {
                for (int iy = 0; iy < frames; iy++)
                for (int ix = 0; ix < frames; ix++)
                {
                    Vector3 d = FrameDirection(ix, iy, frames);
                    FrameBasis(d, out _, out Vector3 up);
                    cam.transform.SetPositionAndRotation(b.center + d * (rad * 2f), Quaternion.LookRotation(-d, up));
                    Color32[] black = Render(cam, rt, read, Color.black, null);
                    Color32[] white = Render(cam, rt, read, Color.white, null);
                    Color32[] depth = Render(cam, depthRt, read, Color.black, depthShader);
                    int ox = tileX + ix * frameSize;
                    int oy = tileY + iy * frameSize;
                    for (int y = 0; y < frameSize; y++)
                    for (int x = 0; x < frameSize; x++)
                    {
                        // Coverage from the difference between a black and a white background render.
                        int p = y * frameSize + x;
                        Color32 k = black[p];
                        Color32 w = white[p];
                        int diff = Mathf.Max(w.r - k.r, Mathf.Max(w.g - k.g, w.b - k.b));
                        int a = Mathf.Clamp(255 - diff, 0, 255);
                        page[(oy + y) * pageSize + ox + x] = a < 64
                            ? new Color32(0, 0, 0, 0)
                            : new Color32((byte)Mathf.Min(255, k.r * 255 / a), (byte)Mathf.Min(255, k.g * 255 / a),
                                (byte)Mathf.Min(255, k.b * 255 / a), (byte)(1 + depth[p].r * 254 / 255));
                    }
                }
            }
            finally
            {
                for (int i = 0; i < all.Count; i++) all[i].gameObject.layer = layers[i];
                for (int i = 0; i < roots.Length; i++) roots[i].gameObject.SetActive(wasActive[i]);
            }
            return b;
        }

        private static Color32[] Render(Camera cam, RenderTexture rt, Texture2D read, Color background, Shader replacement)
        {
            cam.backgroundColor = background;
            cam.targetTexture = rt;
            if (replacement != null) cam.RenderWithShader(replacement, "RenderType");
            else cam.Render();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = rt;
            read.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            read.Apply(false);
            RenderTexture.active = previous;
            return read.GetPixels32();
        }

        /// <summary>Spreads colour into transparent pixels so mipmaps and filtering don't pull in black edges.</summary>
        private static void Dilate(Color32[] px, int size, int passes)
        {
            var filled = new bool[px.Length];
            for (int i = 0; i < px.Length; i++) filled[i] = px[i].a > 0;
            var next = new List<int>();
            for (int pass = 0; pass < passes; pass++)
            {
                next.Clear();
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int i = y * size + x;
                    if (filled[i]) continue;
                    int r = 0, g = 0, bl = 0, n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= size || ny >= size) continue;
                        int j = ny * size + nx;
                        if (!filled[j]) continue;
                        r += px[j].r; g += px[j].g; bl += px[j].b; n++;
                    }
                    if (n == 0) continue;
                    px[i] = new Color32((byte)(r / n), (byte)(g / n), (byte)(bl / n), 0);
                    next.Add(i);
                }
                if (next.Count == 0) return;
                foreach (int i in next) filled[i] = true;
            }
        }
    }
}
