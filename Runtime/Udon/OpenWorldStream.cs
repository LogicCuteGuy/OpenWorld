using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDK3.Image;
using VRC.SDK3.Rendering;
using VRC.SDK3.StringLoading;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// StreamData (textures, atlas pages, lightmaps; package com.logiccuteguy.streamdata) plus the Block layout of
    /// <see cref="world"/>. With Stream Block Placement, blocks.tga carries the Block layout; when the manifest's hash
    /// differs from the baked one (layout edited and re-exported after upload) or the build shipped no placement, it
    /// downloads and replaces the layout. blocks.tga is raw RGBA32 bytes fetched with the string downloader
    /// (ResultBytes), so it doesn't wait in the image queue. Block types (meshes/materials) are still shipped and must
    /// not change. Grid Blocks work the same per region, but as PNG on the image queue (grid_x_z, nearest region
    /// first, before textures; read back with VRCAsyncGPUReadback): a region is mostly empty cells, which PNG shrinks
    /// ~50x and raw bytes don't.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class OpenWorldStream : StreamData.Udon.StreamData
    {
        [Header("Block Placement")]
        [Tooltip("OpenWorld whose Block layout streams (filled by Export Stream when empty).")]
        public OpenWorld world;
        [Tooltip("Export the Block layout as blocks.tga, so it can change after upload without re-uploading the world (block types must stay the same).")]
        public bool streamBlockPlacement;
        [Tooltip("Ship the Block layout in the world too. Off = smaller world, but Blocks appear only after the download (none when offline).")]
        public bool shipBlockPlacement = true;

        // Baked by Export Stream.
        [HideInInspector] public VRCUrl placementUrl;
        [HideInInspector] public VRCUrl placementBackupUrl;
        // Hash of the exported blocks; equal to the manifest's when the shipped layout is current.
        [HideInInspector] public string placementVersion;
        // Grid Blocks: per region of world, grid_x_z and its exported hash ("" = empty region).
        [HideInInspector] public VRCUrl[] gridUrls;
        [HideInInspector] public VRCUrl[] gridBackupUrls;
        [HideInInspector] public string[] gridVersions;

        /// <summary>Width in texels of the RGBA32 image blocks.tga holds; the file is padded to whole rows.</summary>
        public const int DataWidth = 2048;
        private const int GridEntry = -3; // _pending = GridEntry - region

        private bool _placementLoading; // blocks.tga downloading (string downloader)
        private bool _placementBackup;
        private bool _placementWanted;
        private bool[] _gridWanted;
        private Texture2D _gridTex;
        private TextureInfo _gridInfo;

        protected override void _OnInit()
        {
            _placementLoading = false;
            _gridInfo = new TextureInfo();
            _gridInfo.GenerateMipMaps = false;
            _gridInfo.FilterMode = FilterMode.Point;
            _placementWanted = false;
            _gridWanted = null;
        }

        protected override void _OnManifest(DataDictionary manifest)
        {
            string placement = manifest.TryGetValue("placement", TokenType.String, out DataToken p) ? p.String : "";
            _placementWanted = world != null && IsSet(placementUrl) && placement.Length > 0
                && (placement != placementVersion || world.blockData == null);

            // Grid regions: download the ones whose hash changed (or that the build didn't ship); a region the new
            // layout emptied is cleared without a download.
            int regions = gridUrls == null || world == null ? 0 : gridUrls.Length;
            _gridWanted = new bool[regions];
            if (regions == 0 || !manifest.TryGetValue("grid", TokenType.DataList, out DataToken grid)) return;
            DataList list = grid.DataList;
            for (int r = 0; r < regions && r < list.Count; r++)
            {
                if (!list.TryGetValue(r, TokenType.String, out DataToken h)) continue;
                bool shipped = world.gridRegionData != null && r < world.gridRegionData.Length && world.gridRegionData[r] != null;
                if (h.String.Length == 0)
                {
                    if (shipped || gridVersions[r].Length > 0) world._SetGridRegion(r, null);
                }
                else _gridWanted[r] = h.String != gridVersions[r] || !shipped;
            }
        }

        /// <summary>True while the manifest asks for region <paramref name="r"/>'s grid and it hasn't been applied yet.</summary>
        public bool _GridWanted(int r)
        {
            return (_gridWanted != null && r < _gridWanted.Length && _gridWanted[r]) || _pending == GridEntry - r;
        }

        /// <summary>Nearest region still waiting for its grid download, or -1.</summary>
        public int _PickGrid(Vector3 pos)
        {
            if (_gridWanted == null) return -1;
            int best = -1;
            float bestSq = float.MaxValue;
            for (int r = 0; r < _gridWanted.Length; r++)
            {
                if (!_gridWanted[r]) continue;
                float sq = world.RegionBounds(r).SqrDistance(pos);
                if (sq >= bestSq) continue;
                best = r;
                bestSq = sq;
            }
            return best;
        }

        /// <summary>True while the manifest asked for a new Block layout that hasn't been applied yet.</summary>
        public bool _PlacementWanted()
        {
            return _placementWanted || _placementLoading;
        }

        /// <summary>Starts blocks.tga when it's wanted.</summary>
        protected override void _StepData(Vector3 pos)
        {
            if (!_placementWanted || _placementLoading) return;
            _placementWanted = false;
            _placementLoading = true;
            _placementBackup = false;
            VRCStringDownloader.LoadUrl(placementUrl, (IUdonEventReceiver)this);
        }

        /// <summary>The nearest wanted grid region goes before textures (layout beats texture detail).</summary>
        protected override bool _StepImage(Vector3 pos)
        {
            int g = _PickGrid(pos);
            if (g < 0) return false;
            _gridWanted[g] = false;
            _pending = GridEntry - g;
            _pendingBackup = false;
            _downloader.DownloadImage(gridUrls[g], null, (IUdonEventReceiver)this, _gridInfo);
            return true;
        }

        protected override void _OnStringLoaded(IVRCStringDownload result)
        {
            _ApplyPlacement(result.ResultBytes);
        }

        protected override void _OnStringError(IVRCStringDownload result)
        {
            if (!_placementBackup && IsSet(placementBackupUrl))
            {
                _placementBackup = true;
                VRCStringDownloader.LoadUrl(placementBackupUrl, (IUdonEventReceiver)this);
                return;
            }
            Debug.LogWarning("[OpenWorld] Block placement download failed, keeping the shipped layout: " + result.Url + " (" + result.Error + ")");
            _placementLoading = false;
        }

        /// <summary>Hands a downloaded blocks.tga to <see cref="world"/>. Public for tests.</summary>
        public void _ApplyPlacement(byte[] bytes)
        {
            _placementLoading = false;
            Color32[] px = _ToPixels(bytes);
            if (px == null)
            {
                Debug.LogWarning("[OpenWorld] Streamed blocks.tga isn't whole " + DataWidth + "-texel RGBA32 rows; keeping the current layout.");
                return;
            }
            world._SetPlacement(px);
        }

        /// <summary>
        /// Turns blocks.tga (raw RGBA32 rows of <see cref="DataWidth"/> texels) into texels natively, via a temporary
        /// texture: a per-byte loop in Udon would be slow. Null when the size is wrong.
        /// </summary>
        public Color32[] _ToPixels(byte[] bytes)
        {
            int row = DataWidth * 4;
            if (bytes == null || bytes.Length == 0 || bytes.Length % row != 0) return null;
            var tex = new Texture2D(DataWidth, bytes.Length / row, TextureFormat.RGBA32, false);
            tex.LoadRawTextureData(bytes);
            Color32[] px = tex.GetPixels32();
            Destroy(tex);
            return px;
        }

        protected override void _OnImage(int pending, IVRCImageDownload result)
        {
            // Read back on the GPU: works whether or not downloaded textures are CPU-readable.
            _gridTex = result.Result;
            VRCAsyncGPUReadback.Request(_gridTex, 0, TextureFormat.RGBA32, (IUdonEventReceiver)this);
        }

        protected override void _OnImageError(int pending, IVRCImageDownload result)
        {
            int r = GridEntry - pending;
            if (!_pendingBackup && gridBackupUrls != null && r < gridBackupUrls.Length && IsSet(gridBackupUrls[r]))
            {
                _pendingBackup = true;
                _downloader.DownloadImage(gridBackupUrls[r], null, (IUdonEventReceiver)this, _gridInfo);
                return;
            }
            Debug.LogWarning("[OpenWorld] Grid region download failed, keeping the shipped layout: " + result.Url + " (" + result.Error + ")");
            _pending = -1;
        }

        public override void OnAsyncGpuReadbackComplete(VRCAsyncGPUReadbackRequest request)
        {
            int e = _pending;
            if (e > GridEntry) return;
            _pending = -1;
            if (request.hasError)
                Debug.LogWarning("[OpenWorld] Grid region readback failed, keeping the shipped layout.");
            else
            {
                var px = new Color32[request.width * request.height];
                if (request.TryGetData(px, 0)) world._SetGridRegion(GridEntry - e, px);
            }
            if (_gridTex != null) Destroy(_gridTex);
            _gridTex = null;
        }
    }
}
