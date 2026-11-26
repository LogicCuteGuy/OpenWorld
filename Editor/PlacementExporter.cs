using System.Collections.Generic;
using System.IO;
using LogicCuteGuy.StreamData.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRC.SDKBase;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// OpenWorld's part of Export Stream (StreamData package): the Block layout (blocks.tga) and Grid regions
    /// (grid_x_z) of an <see cref="Udon.OpenWorldStream"/>, their hashes in the manifest, maps Strip Detail Maps drops
    /// left out of the stream, and the world's materials swapped for the fallback copies in builds.
    /// </summary>
    public sealed class PlacementExporter : IStreamExtension
    {
        // GitHub Pages gzips extensionless (octet-stream) files and the string downloader hands Udon the gzip bytes.
        // Image types like .tga aren't gzipped, and the file is raw RGBA texels anyway.
        public const string PlacementFile = "blocks.tga";
        private const int PlacementWidth = 1024;

        public bool SkipSlot(StreamData.Udon.StreamData stream, string property)
        {
            // Maps the build strips aren't worth a download.
            var s = stream as Udon.OpenWorldStream;
            OpenWorldSettings cfg = s != null && s.world != null ? s.world.GetComponent<OpenWorldSettings>() : null;
            return cfg != null && cfg.stripDetailMaps && System.Array.IndexOf(BuildSlimmer.Slots, property) >= 0;
        }

        public void Export(ExportContext ctx)
        {
            if (!(ctx.stream is Udon.OpenWorldStream stream)) return;
            if (stream.world == null) stream.world = FindWorld(stream.gameObject.scene);
            string placementVersion = "";
            byte[][] gridFiles = null;
            if (stream.streamBlockPlacement)
            {
                // The placement of the build's chunk layout (made for the encode, then undone).
                Texture2D placement = null;
                if (stream.world != null)
                    ChunkAssigner.WithTempAssign(stream.world, false, () =>
                    {
                        if (stream.world.blockData != null) placement = EncodePlacement(stream.world);
                        if (stream.world.gridPartStart == null) return;
                        Texture2D[] regions = stream.world.gridRegionData;
                        gridFiles = new byte[regions.Length][];
                        for (int r = 0; r < regions.Length; r++)
                            if (regions[r] != null) gridFiles[r] = regions[r].EncodeToPNG(); // mostly empty cells: PNG shrinks it ~50x
                    });
                if (placement == null && gridFiles == null)
                    Debug.LogWarning("[OpenWorld] Stream Block Placement is on but the world has no Blocks (Block or Grid Prefabs on its OpenWorld Settings).", stream);
                else if (placement != null)
                {
                    byte[] data = EncodeData(placement);
                    Object.DestroyImmediate(placement);
                    File.WriteAllBytes(Path.Combine(ctx.exportDir, PlacementFile), data);
                    ctx.bytes += data.Length;
                    placementVersion = StreamExporter.Md5(data);
                    ctx.note += ", Block placement " + (data.Length / 1024) + " KB";
                }
            }
            // Grid regions: a URL for every region (a later layout may fill an empty one), a file for the filled ones.
            int gridCount = gridFiles == null ? 0 : gridFiles.Length;
            var gridUrls = new VRCUrl[gridCount];
            var gridBackups = new VRCUrl[gridCount];
            var gridVersions = new string[gridCount];
            var gridJson = new System.Text.StringBuilder();
            long gridBytes = 0;
            for (int r = 0; r < gridCount; r++)
            {
                string file = GridFile(stream.world, r);
                gridUrls[r] = new VRCUrl(ctx.baseUrl + file);
                gridBackups[r] = new VRCUrl(ctx.backupUrl.Length > 0 ? ctx.backupUrl + file : "");
                gridVersions[r] = "";
                if (gridFiles[r] != null)
                {
                    File.WriteAllBytes(Path.Combine(ctx.exportDir, file), gridFiles[r]);
                    gridBytes += gridFiles[r].Length;
                    gridVersions[r] = StreamExporter.Md5(gridFiles[r]);
                }
                gridJson.Append(r == 0 ? "" : ",").Append('"').Append(gridVersions[r]).Append('"');
            }
            if (gridCount > 0)
            {
                ctx.bytes += gridBytes;
                ctx.note += ", grid " + (gridBytes / 1024) + " KB";
            }
            ctx.manifest["placement"] = "\"" + placementVersion + "\"";
            ctx.manifest["grid"] = "[" + gridJson + "]";
            stream.gridUrls = gridUrls;
            stream.gridBackupUrls = gridBackups;
            stream.gridVersions = gridVersions;
            bool hasPlacement = placementVersion.Length > 0;
            stream.placementUrl = new VRCUrl(hasPlacement ? ctx.baseUrl + PlacementFile : "");
            stream.placementBackupUrl = new VRCUrl(hasPlacement && ctx.backupUrl.Length > 0 ? ctx.backupUrl + PlacementFile : "");
            stream.placementVersion = placementVersion;
        }

        public void ApplyFallbacks(Scene scene, Dictionary<Material, Material> map)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Udon.OpenWorld w in root.GetComponentsInChildren<Udon.OpenWorld>(true))
                {
                    bool changed = StreamExporter.Swap(w.blockMaterials, map) | StreamExporter.Swap(w.impostorMaterials, map);
                    if (changed) StreamExporter.Sync(w);
                }
                foreach (Udon.OpenWorldStream s in root.GetComponentsInChildren<Udon.OpenWorldStream>(true))
                {
                    if (s.shipBlockPlacement || s.world == null) continue;
                    if (!string.IsNullOrEmpty(s.placementVersion))
                    {
                        s.world.blockData = null; // Blocks come from blocks.tga only
                        s.world.blockLight = null; // its order is the shipped one; streamed Blocks use chunkLight
                        StreamExporter.Sync(s.world);
                    }
                    if (s.gridVersions != null && s.gridVersions.Length > 0)
                    {
                        s.world.gridRegionData = null; // Grid Blocks come from grid_x_z.png only
                        StreamExporter.Sync(s.world);
                    }
                }
            }
        }

        /// <summary>
        /// Packs the world's baked Block placement into the layout <see cref="Udon.OpenWorld._SetPlacement"/> reads:
        /// RGBA32 texels, header [magic, types, chunks, instances], range table, then 9 texels per instance holding the
        /// 12 matrix values as 24-bit fixed point (translation relative to the world root).
        /// </summary>
        public static Texture2D EncodePlacement(Udon.OpenWorld world)
        {
            int types = world.blockMeshes.Length;
            int chunks = world.chunksX * world.chunksZ;
            int total = world.blockRange[world.blockRange.Length - 1];
            int rangeLen = chunks * types + 1;
            int texels = 4 + rangeLen + total * Udon.OpenWorld.PlacementTexels;
            int height = Mathf.Max(1, (texels + PlacementWidth - 1) / PlacementWidth);
            if (height > StreamExporter.MaxSize) throw new System.InvalidOperationException("Too many Blocks to stream in one 1024 x 2048 image (" + total + ").");
            var px = new Color32[PlacementWidth * height];
            int at = 0;
            foreach (int v in new[] { Udon.OpenWorld.PlacementMagic, types, chunks, total }) px[at++] = IntTexel(v);
            for (int i = 0; i < rangeLen; i++) px[at++] = IntTexel(world.blockRange[i]);

            Color[] src = world.blockData.GetPixels();
            Vector3 o = world.transform.position;
            var bytes = new byte[Udon.OpenWorld.PlacementTexels * 4];
            for (int k = 0; k < total; k++)
            {
                Color a = src[k * 3], b = src[k * 3 + 1], d = src[k * 3 + 2];
                float[] values =
                {
                    a.r, a.g, a.b, b.r, b.g, b.b, d.r, d.g, d.b,
                    a.a - o.x, b.a - o.y, d.a - o.z,
                };
                for (int j = 0; j < 12; j++)
                {
                    float range = j < 9 ? Udon.OpenWorld.PlacementLinearRange : Udon.OpenWorld.PlacementTranslationRange;
                    int q = Mathf.Clamp(Mathf.RoundToInt((values[j] + range) / (2f * range) * 16777215f), 0, 16777215);
                    bytes[j * 3] = (byte)q;
                    bytes[j * 3 + 1] = (byte)(q >> 8);
                    bytes[j * 3 + 2] = (byte)(q >> 16);
                }
                for (int i = 0; i < Udon.OpenWorld.PlacementTexels; i++)
                    px[at++] = new Color32(bytes[i * 4], bytes[i * 4 + 1], bytes[i * 4 + 2], bytes[i * 4 + 3]);
            }
            var tex = new Texture2D(PlacementWidth, height, TextureFormat.RGBA32, false, true);
            tex.SetPixels32(px);
            tex.Apply(false);
            return tex;
        }

        public static string GridFile(Udon.OpenWorld world, int r) => "grid_" + r % world.RegionsX() + "_" + r / world.RegionsX();

        /// <summary>
        /// The placement texture as the file <see cref="Udon.OpenWorldStream._ToPixels"/> reads (blocks.tga): its RGBA32 texels in
        /// GetPixels32 order, zero-padded to whole rows of <see cref="Udon.OpenWorldStream.DataWidth"/>.
        /// </summary>
        public static byte[] EncodeData(Texture2D tex)
        {
            Color32[] px = tex.GetPixels32();
            int row = Udon.OpenWorldStream.DataWidth;
            int rows = Mathf.Max(1, (px.Length + row - 1) / row);
            // ponytail: 4096 rows = safe texture height on Quest; split the file if a region ever needs more.
            if (rows > 4096) throw new System.InvalidOperationException("Layout data too large to stream (" + px.Length + " texels).");
            var bytes = new byte[rows * row * 4];
            for (int i = 0; i < px.Length; i++)
            {
                bytes[i * 4] = px[i].r;
                bytes[i * 4 + 1] = px[i].g;
                bytes[i * 4 + 2] = px[i].b;
                bytes[i * 4 + 3] = px[i].a;
            }
            return bytes;
        }

        private static Color32 IntTexel(int v) => new Color32((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24));

        private static Udon.OpenWorld FindWorld(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                var w = root.GetComponentInChildren<Udon.OpenWorld>(true);
                if (w != null) return w;
            }
            return null;
        }
    }
}
