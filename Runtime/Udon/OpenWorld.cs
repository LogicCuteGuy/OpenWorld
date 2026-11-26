using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Root of an OpenWorld. The grid lies on the XZ plane with its (0, 0) corner at this transform's position;
    /// rotation and scale are ignored. Chunk index = z * chunksX + x.
    /// Fields under "Baked" are written by the editor (Assign To Chunks); do not edit by hand. Bake inputs (Block Prefabs,
    /// impostor sizes, Bake On Build) live in the editor-only OpenWorldSettings next to this component.
    ///
    /// Streaming: chunks are switched by ring = Chebyshev distance in chunks from the player's chunk.
    /// Near (ring &lt;= nearRings): active with colliders. Mid (ring &lt;= midRings): active, colliders off. Beyond: inactive.
    /// Changes are queued (chunks leaving first, then entering nearest-first) and applied at most N per frame, so
    /// crossing a chunk border never spikes.
    ///
    /// Blocks: instances of the Block Prefabs (OpenWorldSettings, editor only) are baked into blockData (3 texels per instance = the columns of its
    /// localToWorld matrix, translation in alpha), sorted by chunk then type (mesh + submesh + material). A chunk's
    /// matrices are decoded the first time it streams in; every frame each type is drawn with
    /// VRCGraphics.DrawMeshInstanced from the active chunks, so Blocks need no GameObject at runtime.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class OpenWorld : UdonSharpBehaviour
    {
        public const byte StateOff = 0;
        public const byte StateMid = 1;
        public const byte StateNear = 2;

        [Header("Grid")]
        [Tooltip("Chunk edge length in metres.")]
        public float chunkSize = 32f;
        public int chunksX = 32;
        public int chunksZ = 32;

        [Header("Streaming")]
        [Tooltip("Optional. Streams around this transform instead of the local player (testing, cameras).")]
        public Transform target;
        [Tooltip("Rings with colliders, PC / Quest. 1 = the player's chunk and its 8 neighbours.")]
        public int nearRingsDesktop = 1;
        public int nearRingsMobile = 1;
        [Tooltip("Outermost ring kept active, PC / Quest. Must be >= the near rings.")]
        public int midRingsDesktop = 3;
        public int midRingsMobile = 2;
        [Tooltip("Chunk changes applied per frame, PC / Quest.")]
        public int changesPerFrameDesktop = 2;
        public int changesPerFrameMobile = 1;
        [Tooltip("Seconds between checks of which chunk the player is in.")]
        public float checkInterval = 0.25f;
        [Tooltip("Grid Block decode work per frame, PC / Quest: cells scanned, plus 16 per Grid Block made. One grid layer of a chunk is 4096 cells.")]
        public int gridDecodePerFrameDesktop = 8192;
        public int gridDecodePerFrameMobile = 2048;

        [Header("Blocks")]
        [Tooltip("Optional. Culls Blocks for this camera instead of the player's screen camera (testing, custom cameras).")]
        public Camera cullCamera;
        [Tooltip("Degrees added to the camera's field of view for Block culling, so turning quickly never shows a missing chunk.")]
        public float cullFovPadding = 20f;
        [Tooltip("Frames between Block culling updates.")]
        public int cullInterval = 3;
        [Tooltip("Directional light that casts the shadows (filled from the scene's sun by Assign To Chunks). Off-screen Blocks only cast shadows when their shadow, swept along this light, reaches the view. Empty = every off-screen chunk within the shadow distance casts.")]
        public Light shadowLight;

        [Header("Block Entities")]
        [Tooltip("Chunks per side of a region. Each region with Block Entities gets one synced state manager (Assign To Chunks).")]
        public int regionChunks = 8;
        [Tooltip("Parent of the region state managers (Assign To Chunks). Not treated as chunk content.")]
        public Transform regionRoot;

        [Header("Editing")]
        [Tooltip("Players may place, move and remove Blocks at runtime (synced, late joiners included). Assign To Chunks then gives every region an edit manager.")]
        public bool editable;
        [Tooltip("Blocks players can add per region (slots in its synced arrays; every edit re-sends the region's arrays).")]
        public int maxAddsPerRegion = 64;
        [Tooltip("Grid cells players can change per region (each Grid Block placed or removed takes one; changing a cell again reuses it).")]
        public int maxGridEditsPerRegion = 256;
        [HideInInspector] public ChunkRegionEdits[] regionEdits;

        [Header("Entities")]
        [Tooltip("Entities whose chunk state is checked per frame (round robin).")]
        public int entityChecksPerFrame = 8;
        [Tooltip("Baked by Assign To Chunks: every Chunk Entity in the scene.")]
        public ChunkEntity[] entities;

        [Header("Baked")]
        [Tooltip("One entry per chunk (index = z * chunksX + x). Empty where the chunk has no content.")]
        public Transform[] chunkRoots;
        // Block types (one per mesh + submesh + material) and placement; see the class summary.
        [HideInInspector] public Mesh[] blockMeshes;
        [HideInInspector] public int[] blockSubmeshes;
        [HideInInspector] public Material[] blockMaterials;
        // LODGroup band per type as world size / screen height (BlockBaker.LodBand): a type is drawn in chunks whose
        // distance is in [near, far) x LOD bias / (2 tan(fov / 2)). far 0 = never culled. Null = always drawn.
        [HideInInspector] public float[] blockLodNear;
        [HideInInspector] public float[] blockLodFar;
        [HideInInspector] public int[] blockTypeTotal;
        // Instances of chunk c, type t are blockRange[c * types + t] .. blockRange[c * types + t + 1].
        [HideInInspector] public int[] blockRange;
        [HideInInspector] public Texture2D blockData;
        // Light probe per baked Block (BlockBaker), same order as blockData: LightTexels texels each = unity_SHAr, Ag,
        // Ab, Br, Bg, Bb, SHC, ProbesOcclusion. Instanced draws otherwise share one probe at the centre of the whole
        // batch, which moves as chunks are culled, so the lighting jumps when the camera turns. Null = Unity's probes.
        [HideInInspector] public Texture2D blockLight;
        // Per chunk the same LightTexels vectors (mean of its Blocks), for Blocks without their own (grid, added, streamed).
        [HideInInspector] public Vector4[] chunkLight;
        // Renderers of block source objects; switched off at Start (null in builds where the object was stripped).
        [HideInInspector] public Renderer[] blockSourceRenderers;
        // Grid Blocks (GridBaker): grid prefab p draws parts gridPartStart[p] .. gridPartStart[p + 1], each a Block
        // type gridPartType[i] with a local matrix relative to the cell anchor (columns gridPartMatrix[i * 3 .. + 2],
        // translation in w). gridPrefabRadius[p] bounds the prefab around its anchor (chunk culling bounds).
        [HideInInspector] public int[] gridPartStart;
        [HideInInspector] public int[] gridPartType;
        [HideInInspector] public Vector4[] gridPartMatrix;
        [HideInInspector] public float[] gridPrefabRadius;
        // Per grid prefab: the layers it may go on (first layer in bits 0-2, a mask of the others from bit 3; tried
        // first, then the others upward) and its footprint (w | d << 4 cells, see GridFootprint).
        [HideInInspector] public int[] gridPrefabLayers;
        [HideInInspector] public int[] gridPrefabFootprint;
        // Per grid layer: base Y above this transform (Snap Y layers) and the height step; bits of the layers that
        // snap to the floor.
        [HideInInspector] public float[] gridLayerBase;
        [HideInInspector] public float[] gridLayerStep;
        [HideInInspector] public int gridFloorLayers;
        // Shipped grid data per region (null = empty), layout in _SetGridRegion; a download replaces it.
        [HideInInspector] public Texture2D[] gridRegionData;
        [Tooltip("Parent of the impostor page objects (Bake Impostors). Not treated as chunk content.")]
        public Transform impostorRoot;
        [Tooltip("Impostor page materials; Start sets their hide ring to this platform's mid rings.")]
        public Material[] impostorMaterials;
        // Colliders of chunk i are chunkColliders[colliderStart[i] .. colliderStart[i + 1]).
        [HideInInspector] public Collider[] chunkColliders;
        [HideInInspector] public int[] colliderStart;
        // World-space renderer bounds per chunk (all content, Blocks included), for Block culling.
        [HideInInspector] public Vector3[] chunkBoundsCenter;
        [HideInInspector] public Vector3[] chunkBoundsExtents;
        // Objects shown over more rings (OpenWorld Object, e.g. walls): far root k holds the ones of chunk farChunk[k]
        // with farRings[k] rings beyond the mid rings. Active while within them; colliders stay on.
        [HideInInspector] public Transform[] farRoots;
        [HideInInspector] public int[] farChunk;
        [HideInInspector] public int[] farRings;
        // Heavy chunks' content in inactive parts, switched on one by one after the chunk so it never costs one frame:
        // chunk i's are chunkParts[partStart[i] .. partStart[i + 1]). Null when no chunk is heavy.
        [HideInInspector] public GameObject[] chunkParts;
        [HideInInspector] public int[] partStart;

        [System.NonSerialized] public byte[] state;
        private bool[] _queued;
        private int[] _queue;
        private int _head;
        private int _count;
        private bool[] _partQueued;
        private int[] _partQueue;
        private int _partHead;
        private int _partCount;
        // Chunks whose colliders still need syncing (_SyncColliders); _colChunk is the one in progress, or -1.
        private const int CollidersPerFrame = 64;
        private bool[] _colQueued;
        private int[] _colQueue;
        private int _colHead;
        private int _colCount;
        private int _colChunk = -1;
        private int _colNext;
        private int _centerX = int.MinValue;
        private int _centerZ;
        private int _nearRings;
        private int _midRings;
        private int _perFrame;
        private float _nextCheck;
        private int _entityNext;

        // Runtime edits (see ChunkRegionEdits). Removed baked Blocks get a zero matrix (drawn as nothing).
        // Added Blocks live in slots (region * maxAddsPerRegion + i); _addList holds the used ones.
        public const int NoBlock = int.MinValue;
        private bool[] _removed;
        private int[] _addType;
        private int[] _addChunk;
        private Matrix4x4[] _addMatrix;
        private int[] _addList;
        private int[] _addListPos;
        private int _addUsed;
        private int[] _addCount;
        private int[] _addCap;

        // Active (non-off) chunks, kept as a list so block rebuilds touch only them.
        private int[] _active;
        private int[] _activePos;
        private int _activeCount;

        private int _types;
        private Color[] _blockPixels;
        // Streamed placement (see _SetPlacement); used instead of _blockPixels when set.
        private Color32[] _packed;
        private int _packedBase;
        private int[] _bytes;
        private Matrix4x4[] _blockMatrices;
        private bool[] _decoded;
        private Matrix4x4[] _scratch;
        private bool _blocksDirty;
        // Per-Block light probes (blockLight / chunkLight): [vector][block], [vector][draw slot], [vector][batch].
        public const int LightTexels = 8;
        private bool _hasLight;
        private Color[] _lightPixels;
        private Vector4[][] _blockL;
        private Vector4[][] _drawL;
        private Vector4[][] _scratchL;
        private MaterialPropertyBlock _lightProps;
        private string[] _lightNames;
        // Grid Blocks: region pixels (loaded on first use), per decoded chunk its matrices sorted by type
        // (_gridStart[c][t] .. [t + 1]), per type the count over decoded chunks (room in the draw buffer).
        private bool _hasGrid;
        private Color32[][] _gridPx;
        private bool[] _gridLoaded;
        private Matrix4x4[][] _gridM;
        private int[][] _gridStart;
        private int[] _gridCount;
        // Per decoded chunk and matrix: the cell it was made from (layer * 4096 + cell), for picking.
        private int[][] _gridMKey;
        private int[] _gridCells;
        private int[] _gridCellPrefab;
        private int[] _layerAt;
        private int[] _floorAt;
        // Runtime edits (_SetGridCell): per chunk, per cell (layer * 4096 + cell) GridOverride | packed cell (just
        // GridOverride = emptied), 0 = the region data's cell; and per chunk the layers with any edit.
        private int[][] _gridOver;
        private int[] _gridOverMask;
        private int _gridFootMax;
        // Region data header of one chunk (LoadGridHeader), cached for random cell reads.
        private int _gcChunk = -1;
        private Color32[] _gcPx;
        private int _gcMask;
        private int _gcFloorBits;
        private int _gcPal;
        private int _gcPalLen;
        private int[] _gcLayerAt;
        private int[] _gcFloorAt;
        // Footprint rect of the last Foot call: min x, min z, size x, size z in cells from the anchor.
        private int _fx;
        private int _fz;
        private int _fw;
        private int _fd;
        // Value _GridResolve found for its cell.
        [System.NonSerialized] public int gridResolved;
        // Grid decode, sliced over frames (_DecodeGrid): chunks waiting, and the one chunk in progress (_gj*, -1 =
        // none). A chunk keeps drawing its earlier decode until the new one is done.
        private int _gridBudget = int.MaxValue;
        private int[] _gridQueue;
        private int _gridHead;
        private int _gridQueueCount;
        private bool[] _gridQueued;
        private bool[] _gridDone;
        private int _gjChunk = -1;
        private bool _gjBuild;
        private Color32[] _gjPx;
        private int _gjMask;
        private int _gjFloorBits;
        private int _gjPal;
        private int _gjPalLen;
        private int _gjLayer;
        private int _gjCell;
        private int _gjN;
        private int[] _gjOver;
        private int _gjOverMask;
        private int[] _gjStart;
        private int[] _gjCursor;
        private Matrix4x4[] _gjM;
        private int[] _gjKey;
        private Bounds _gjBounds;
        // Per type t, blockDrawBuffer from blockTypeBase[t] holds blockCast[t] matrices drawn with shadows, then
        // blockNoShadow[t] drawn without casting, then blockShadowOnly[t] that only cast shadows.
        [System.NonSerialized] public Matrix4x4[] blockDrawBuffer;
        [System.NonSerialized] public int[] blockTypeBase;
        [System.NonSerialized] public int[] blockCast;
        [System.NonSerialized] public int[] blockNoShadow;
        [System.NonSerialized] public int[] blockShadowOnly;
        [System.NonSerialized] public int[] blockVisible; // cast + noShadow

        // Block culling class per chunk. Default (0) = drawn with shadows, which is also the result without a camera.
        public const byte CullCast = 0;
        public const byte CullNoShadow = 1;
        public const byte CullShadowOnly = 2;
        public const byte CullSkip = 3;
        [System.NonSerialized] public byte[] cullClass;
        private Bounds[] _chunkBounds;
        private Plane[] _planes;
        private int _cullFrame;

        // Block LODs: per type the distance band in metres, per chunk its distance to the camera (0 until culled).
        // Blocks are regathered when the camera has moved LodMoveSq since the last time.
        private const float LodMoveSq = 4f;
        private float[] _lodMin;
        private float[] _lodMax;
        private float[] _chunkDist;
        private bool _hasLod;
        private Vector3 _lodPos;

        private void Start()
        {
#if UNITY_ANDROID || UNITY_IOS
            _Init(nearRingsMobile, midRingsMobile, changesPerFrameMobile);
            _gridBudget = Mathf.Max(1, gridDecodePerFrameMobile);
#else
            _Init(nearRingsDesktop, midRingsDesktop, changesPerFrameDesktop);
            _gridBudget = Mathf.Max(1, gridDecodePerFrameDesktop);
#endif
            // Impostors hide themselves inside the streamed rings (shader-side, same ring rule as here).
            if (impostorMaterials != null)
                for (int m = 0; m < impostorMaterials.Length; m++)
                    if (impostorMaterials[m] != null) impostorMaterials[m].SetFloat("_MidRings", _midRings);
            // Fill the near rings at once so the player never stands on a missing chunk; the rest streams in.
            _Refresh(TargetPosition());
            _ProcessAll(StateNear);
            _ProcessParts(int.MaxValue);
            _SyncColliders(int.MaxValue);
            _DecodeGrid(int.MaxValue);
            if (entities != null) _CullEntities(entities.Length);
        }

        private void Update()
        {
            if (Time.time >= _nextCheck)
            {
                _nextCheck = Time.time + checkInterval;
                _Refresh(TargetPosition());
            }
            _Process(_perFrame);
            _ProcessParts(_perFrame);
            _SyncColliders(CollidersPerFrame);
            _CullEntities(entityChecksPerFrame);
            if (_types == 0) return;
            _DecodeGrid(_gridBudget);
            if (++_cullFrame >= cullInterval)
            {
                _cullFrame = 0;
                _UpdateCulling();
            }
            if (_blocksDirty) _RebuildBlocks();
            for (int t = 0; t < _types; t++)
            {
                int start = blockTypeBase[t];
                DrawRun(t, start, blockCast[t], UnityEngine.Rendering.ShadowCastingMode.On);
                DrawRun(t, start + blockCast[t], blockNoShadow[t], UnityEngine.Rendering.ShadowCastingMode.Off);
                DrawRun(t, start + blockCast[t] + blockNoShadow[t], blockShadowOnly[t], UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly);
            }
        }

        private void DrawRun(int t, int start, int n, UnityEngine.Rendering.ShadowCastingMode shadows)
        {
            for (int off = 0; off < n; off += 1023)
            {
                int k = Mathf.Min(1023, n - off);
                System.Array.Copy(blockDrawBuffer, start + off, _scratch, 0, k);
                if (!_hasLight || shadows == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
                {
                    VRCGraphics.DrawMeshInstanced(blockMeshes[t], blockSubmeshes[t], blockMaterials[t], _scratch, k, null, shadows);
                    continue;
                }
                for (int v = 0; v < LightTexels; v++)
                {
                    System.Array.Copy(_drawL[v], start + off, _scratchL[v], 0, k);
                    _lightProps.SetVectorArray(_lightNames[v], _scratchL[v]);
                }
                VRCGraphics.DrawMeshInstanced(blockMeshes[t], blockSubmeshes[t], blockMaterials[t], _scratch, k, _lightProps,
                    shadows, true, 0, null, UnityEngine.Rendering.LightProbeUsage.CustomProvided);
            }
        }

        /// <summary>
        /// Classes each active chunk for Block drawing: in view and within the shadow distance = drawn with shadows;
        /// in view beyond it = drawn without casting; out of view within it = shadows only (it may shade the view);
        /// otherwise skipped. Uses <see cref="cullCamera"/> or the player's screen camera; without either nothing is
        /// culled. Marks the Blocks dirty only when a class changed.
        /// </summary>
        public void _UpdateCulling()
        {
            Vector3 pos;
            Quaternion rot;
            float fov;
            float aspect;
            if (cullCamera != null)
            {
                pos = cullCamera.transform.position;
                rot = cullCamera.transform.rotation;
                fov = cullCamera.fieldOfView;
                aspect = cullCamera.aspect;
            }
            else
            {
                VRC.SDK3.Rendering.VRCCameraSettings screen = VRC.SDK3.Rendering.VRCCameraSettings.ScreenCamera;
                if (screen == null) return;
                pos = screen.Position;
                rot = screen.Rotation;
                fov = screen.FieldOfView;
                aspect = screen.Aspect;
            }
            Matrix4x4 view = Matrix4x4.TRS(pos, rot, new Vector3(1f, 1f, -1f)).inverse;
            Matrix4x4 proj = Matrix4x4.Perspective(Mathf.Min(fov + cullFovPadding, 170f), aspect, 0.05f, 5000f);
            GeometryUtility.CalculateFrustumPlanes(proj * view, _planes);
            float shadow = VRC.SDK3.Rendering.VRCQualitySettings.ShadowDistance;
            float shadowSq = shadow * shadow;
            LodDistances(fov);
            bool changed = false;
            if (_hasLod && (pos - _lodPos).sqrMagnitude > LodMoveSq)
            {
                _lodPos = pos;
                changed = true;
            }
            bool useLight = shadowLight != null && shadowLight.enabled && shadowLight.shadows != LightShadows.None;
            Vector3 lightDir = useLight ? shadowLight.transform.forward : Vector3.down;
            // A shadow from height h reaches the ground h / -lightDir.y away along the light (capped for low suns).
            float reach = 1f / Mathf.Max(-lightDir.y, 0.15f);

            for (int a = 0; a < _activeCount; a++)
            {
                int c = _active[a];
                Bounds b = _chunkBounds[c];
                float distSq = b.SqrDistance(pos);
                _chunkDist[c] = Mathf.Sqrt(distSq);
                bool near = distSq <= shadowSq;
                byte cls;
                if (GeometryUtility.TestPlanesAABB(_planes, b)) cls = near ? CullCast : CullNoShadow;
                else if (!near) cls = CullSkip;
                else if (!useLight) cls = CullShadowOnly;
                else
                {
                    Vector3 off = lightDir * (b.size.y * reach);
                    Vector3 min = Vector3.Min(b.min, b.min + off);
                    Vector3 max = Vector3.Max(b.max, b.max + off);
                    cls = GeometryUtility.TestPlanesAABB(_planes, new Bounds((min + max) * 0.5f, max - min))
                        ? CullShadowOnly : CullSkip;
                }
                if (cls == cullClass[c]) continue;
                cullClass[c] = cls;
                changed = true;
            }
            if (changed) _blocksDirty = true;
        }

        /// <summary>Turns the baked LOD bands into metres for this field of view and the LOD bias.</summary>
        private void LodDistances(float fov)
        {
            float k = VRC.SDK3.Rendering.VRCQualitySettings.LODBias / (2f * Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad));
            bool baked = blockLodNear != null && blockLodNear.Length == _lodMin.Length;
            for (int t = 0; t < _lodMin.Length; t++)
            {
                float far = baked ? blockLodFar[t] : 0f;
                _lodMin[t] = baked ? blockLodNear[t] * k : 0f;
                _lodMax[t] = far > 0f ? far * k : float.MaxValue;
                if (_lodMin[t] > 0f || far > 0f) _hasLod = true;
            }
        }

        /// <summary>Gathers the block matrices of each type from the active chunks, grouped by culling class.</summary>
        public void _RebuildBlocks()
        {
            _blocksDirty = false;
            for (int t = 0; t < _types; t++)
            {
                int dst = blockTypeBase[t];
                blockCast[t] = Gather(t, CullCast, dst);
                blockNoShadow[t] = Gather(t, CullNoShadow, dst + blockCast[t]);
                blockShadowOnly[t] = Gather(t, CullShadowOnly, dst + blockCast[t] + blockNoShadow[t]);
                blockVisible[t] = blockCast[t] + blockNoShadow[t];
            }
        }

        private int Gather(int t, byte cls, int dst)
        {
            int n = 0;
            for (int a = 0; a < _activeCount; a++)
            {
                int c = _active[a];
                if (cullClass[c] != cls) continue;
                float d = _chunkDist[c];
                if (d < _lodMin[t] || d >= _lodMax[t]) continue;
                int r = c * _types + t;
                int len = blockRange[r + 1] - blockRange[r];
                if (len > 0)
                {
                    System.Array.Copy(_blockMatrices, blockRange[r], blockDrawBuffer, dst + n, len);
                    if (_hasLight)
                    {
                        if (_blockL != null)
                            for (int v = 0; v < LightTexels; v++)
                                System.Array.Copy(_blockL[v], blockRange[r], _drawL[v], dst + n, len);
                        else FillLight(c, dst + n, len);
                    }
                    n += len;
                }
                int[] gs = _hasGrid ? _gridStart[c] : null;
                if (gs == null) continue;
                len = gs[t + 1] - gs[t];
                if (len == 0) continue;
                System.Array.Copy(_gridM[c], gs[t], blockDrawBuffer, dst + n, len);
                if (_hasLight) FillLight(c, dst + n, len);
                n += len;
            }
            for (int u = 0; u < _addUsed; u++)
            {
                int s = _addList[u];
                if (_addType[s] != t) continue;
                int c = _addChunk[s];
                // Added Blocks may stand in empty chunks, which never stream: those use the ring alone.
                byte cc = state[c] != StateOff ? cullClass[c]
                    : (_centerX != int.MinValue && Wanted(c) != StateOff ? CullCast : CullSkip);
                if (cc != cls) continue;
                blockDrawBuffer[dst + n] = _addMatrix[s];
                if (_hasLight) FillLight(c, dst + n, 1);
                n++;
            }
            return n;
        }

        /// <summary>Gives draw slots dst .. dst + len - 1 the light probe of chunk <paramref name="c"/>.</summary>
        private void FillLight(int c, int dst, int len)
        {
            for (int v = 0; v < LightTexels; v++)
            {
                Vector4 x = chunkLight[c * LightTexels + v];
                Vector4[] d = _drawL[v];
                for (int i = dst; i < dst + len; i++) d[i] = x;
            }
        }

        /// <summary>Sets ring sizes and turns every chunk off. Called by Start; public for tests.</summary>
        public void _Init(int nearRings, int midRings, int perFrame)
        {
            _nearRings = nearRings;
            _midRings = Mathf.Max(midRings, nearRings);
            _perFrame = Mathf.Max(1, perFrame);
            int n = chunksX * chunksZ;
            state = new byte[n];
            _queued = new bool[n];
            _queue = new int[n];
            _head = 0;
            _count = 0;
            _centerX = int.MinValue;
            _active = new int[n];
            _activePos = new int[n];
            _activeCount = 0;
            _colQueued = new bool[n];
            _colQueue = new int[n];
            _colHead = 0;
            _colCount = 0;
            _colChunk = -1;
            int parts = chunkParts == null ? 0 : chunkParts.Length;
            _partQueued = new bool[parts];
            _partQueue = new int[Mathf.Max(1, parts)];
            _partHead = 0;
            _partCount = 0;
            for (int i = 0; i < n; i++)
                if (chunkRoots[i] != null) chunkRoots[i].gameObject.SetActive(false);
            // After the roots: parts of inactive roots switch off for free.
            for (int p = 0; p < parts; p++)
                if (chunkParts[p] != null) chunkParts[p].SetActive(false);
            if (farRoots != null)
                for (int k = 0; k < farRoots.Length; k++)
                    if (farRoots[k] != null) farRoots[k].gameObject.SetActive(false);
            InitBlocks(n);
        }

        private void InitBlocks(int chunkCount)
        {
            _types = 0;
            _hasGrid = false;
            if (blockSourceRenderers != null)
                for (int i = 0; i < blockSourceRenderers.Length; i++)
                    if (blockSourceRenderers[i] != null) blockSourceRenderers[i].enabled = false;
            int types = blockMeshes == null ? 0 : blockMeshes.Length;
            if (types == 0) return;
            _decoded = new bool[chunkCount];
            _scratch = new Matrix4x4[1023];
            _hasLight = chunkLight != null && chunkLight.Length == chunkCount * LightTexels;
            if (_hasLight)
            {
                _lightNames = new string[]
                {
                    "unity_SHAr", "unity_SHAg", "unity_SHAb", "unity_SHBr", "unity_SHBg", "unity_SHBb", "unity_SHC",
                    "unity_ProbesOcclusion"
                };
                _lightProps = new MaterialPropertyBlock();
                _scratchL = new Vector4[LightTexels][];
                _drawL = new Vector4[LightTexels][];
                for (int v = 0; v < LightTexels; v++) _scratchL[v] = new Vector4[1023];
            }
            blockTypeBase = new int[types];
            blockVisible = new int[types];
            blockCast = new int[types];
            blockNoShadow = new int[types];
            blockShadowOnly = new int[types];
            cullClass = new byte[chunkCount];
            _chunkDist = new float[chunkCount];
            _lodMin = new float[types];
            _lodMax = new float[types];
            _hasLod = false;
            _lodPos = new Vector3(float.MaxValue, 0f, 0f);
            LodDistances(60f);
            _planes = new Plane[6];
            _chunkBounds = new Bounds[chunkCount];
            bool hasBounds = chunkBoundsCenter != null && chunkBoundsCenter.Length == chunkCount;
            for (int c = 0; c < chunkCount; c++)
                _chunkBounds[c] = hasBounds
                    ? new Bounds(chunkBoundsCenter[c], chunkBoundsExtents[c] * 2f)
                    : new Bounds(ChunkCenter(c), new Vector3(chunkSize, 1000f, chunkSize));
            _addCount = new int[types];
            _addCap = new int[types];
            if (editable)
            {
                int slots = RegionsX() * RegionsZ() * Mathf.Max(0, maxAddsPerRegion);
                _addType = new int[slots];
                for (int i = 0; i < slots; i++) _addType[i] = -1;
                _addChunk = new int[slots];
                _addMatrix = new Matrix4x4[slots];
                _addList = new int[slots];
                _addListPos = new int[slots];
                _addUsed = 0;
            }
            _hasGrid = gridPartStart != null && gridPartStart.Length > 1;
            if (_hasGrid)
            {
                int regions = RegionsX() * RegionsZ();
                _gridPx = new Color32[regions][];
                _gridLoaded = new bool[regions];
                _gridM = new Matrix4x4[chunkCount][];
                _gridStart = new int[chunkCount][];
                _gridMKey = new int[chunkCount][];
                _gridOver = new int[chunkCount][];
                _gridOverMask = new int[chunkCount];
                _gcChunk = -1;
                _gcLayerAt = new int[GridLayerCount];
                _gcFloorAt = new int[GridLayerCount];
                _gridFootMax = 1;
                if (gridPrefabFootprint != null)
                    for (int p = 0; p < gridPrefabFootprint.Length; p++)
                        _gridFootMax = Mathf.Max(_gridFootMax, Mathf.Max(gridPrefabFootprint[p] & 15, gridPrefabFootprint[p] >> 4 & 15));
                _gridCount = new int[types];
                _gridCells = new int[GridLayerCount * GridCells * GridCells];
                _gridCellPrefab = new int[_gridCells.Length];
                _layerAt = new int[GridLayerCount];
                _floorAt = new int[GridLayerCount];
                _gridQueue = new int[chunkCount];
                _gridHead = 0;
                _gridQueueCount = 0;
                _gridQueued = new bool[chunkCount];
                _gridDone = new bool[chunkCount];
                _gjChunk = -1;
            }
            // Without shipped placement (Stream: Ship Block Placement off) Blocks wait for _SetPlacement.
            if (blockData == null && blockRange[blockRange.Length - 1] > 0) return;
            _blockPixels = blockData != null ? blockData.GetPixels() : null;
            _packed = null;
            StartPlacement();
        }

        /// <summary>Allocates the matrix buffers for blockRange / blockTypeTotal and decodes the active chunks.</summary>
        private void StartPlacement()
        {
            _types = blockMeshes.Length;
            int total = blockRange[blockRange.Length - 1];
            _blockMatrices = new Matrix4x4[total];
            _removed = new bool[total];
            // Own probes only for the shipped placement it was baked with; streamed Blocks use their chunk's.
            _blockL = null;
            _lightPixels = null;
            if (_hasLight && _packed == null && blockLight != null
                && blockLight.width * blockLight.height >= total * LightTexels)
            {
                _lightPixels = blockLight.GetPixels();
                _blockL = new Vector4[LightTexels][];
                for (int v = 0; v < LightTexels; v++) _blockL[v] = new Vector4[total];
            }
            AllocDraw();
            for (int c = 0; c < _decoded.Length; c++) _decoded[c] = false;
            for (int a = 0; a < _activeCount; a++) DecodeChunk(_active[a]);
            // A new layout: the regions hide their removed Blocks again (indices refer to the layout).
            if (regionEdits != null)
                for (int r = 0; r < regionEdits.Length; r++)
                    if (regionEdits[r] != null) regionEdits[r]._Reapply();
            _blocksDirty = true;
        }

        /// <summary>Per type: room for its baked Blocks plus its added ones (grown on demand).</summary>
        private void AllocDraw()
        {
            int sum = 0;
            for (int t = 0; t < _types; t++)
            {
                while (_addCap[t] < Extra(t)) _addCap[t] = Mathf.Max(16, _addCap[t] * 2);
                blockTypeBase[t] = sum;
                sum += blockTypeTotal[t] + _addCap[t];
            }
            blockDrawBuffer = new Matrix4x4[sum];
            if (_hasLight)
                for (int v = 0; v < LightTexels; v++) _drawL[v] = new Vector4[sum];
            _blocksDirty = true;
        }

        /// <summary>Draw buffer room type <paramref name="t"/> needs beyond its baked Blocks: added + decoded grid Blocks.</summary>
        private int Extra(int t)
        {
            return _addCount[t] + (_hasGrid ? _gridCount[t] : 0);
        }

        public const int PlacementMagic = 0x31505743; // "CWP1"
        public const int PlacementTexels = 9;          // 12 values x 24 bit per instance
        public const float PlacementLinearRange = 64f;
        public const float PlacementTranslationRange = 8192f;

        /// <summary>
        /// Replaces the Block placement with a streamed one (layout written by BlockBaker.EncodePlacement, raw RGBA32
        /// texels): header [magic, types, chunks, instances], the range table (chunks x types + 1 ints), then per
        /// instance 9 texels = 12 x 24-bit fixed-point values (3x3 part in +-64, translation relative to this
        /// transform in +-8192 m). Block types (meshes/materials) must match the shipped ones. Returns false and keeps
        /// the current placement when the data doesn't fit this world.
        /// </summary>
        public bool _SetPlacement(Color32[] px)
        {
            int types = blockMeshes == null ? 0 : blockMeshes.Length;
            int chunks = chunksX * chunksZ;
            if (px == null || px.Length < 4 || types == 0 || _decoded == null || ReadInt(px, 0) != PlacementMagic
                || ReadInt(px, 1) != types || ReadInt(px, 2) != chunks)
            {
                Debug.LogWarning("[OpenWorld] Streamed placement doesn't match this world's grid or block types; keeping the current one.");
                return false;
            }
            int total = ReadInt(px, 3);
            int rangeLen = chunks * types + 1;
            if (px.Length < 4 + rangeLen + total * PlacementTexels) return false;
            int[] range = new int[rangeLen];
            for (int i = 0; i < rangeLen; i++) range[i] = ReadInt(px, 4 + i);
            int[] typeTotal = new int[types];
            for (int c = 0; c < chunks; c++)
                for (int t = 0; t < types; t++)
                    typeTotal[t] += range[c * types + t + 1] - range[c * types + t];
            blockRange = range;
            blockTypeTotal = typeTotal;
            _packed = px;
            _packedBase = 4 + rangeLen;
            _blockPixels = null;
            if (_bytes == null) _bytes = new int[PlacementTexels * 4];
            StartPlacement();
            return true;
        }

        private static int ReadInt(Color32[] px, int i)
        {
            Color32 c = px[i];
            return c.r | (c.g << 8) | (c.b << 16) | (c.a << 24);
        }

        private float Fixed(int j, float range)
        {
            int q = _bytes[j * 3] | (_bytes[j * 3 + 1] << 8) | (_bytes[j * 3 + 2] << 16);
            return q / 16777215f * (2f * range) - range;
        }

        private void DecodeChunk(int c)
        {
            if (_types == 0) return;
            if (!_decoded[c])
            {
                _decoded[c] = true;
                DecodeBaked(c);
            }
            if (_hasGrid && !_gridDone[c]) QueueGrid(c);
        }

        private void DecodeBaked(int c)
        {
            int end = blockRange[(c + 1) * _types];
            if (_packed != null)
            {
                Vector3 o = transform.position;
                float r = PlacementLinearRange;
                float tr = PlacementTranslationRange;
                for (int k = blockRange[c * _types]; k < end; k++)
                {
                    int texel = _packedBase + k * PlacementTexels;
                    for (int i = 0; i < PlacementTexels; i++)
                    {
                        Color32 p = _packed[texel + i];
                        _bytes[i * 4] = p.r;
                        _bytes[i * 4 + 1] = p.g;
                        _bytes[i * 4 + 2] = p.b;
                        _bytes[i * 4 + 3] = p.a;
                    }
                    _blockMatrices[k] = new Matrix4x4(
                        new Vector4(Fixed(0, r), Fixed(1, r), Fixed(2, r), 0f),
                        new Vector4(Fixed(3, r), Fixed(4, r), Fixed(5, r), 0f),
                        new Vector4(Fixed(6, r), Fixed(7, r), Fixed(8, r), 0f),
                        new Vector4(Fixed(9, tr) + o.x, Fixed(10, tr) + o.y, Fixed(11, tr) + o.z, 1f));
                }
                HideRemoved(c);
                return;
            }
            for (int k = blockRange[c * _types]; k < end; k++)
            {
                Color a = _blockPixels[k * 3];
                Color b = _blockPixels[k * 3 + 1];
                Color d = _blockPixels[k * 3 + 2];
                _blockMatrices[k] = new Matrix4x4(new Vector4(a.r, a.g, a.b, 0f), new Vector4(b.r, b.g, b.b, 0f),
                    new Vector4(d.r, d.g, d.b, 0f), new Vector4(a.a, b.a, d.a, 1f));
            }
            if (_blockL != null)
                for (int k = blockRange[c * _types]; k < end; k++)
                    for (int v = 0; v < LightTexels; v++)
                    {
                        Color l = _lightPixels[k * LightTexels + v];
                        _blockL[v][k] = new Vector4(l.r, l.g, l.b, l.a);
                    }
            HideRemoved(c);
        }

        public const int GridCells = 64;          // cells per chunk side
        public const int GridLayerCount = 5;
        public const int GridMagic = 0x31475743;  // "CWG1"
        public const int GridHeader = 2;          // magic + format texels before the chunk table
        public const int GridNoFloor = 32768;     // raw floor value: the raycast hit nothing
        public const float GridYawStep = 22.5f;
        public const int GridKeysPerChunk = GridLayerCount * GridCells * GridCells; // cell key = chunk * this + layer * 4096 + cell
        // A cell packed as an int (GridCell, _SetGridCell): grid prefab + 1 (bits 0-10, 0 = empty) | yaw step << 11 |
        // on the floor << 15 (height above the region data's floor plane, else above the layer base) |
        // (height steps + 8192) << 16. Edits add GridOverride; GridOverride alone empties the cell.
        public const int GridOverride = 1 << 30;

        /// <summary>
        /// Replaces region <paramref name="r"/>'s grid data (null = empty) with one written by GridBaker.Encode
        /// (raw RGBA32 texels, row-major):
        /// [0] magic; [1] r = cells per side, g = layers, b = floor-mode layer bits, a = region chunks;
        /// then per chunk of the region (x + z * region chunks) 2 texels: rgb = data offset, a = layer mask |
        /// rg = palette offset, b = palette length. Palette texel: rg = grid prefab index. At the data offset:
        /// 64 x 64 cell texels per present layer (r = palette index + 1, 0 = empty; g low 4 bits = yaw step;
        /// b = height step), then a floor plane per present floor-mode layer (rg = signed floor height in cm above
        /// this transform, GridNoFloor = none). Decoded chunks of the region are queued for a new decode
        /// (<see cref="_DecodeGrid"/>). Returns false and keeps the current data when the layout doesn't fit this world.
        /// </summary>
        public bool _SetGridRegion(int r, Color32[] px)
        {
            if (!_hasGrid || r < 0 || r >= _gridPx.Length) return false;
            int rc = Mathf.Max(1, regionChunks);
            if (px != null && (px.Length < GridHeader + rc * rc * 2 || ReadInt(px, 0) != GridMagic
                || px[1].r != GridCells || px[1].g != GridLayerCount || px[1].a != rc))
            {
                Debug.LogWarning("[OpenWorld] Streamed grid region " + r + " doesn't match this world's grid; keeping the current one.");
                return false;
            }
            _gridPx[r] = px;
            _gridLoaded[r] = true;
            _gcChunk = -1;
            if (_types == 0) return true;
            for (int c = 0; c < _decoded.Length; c++)
            {
                if (!_decoded[c] || RegionOfChunk(c) != r) continue;
                _gridDone[c] = false;
                if (_gjChunk == c) _gjChunk = -1; // it was reading the old data
                QueueGrid(c);
            }
            return true;
        }

        private void QueueGrid(int c)
        {
            if (_gridQueued[c] || _gjChunk == c) return;
            _gridQueued[c] = true;
            _gridQueue[(_gridHead + _gridQueueCount) % _gridQueue.Length] = c;
            _gridQueueCount++;
        }

        /// <summary>
        /// Decodes queued chunks' grid cells into matrices for up to <paramref name="budget"/> work (one per cell
        /// scanned, 16 per Grid Block made), carrying on where the last call stopped. A chunk switched off meanwhile
        /// is left for when it comes back. Called by Update; public for tests.
        /// </summary>
        public void _DecodeGrid(int budget)
        {
            if (!_hasGrid || _types == 0) return;
            while (budget > 0)
            {
                if (_gjChunk < 0)
                {
                    if (_gridQueueCount == 0) return;
                    int c = _gridQueue[_gridHead];
                    _gridHead = (_gridHead + 1) % _gridQueue.Length;
                    _gridQueueCount--;
                    _gridQueued[c] = false;
                    if (state[c] == StateOff) continue;
                    GridBegin(c);
                    continue;
                }
                budget = _gjBuild ? GridBuild(budget) : GridScan(budget);
            }
        }

        /// <summary>
        /// Reads chunk <paramref name="c"/>'s region data header into _gc* (cached; the region's texture is loaded on
        /// first use). _gcLayerAt / _gcFloorAt are -1 for planes the chunk doesn't have.
        /// </summary>
        private void LoadGridHeader(int c)
        {
            if (_gcChunk == c) return;
            _gcChunk = c;
            int r = RegionOfChunk(c);
            if (!_gridLoaded[r])
            {
                // ponytail: the whole region texture is read at once, on the first chunk that needs it (0.6 ms for a
                // 2048 x 273 region on PC, ~14 ms when full); per-chunk GetPixels(rect) if Quest hitches on it.
                _gridLoaded[r] = true;
                Texture2D tex = gridRegionData != null && r < gridRegionData.Length ? gridRegionData[r] : null;
                _gridPx[r] = tex != null ? tex.GetPixels32() : null;
            }
            Color32[] px = _gridPx[r];
            _gcPx = px;
            _gcMask = 0;
            _gcFloorBits = 0;
            for (int l = 0; l < GridLayerCount; l++)
            {
                _gcLayerAt[l] = -1;
                _gcFloorAt[l] = -1;
            }
            if (px == null) return;
            int rc = Mathf.Max(1, regionChunks);
            int slot = GridHeader + (c % chunksX % rc + c / chunksX % rc * rc) * 2;
            Color32 h0 = px[slot];
            Color32 h1 = px[slot + 1];
            int mask = h0.a;
            _gcFloorBits = px[1].b;
            _gcPal = h1.r | (h1.g << 8);
            _gcPalLen = h1.b;
            int perLayer = GridCells * GridCells;
            int at = h0.r | (h0.g << 8) | (h0.b << 16);
            for (int l = 0; l < GridLayerCount; l++)
                if ((mask & (1 << l)) != 0)
                {
                    _gcLayerAt[l] = at;
                    at += perLayer;
                }
            for (int l = 0; l < GridLayerCount; l++)
                if ((mask & _gcFloorBits & (1 << l)) != 0)
                {
                    _gcFloorAt[l] = at;
                    at += perLayer;
                }
            if (at > px.Length)
                for (int l = 0; l < GridLayerCount; l++)
                {
                    _gcLayerAt[l] = -1;
                    _gcFloorAt[l] = -1;
                }
            else _gcMask = mask;
        }

        /// <summary>Starts chunk <paramref name="c"/>'s decode: reads its header (finishes at once when it has no cells).</summary>
        private void GridBegin(int c)
        {
            _gjChunk = c;
            _gjBuild = false;
            _gjN = 0;
            _gjStart = null;
            LoadGridHeader(c);
            _gjPx = _gcPx;
            _gjMask = _gcMask;
            _gjFloorBits = _gcFloorBits;
            _gjPal = _gcPal;
            _gjPalLen = _gcPalLen;
            System.Array.Copy(_gcLayerAt, _layerAt, GridLayerCount);
            System.Array.Copy(_gcFloorAt, _floorAt, GridLayerCount);
            _gjOver = _gridOver[c];
            _gjOverMask = _gridOverMask[c];
            if ((_gjMask | _gjOverMask) == 0)
            {
                GridFinish();
                return;
            }
            _gjStart = new int[_types + 1];
            _gjLayer = 0;
            _gjCell = 0;
        }

        /// <summary>Pass 1: the cells to draw (packed), and the instances per type. Returns the budget left.</summary>
        private int GridScan(int budget)
        {
            Color32[] px = _gjPx;
            int[] over = _gjOver;
            int perLayer = GridCells * GridCells;
            int prefabs = gridPartStart.Length - 1;
            for (; _gjLayer < GridLayerCount; _gjLayer++)
            {
                int l = _gjLayer;
                if (((_gjMask | _gjOverMask) & (1 << l)) == 0) continue;
                bool data = (_gjMask & (1 << l)) != 0;
                int onFloor = (_gjFloorBits >> l & 1) << 15;
                int b = _layerAt[l];
                int lk = l * perLayer;
                int end = budget >= perLayer - _gjCell ? perLayer : _gjCell + budget;
                budget -= end - _gjCell;
                for (int i = _gjCell; i < end; i++)
                {
                    int v = over != null ? over[lk + i] : 0;
                    if (v != 0) v &= ~GridOverride;
                    else if (data)
                    {
                        Color32 q = px[b + i];
                        if (q.r == 0 || q.r > _gjPalLen) continue;
                        Color32 e = px[_gjPal + q.r - 1];
                        int pd = e.r | (e.g << 8);
                        if (pd >= prefabs) continue;
                        v = (pd + 1) | (q.g & 15) << 11 | onFloor | (q.b + 8192) << 16;
                    }
                    int p = (v & 2047) - 1;
                    if (p < 0 || p >= prefabs) continue;
                    if ((v & (1 << 15)) != 0)
                    {
                        if (_floorAt[l] < 0) continue;
                        Color32 f = px[_floorAt[l] + i];
                        if ((f.r | (f.g << 8)) == GridNoFloor) continue;
                    }
                    _gridCells[_gjN] = lk + i;
                    _gridCellPrefab[_gjN] = v;
                    _gjN++;
                    for (int k = gridPartStart[p]; k < gridPartStart[p + 1]; k++) _gjStart[gridPartType[k] + 1]++;
                }
                if (end < perLayer)
                {
                    _gjCell = end;
                    return 0;
                }
                _gjCell = 0;
            }
            if (_gjN == 0)
            {
                _gjStart = null;
                GridFinish();
                return budget;
            }
            for (int t = 0; t < _types; t++) _gjStart[t + 1] += _gjStart[t];
            _gjCursor = new int[_types];
            System.Array.Copy(_gjStart, _gjCursor, _types);
            _gjM = new Matrix4x4[_gjStart[_types]];
            _gjKey = new int[_gjM.Length];
            _gjBounds = _chunkBounds[_gjChunk];
            _gjCell = 0; // now the cell list position
            _gjBuild = true;
            return budget;
        }

        /// <summary>Pass 2: matrices, sorted by type. Returns the budget left.</summary>
        private int GridBuild(int budget)
        {
            Color32[] px = _gjPx;
            int c = _gjChunk;
            int perLayer = GridCells * GridCells;
            Vector3 o = transform.position;
            float cell = chunkSize / GridCells;
            float ox = o.x + c % chunksX * chunkSize;
            float oz = o.z + c / chunksX * chunkSize;
            for (; _gjCell < _gjN && budget > 0; _gjCell++)
            {
                budget -= 16;
                int j = _gjCell;
                int l = _gridCells[j] / perLayer;
                int i = _gridCells[j] - l * perLayer;
                int v = _gridCellPrefab[j];
                float y;
                if ((v & (1 << 15)) != 0)
                {
                    Color32 f = px[_floorAt[l] + i];
                    int h = f.r | (f.g << 8);
                    if (h >= 32768) h -= 65536;
                    y = o.y + h * 0.01f;
                }
                else y = o.y + gridLayerBase[l];
                Vector3 anchor = new Vector3(ox + (i % GridCells) * cell, y + ((v >> 16) - 8192) * gridLayerStep[l], oz + (i / GridCells) * cell);
                Matrix4x4 root = Matrix4x4.TRS(anchor, Quaternion.Euler(0f, (v >> 11 & 15) * GridYawStep, 0f), Vector3.one);
                int p = (v & 2047) - 1;
                for (int k = gridPartStart[p]; k < gridPartStart[p + 1]; k++)
                {
                    Vector4 a = gridPartMatrix[k * 3];
                    Vector4 b = gridPartMatrix[k * 3 + 1];
                    Vector4 d = gridPartMatrix[k * 3 + 2];
                    var local = new Matrix4x4(new Vector4(a.x, a.y, a.z, 0f), new Vector4(b.x, b.y, b.z, 0f),
                        new Vector4(d.x, d.y, d.z, 0f), new Vector4(a.w, b.w, d.w, 1f));
                    int t = gridPartType[k];
                    _gjM[_gjCursor[t]] = root * local;
                    _gjKey[_gjCursor[t]] = _gridCells[j];
                    _gjCursor[t]++;
                }
                _gjBounds.Encapsulate(new Bounds(anchor, Vector3.one * (2f * gridPrefabRadius[p])));
            }
            if (_gjCell < _gjN) return 0;
            _chunkBounds[c] = _gjBounds;
            GridFinish();
            return budget;
        }

        /// <summary>Swaps the chunk's finished decode (_gjStart / _gjM; null start = no Grid Blocks) in for its old one.</summary>
        private void GridFinish()
        {
            int c = _gjChunk;
            int[] old = _gridStart[c];
            if (old != null)
                for (int t = 0; t < _types; t++) _gridCount[t] -= old[t + 1] - old[t];
            _gridStart[c] = _gjStart;
            _gridM[c] = _gjStart != null ? _gjM : null;
            _gridMKey[c] = _gjStart != null ? _gjKey : null;
            bool grow = false;
            if (_gjStart != null)
                for (int t = 0; t < _types; t++)
                {
                    _gridCount[t] += _gjStart[t + 1] - _gjStart[t];
                    if (Extra(t) > _addCap[t]) grow = true;
                }
            if (grow) AllocDraw();
            _gridDone[c] = true;
            _gjChunk = -1;
            _gjM = null;
            _gjKey = null;
            _gjPx = null;
            _gjOver = null;
            if (old != null || _gjStart != null) _blocksDirty = true;
        }

        private void HideRemoved(int c)
        {
            if (_removed == null) return;
            int end = blockRange[(c + 1) * _types];
            for (int k = blockRange[c * _types]; k < end; k++)
                if (_removed[k]) _blockMatrices[k] = Matrix4x4.zero;
        }

        /// <summary>Queues the chunks whose ring changed since the last call. Cheap when the player stayed in its chunk.</summary>
        public void _Refresh(Vector3 worldPos)
        {
            Vector3 local = worldPos - transform.position;
            int cx = Mathf.Clamp(Mathf.FloorToInt(local.x / chunkSize), -_midRings - 1, chunksX + _midRings);
            int cz = Mathf.Clamp(Mathf.FloorToInt(local.z / chunkSize), -_midRings - 1, chunksZ + _midRings);
            if (cx == _centerX && cz == _centerZ) return;
            int oldX = _centerX;
            int oldZ = _centerZ;
            _centerX = cx;
            _centerZ = cz;
            if (_addUsed > 0) _blocksDirty = true;
            RefreshFar();

            // Old window first: chunks the new window lacks go off before new ones come on, so the active count
            // never goes above one window.
            if (oldX != int.MinValue)
                for (int z = oldZ - _midRings; z <= oldZ + _midRings; z++)
                    for (int x = oldX - _midRings; x <= oldX + _midRings; x++)
                        if (Mathf.Max(Mathf.Abs(x - cx), Mathf.Abs(z - cz)) > _midRings) Enqueue(x, z);

            // New window, ring by ring outward so near chunks are applied first.
            for (int d = 0; d <= _midRings; d++)
                for (int z = cz - d; z <= cz + d; z++)
                    for (int x = cx - d; x <= cx + d; x++)
                        if (Mathf.Max(Mathf.Abs(x - cx), Mathf.Abs(z - cz)) == d) Enqueue(x, z);
        }

        /// <summary>Far roots on within their own ring count (few of them, so all at once when the player changes chunk).</summary>
        private void RefreshFar()
        {
            if (farRoots == null) return;
            for (int k = 0; k < farRoots.Length; k++)
            {
                if (farRoots[k] == null) continue;
                int c = farChunk[k];
                int ring = Mathf.Max(Mathf.Abs(c % chunksX - _centerX), Mathf.Abs(c / chunksX - _centerZ));
                bool on = ring <= _midRings + farRings[k];
                if (farRoots[k].gameObject.activeSelf != on) farRoots[k].gameObject.SetActive(on);
            }
        }

        /// <summary>Applies up to <paramref name="max"/> queued chunk changes. Returns how many were applied.</summary>
        public int _Process(int max)
        {
            int applied = 0;
            while (_count > 0 && applied < max)
            {
                int i = _queue[_head];
                _head = (_head + 1) % _queue.Length;
                _count--;
                _queued[i] = false;
                byte want = Wanted(i);
                if (want == state[i]) continue;
                Apply(i, want);
                applied++;
            }
            return applied;
        }

        /// <summary>Chunk index containing <paramref name="worldPos"/>, or -1 outside the grid.</summary>
        public int ChunkIndexAt(Vector3 worldPos)
        {
            Vector3 local = worldPos - transform.position;
            int x = Mathf.FloorToInt(local.x / chunkSize);
            int z = Mathf.FloorToInt(local.z / chunkSize);
            if (x < 0 || z < 0 || x >= chunksX || z >= chunksZ) return -1;
            return z * chunksX + x;
        }

        public int RegionsX() { int rc = Mathf.Max(1, regionChunks); return (chunksX + rc - 1) / rc; }
        public int RegionsZ() { int rc = Mathf.Max(1, regionChunks); return (chunksZ + rc - 1) / rc; }

        public int RegionOfChunk(int c)
        {
            int rc = Mathf.Max(1, regionChunks);
            return (c % chunksX) / rc + (c / chunksX) / rc * RegionsX();
        }

        /// <summary>Region index at <paramref name="worldPos"/>, or -1 outside the grid.</summary>
        public int RegionAt(Vector3 worldPos)
        {
            int c = ChunkIndexAt(worldPos);
            return c < 0 ? -1 : RegionOfChunk(c);
        }

        /// <summary>World-space bounds of region <paramref name="r"/> (1 km tall, for distance ordering).</summary>
        public Bounds RegionBounds(int r)
        {
            int rc = Mathf.Max(1, regionChunks);
            float side = rc * chunkSize;
            return new Bounds(transform.position + new Vector3((r % RegionsX() + 0.5f) * side, 0f, (r / RegionsX() + 0.5f) * side),
                new Vector3(side, 1000f, side));
        }

        // ---- Runtime edits. A Block reference is a baked index k >= 0, an added slot s as -(s + 1), or a Grid Block
        // as -(added slots + 1 + its cell key). ----

        /// <summary>Asks the region's owner to add a Block (every player sees it). Ignored outside the grid or when not editable.</summary>
        public void _PlaceBlock(int type, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            int r = RegionAt(position);
            if (regionEdits == null || r < 0 || r >= regionEdits.Length || regionEdits[r] == null) return;
            regionEdits[r]._RequestPlace(type, position, rotation, scale);
        }

        /// <summary>Asks the owning region to remove a Block (a reference from <see cref="_PickBlock"/>).</summary>
        public void _RemoveBlock(int block)
        {
            int c = BlockChunk(block);
            if (regionEdits == null || c < 0) return;
            ChunkRegionEdits edits = regionEdits[RegionOfChunk(c)];
            if (edits == null) return;
            int key = GridKeyOf(block);
            if (key >= 0) edits._RequestGridRemove(key);
            else edits._RequestRemove(block);
        }

        /// <summary>
        /// Asks the owner of the region at <paramref name="position"/> to put grid prefab <paramref name="prefab"/>
        /// (Grid Prefabs order) on the nearest cell corner at <paramref name="yawDegrees"/> (snapped to 22.5°), on the
        /// first of its layers where it fits, like the bake (see _GridResolve).
        /// </summary>
        public void _PlaceGridBlock(int prefab, Vector3 position, float yawDegrees)
        {
            int c = GridChunkAt(position);
            if (regionEdits == null || c < 0) return;
            ChunkRegionEdits edits = regionEdits[RegionOfChunk(c)];
            if (edits != null) edits._RequestGridPlace(prefab, position, yawDegrees);
        }

        /// <summary>Moves a Block = removes it and adds the same type and scale (a Grid Block: the same prefab) at the new pose (two requests).</summary>
        public void _MoveBlock(int block, Vector3 position, Quaternion rotation)
        {
            int prefab = GridPrefabOf(block);
            if (prefab >= 0)
            {
                _RemoveBlock(block);
                _PlaceGridBlock(prefab, position, rotation.eulerAngles.y);
                return;
            }
            int type = BlockType(block);
            int r = RegionAt(position);
            if (type < 0 || regionEdits == null || r < 0 || regionEdits[r] == null) return;
            Matrix4x4 m = BlockMatrix(block);
            Vector3 scale = new Vector3(((Vector3)m.GetColumn(0)).magnitude, ((Vector3)m.GetColumn(1)).magnitude,
                ((Vector3)m.GetColumn(2)).magnitude);
            _RemoveBlock(block);
            _PlaceBlock(type, position, rotation, scale);
        }

        /// <summary>Chunk of a Block reference, or -1 when it doesn't exist.</summary>
        public int BlockChunk(int block)
        {
            if (block >= 0)
            {
                if (_types == 0 || block >= blockRange[blockRange.Length - 1]) return -1;
                // Last chunk starting at or before the index (empty chunks after it start past it).
                int lo = 0;
                int hi = chunksX * chunksZ - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (blockRange[mid * _types] <= block) lo = mid;
                    else hi = mid - 1;
                }
                return lo;
            }
            if (block == NoBlock) return -1;
            int key = GridKeyOf(block);
            if (key >= 0) return GridCell(key) != 0 ? key / GridKeysPerChunk : -1;
            if (_addType == null) return -1;
            int s = -block - 1;
            if (s >= _addType.Length || _addType[s] < 0) return -1;
            return _addChunk[s];
        }

        /// <summary>Block type of a reference (a Grid Block: its prefab's first part), or -1.</summary>
        public int BlockType(int block)
        {
            int c = BlockChunk(block);
            if (c < 0) return -1;
            int p = GridPrefabOf(block);
            if (p >= 0) return gridPartStart[p] < gridPartStart[p + 1] ? gridPartType[gridPartStart[p]] : -1;
            if (block < 0) return _addType[-block - 1];
            for (int t = 0; t < _types; t++)
                if (block < blockRange[c * _types + t + 1]) return t;
            return -1;
        }

        /// <summary>localToWorld of a Block reference (a Grid Block: its cell anchor and yaw; zero when removed or missing).</summary>
        public Matrix4x4 BlockMatrix(int block)
        {
            int c = BlockChunk(block);
            if (c < 0) return Matrix4x4.zero;
            int key = GridKeyOf(block);
            if (key >= 0) return GridRoot(key, GridCell(key));
            if (block < 0) return _addMatrix[-block - 1];
            DecodeChunk(c);
            return _blockMatrices[block];
        }

        public bool _IsRemoved(int block)
        {
            return _removed != null && block >= 0 && block < _removed.Length && _removed[block];
        }

        /// <summary>
        /// Nearest Block or Grid Block hit by the ray within <paramref name="maxDistance"/> (mesh bounds, near rings
        /// only), or NoBlock.
        /// </summary>
        public int _PickBlock(Vector3 origin, Vector3 direction, float maxDistance)
        {
            // ponytail: brute force over the near chunks (one inverse per Block); a per-chunk grid if picks get slow.
            if (_types == 0) return NoBlock;
            direction = direction.normalized;
            int best = NoBlock;
            float bestDistance = maxDistance;
            for (int a = 0; a < _activeCount; a++)
            {
                int c = _active[a];
                if (state[c] != StateNear) continue;
                DecodeChunk(c);
                for (int t = 0; t < _types; t++)
                {
                    // ponytail: LOD 1+ copies are never picked, so a removed LODGroup Block still shows its far LODs.
                    if (blockLodNear != null && t < blockLodNear.Length && blockLodNear[t] > 0f) continue;
                    int end = blockRange[c * _types + t + 1];
                    for (int k = blockRange[c * _types + t]; k < end; k++)
                    {
                        if (_removed[k]) continue;
                        float d = HitDistance(_blockMatrices[k], t, origin, direction);
                        if (d < 0f || d >= bestDistance) continue;
                        bestDistance = d;
                        best = k;
                    }
                    // Grid Blocks as decoded so far (an edit shows once its chunk is decoded again).
                    int[] gs = _hasGrid ? _gridStart[c] : null;
                    if (gs == null) continue;
                    Matrix4x4[] gm = _gridM[c];
                    int[] gk = _gridMKey[c];
                    for (int m = gs[t]; m < gs[t + 1]; m++)
                    {
                        float d = HitDistance(gm[m], t, origin, direction);
                        if (d < 0f || d >= bestDistance) continue;
                        bestDistance = d;
                        best = -(AddSlots() + 1 + c * GridKeysPerChunk + gk[m]);
                    }
                }
            }
            for (int u = 0; u < _addUsed; u++)
            {
                int s = _addList[u];
                if (_centerX == int.MinValue || Wanted(_addChunk[s]) != StateNear) continue;
                float d = HitDistance(_addMatrix[s], _addType[s], origin, direction);
                if (d < 0f || d >= bestDistance) continue;
                bestDistance = d;
                best = -s - 1;
            }
            return best;
        }

        private float HitDistance(Matrix4x4 m, int t, Vector3 origin, Vector3 direction)
        {
            Matrix4x4 inv = m.inverse;
            Vector3 d = inv.MultiplyVector(direction);
            float len = d.magnitude;
            if (len < 1e-8f) return -1f;
            float local;
            if (!blockMeshes[t].bounds.IntersectRay(new Ray(inv.MultiplyPoint3x4(origin), d / len), out local)) return -1f;
            return Mathf.Max(0f, local) / len;
        }

        /// <summary>Region side: hides baked Block <paramref name="block"/>.</summary>
        public void _SetRemoved(int block)
        {
            if (_removed == null || block < 0 || block >= _removed.Length) return;
            _removed[block] = true;
            if (_decoded[BlockChunk(block)]) _blockMatrices[block] = Matrix4x4.zero;
            _blocksDirty = true;
        }

        /// <summary>Region side: sets added slot <paramref name="slot"/> to a Block (type -1 = empty).</summary>
        public void _SetAdded(int slot, int type, Matrix4x4 matrix)
        {
            if (_addType == null || slot < 0 || slot >= _addType.Length) return;
            int old = _addType[slot];
            if (old >= 0)
            {
                _addCount[old]--;
                int p = _addListPos[slot];
                _addUsed--;
                _addList[p] = _addList[_addUsed];
                _addListPos[_addList[p]] = p;
            }
            _addType[slot] = -1;
            _blocksDirty = true;
            int c = ChunkIndexAt(matrix.GetColumn(3));
            if (type < 0 || type >= blockMeshes.Length || c < 0) return;
            _addType[slot] = type;
            _addMatrix[slot] = matrix;
            _addChunk[slot] = c;
            _addListPos[slot] = _addUsed;
            _addList[_addUsed] = slot;
            _addUsed++;
            _addCount[type]++;
            // Keep the chunk's culling bounds around it (the diagonal covers any rotation).
            Bounds local = blockMeshes[type].bounds;
            float scale = Mathf.Max(((Vector3)matrix.GetColumn(0)).magnitude,
                Mathf.Max(((Vector3)matrix.GetColumn(1)).magnitude, ((Vector3)matrix.GetColumn(2)).magnitude));
            Bounds b = _chunkBounds[c];
            b.Encapsulate(new Bounds(matrix.MultiplyPoint3x4(local.center), local.size * (scale * 1.7321f)));
            _chunkBounds[c] = b;
            if (_types > 0 && Extra(type) > _addCap[type]) AllocDraw();
        }

        private int AddSlots()
        {
            return _addType == null ? 0 : _addType.Length;
        }

        /// <summary>Cell key of a Grid Block reference, or -1 when it is no Grid Block reference.</summary>
        public int GridKeyOf(int block)
        {
            if (block >= 0 || block == NoBlock || !_hasGrid) return -1;
            int key = -block - 1 - AddSlots();
            return key < chunksX * chunksZ * GridKeysPerChunk ? key : -1;
        }

        /// <summary>Grid prefab of a Grid Block reference, or -1.</summary>
        public int GridPrefabOf(int block)
        {
            int key = GridKeyOf(block);
            return key < 0 ? -1 : (GridCell(key) & 2047) - 1;
        }

        /// <summary>
        /// Grid Block in the cell <paramref name="key"/> as it is drawn (edits over the region data), packed as for
        /// GridOverride; 0 = empty.
        /// </summary>
        public int GridCell(int key)
        {
            if (!_hasGrid || key < 0 || key >= chunksX * chunksZ * GridKeysPerChunk) return 0;
            int perLayer = GridCells * GridCells;
            int c = key / GridKeysPerChunk;
            int cell = key - c * GridKeysPerChunk;
            int l = cell / perLayer;
            int i = cell - l * perLayer;
            LoadGridHeader(c);
            int v = _gridOver[c] != null ? _gridOver[c][cell] : 0;
            if (v != 0) v &= ~GridOverride;
            else if (_gcLayerAt[l] >= 0)
            {
                Color32 q = _gcPx[_gcLayerAt[l] + i];
                if (q.r == 0 || q.r > _gcPalLen) return 0;
                Color32 e = _gcPx[_gcPal + q.r - 1];
                int pd = e.r | (e.g << 8);
                if (pd >= gridPartStart.Length - 1) return 0;
                v = (pd + 1) | (q.g & 15) << 11 | (_gcFloorBits >> l & 1) << 15 | (q.b + 8192) << 16;
            }
            int p = (v & 2047) - 1;
            if (p < 0 || p >= gridPartStart.Length - 1) return 0;
            if ((v & (1 << 15)) != 0 && (_gcFloorAt[l] < 0 || FloorRaw(_gcFloorAt[l] + i) == GridNoFloor)) return 0;
            return v;
        }

        private int FloorRaw(int texel)
        {
            Color32 f = _gcPx[texel];
            return f.r | (f.g << 8);
        }

        /// <summary>Anchor matrix (cell corner, height, yaw) of cell <paramref name="key"/> holding packed <paramref name="v"/>.</summary>
        private Matrix4x4 GridRoot(int key, int v)
        {
            if (v == 0) return Matrix4x4.zero;
            int perLayer = GridCells * GridCells;
            int c = key / GridKeysPerChunk;
            int l = (key - c * GridKeysPerChunk) / perLayer;
            int i = key - c * GridKeysPerChunk - l * perLayer;
            Vector3 o = transform.position;
            float y = o.y + gridLayerBase[l];
            if ((v & (1 << 15)) != 0)
            {
                LoadGridHeader(c);
                int h = FloorRaw(_gcFloorAt[l] + i);
                if (h >= 32768) h -= 65536;
                y = o.y + h * 0.01f;
            }
            float cell = chunkSize / GridCells;
            var anchor = new Vector3(o.x + c % chunksX * chunkSize + i % GridCells * cell, y + ((v >> 16) - 8192) * gridLayerStep[l],
                o.z + c / chunksX * chunkSize + i / GridCells * cell);
            return Matrix4x4.TRS(anchor, Quaternion.Euler(0f, (v >> 11 & 15) * GridYawStep, 0f), Vector3.one);
        }

        /// <summary>Chunk of the cell corner nearest <paramref name="worldPos"/>, or -1 outside the grid.</summary>
        public int GridChunkAt(Vector3 worldPos)
        {
            float cell = chunkSize / GridCells;
            int gx = Mathf.RoundToInt((worldPos.x - transform.position.x) / cell);
            int gz = Mathf.RoundToInt((worldPos.z - transform.position.z) / cell);
            if (gx < 0 || gz < 0 || gx >= chunksX * GridCells || gz >= chunksZ * GridCells) return -1;
            return gz / GridCells * chunksX + gx / GridCells;
        }

        /// <summary>Sets _fx, _fz, _fw, _fd to grid prefab <paramref name="p"/>'s footprint at yaw step <paramref name="yaw"/> (GridBaker.Footprint).</summary>
        private void Foot(int p, int yaw)
        {
            int packed = gridPrefabFootprint != null && p < gridPrefabFootprint.Length ? gridPrefabFootprint[p] : 0x11;
            int w = Mathf.Max(1, packed & 15);
            int d = Mathf.Max(1, packed >> 4 & 15);
            int q = w == 1 && d == 1 ? 0 : (yaw + 2) / 4 % 4; // nearest 90°; Unity's +yaw turns local +X toward world -Z; 1 x 1 = the anchor's cell
            _fx = q == 2 ? -w : (q == 3 ? -d : 0);
            _fz = q == 1 ? -w : (q == 2 ? -d : 0);
            _fw = q == 1 || q == 3 ? d : w;
            _fd = q == 1 || q == 3 ? w : d;
        }

        /// <summary>
        /// Where grid prefab <paramref name="prefab"/> placed at <paramref name="position"/> / <paramref name="yawDegrees"/>
        /// goes: the cell key of the first of its layers (as the bake tries them) where the height is in range and its
        /// cell and footprint are free, with the cell's value in <see cref="gridResolved"/>; -1 when none fits.
        /// Height: steps above the layer base (Snap Y) or above the floor plane of the region data (Snap Y to floor;
        /// without one the height is kept above the layer base, unchecked). The region owner calls this.
        /// </summary>
        public int _GridResolve(int prefab, Vector3 position, float yawDegrees)
        {
            if (!_hasGrid || gridPrefabLayers == null || prefab < 0 || prefab >= gridPrefabLayers.Length || prefab >= 2047) return -1;
            if (!(position.sqrMagnitude < 1e10f) || !(Mathf.Abs(yawDegrees) < 1e6f)) return -1;
            Vector3 o = transform.position;
            float cell = chunkSize / GridCells;
            int gx = Mathf.RoundToInt((position.x - o.x) / cell);
            int gz = Mathf.RoundToInt((position.z - o.z) / cell);
            if (gx < 0 || gz < 0 || gx >= chunksX * GridCells || gz >= chunksZ * GridCells) return -1;
            int c = gz / GridCells * chunksX + gx / GridCells;
            int i = gx % GridCells + gz % GridCells * GridCells;
            int yaw = (Mathf.RoundToInt(yawDegrees / GridYawStep) % 16 + 16) % 16;
            int packed = gridPrefabLayers[prefab];
            int first = packed & 7;
            for (int n = -1; n < GridLayerCount; n++)
            {
                int l = n < 0 ? first : n;
                if (l >= GridLayerCount || (n >= 0 && (l == first || (packed >> 3 & (1 << l)) == 0))) continue;
                float step = gridLayerStep[l];
                int onFloor = 0;
                float baseY = o.y + gridLayerBase[l];
                LoadGridHeader(c);
                if ((gridFloorLayers & (1 << l)) != 0 && _gcFloorAt[l] >= 0)
                {
                    int f = FloorRaw(_gcFloorAt[l] + i);
                    if (f == GridNoFloor) continue;
                    if (f >= 32768) f -= 65536;
                    baseY = o.y + f * 0.01f;
                    onFloor = 1;
                }
                int h = Mathf.RoundToInt((position.y - baseY) / step);
                bool checkedRange = onFloor == 1 || (gridFloorLayers & (1 << l)) == 0;
                if (checkedRange ? h < 0 || h > 255 : h < -8192 || h > 8191) continue;
                Foot(prefab, yaw);
                if (!GridFree(gx, gz, l)) continue;
                gridResolved = GridOverride | (prefab + 1) | yaw << 11 | onFloor << 15 | (h + 8192) << 16;
                return c * GridKeysPerChunk + l * GridCells * GridCells + i;
            }
            return -1;
        }

        /// <summary>
        /// True when no Grid Block of layer <paramref name="l"/> is anchored at (gx, gz) or covers a cell of the
        /// footprint _fx.._fd (the bake's rule). Clobbers _f*.
        /// </summary>
        private bool GridFree(int gx, int gz, int l)
        {
            int x0 = gx + _fx;
            int z0 = gz + _fz;
            int x1 = x0 + _fw;
            int z1 = z0 + _fd;
            int m = _gridFootMax;
            int perLayer = GridCells * GridCells;
            // Anchors whose footprint (at most m cells from them) can reach ours.
            for (int ax = Mathf.Max(0, x0 - m + 1); ax < Mathf.Min(chunksX * GridCells, x1 + m); ax++)
                for (int az = Mathf.Max(0, z0 - m + 1); az < Mathf.Min(chunksZ * GridCells, z1 + m); az++)
                {
                    int v = GridCell((az / GridCells * chunksX + ax / GridCells) * GridKeysPerChunk + l * perLayer
                        + ax % GridCells + az % GridCells * GridCells);
                    if (v == 0) continue;
                    if (ax == gx && az == gz) return false;
                    Foot((v & 2047) - 1, v >> 11 & 15);
                    if (ax + _fx < x1 && ax + _fx + _fw > x0 && az + _fz < z1 && az + _fz + _fd > z0) return false;
                }
            return true;
        }

        /// <summary>
        /// Region side: sets cell <paramref name="key"/> to <paramref name="value"/> (GridOverride | packed cell, GridOverride
        /// alone = emptied, 0 = back to the region data) and queues its chunk for a new decode.
        /// </summary>
        public void _SetGridCell(int key, int value)
        {
            if (!_hasGrid || key < 0 || key >= chunksX * chunksZ * GridKeysPerChunk) return;
            int c = key / GridKeysPerChunk;
            int cell = key - c * GridKeysPerChunk;
            if (_gridOver[c] == null)
            {
                if (value == 0) return;
                _gridOver[c] = new int[GridKeysPerChunk];
            }
            _gridOver[c][cell] = value;
            if (value != 0) _gridOverMask[c] |= 1 << (cell / (GridCells * GridCells));
            if (_types == 0 || !_decoded[c]) return;
            _gridDone[c] = false;
            if (_gjChunk == c) _gjChunk = -1; // it was reading the old cells
            QueueGrid(c);
        }

        /// <summary>
        /// Ring state (StateOff/Mid/Near) the player's position gives <paramref name="worldPos"/>, also in empty chunks and
        /// just outside the grid; StateOff before the first refresh.
        /// </summary>
        public byte StateAt(Vector3 worldPos)
        {
            if (_centerX == int.MinValue) return StateOff;
            Vector3 local = worldPos - transform.position;
            return RingState(Mathf.Max(Mathf.Abs(Mathf.FloorToInt(local.x / chunkSize) - _centerX),
                Mathf.Abs(Mathf.FloorToInt(local.z / chunkSize) - _centerZ)));
        }

        /// <summary>True once the player's chunk is known (StateAt answers real rings).</summary>
        public bool _HasCenter()
        {
            return _centerX != int.MinValue;
        }

        /// <summary>Checks up to <paramref name="max"/> entities against the chunk state at their position.</summary>
        public void _CullEntities(int max)
        {
            if (entities == null || entities.Length == 0) return;
            int n = Mathf.Min(max, entities.Length);
            for (int k = 0; k < n; k++)
            {
                if (_entityNext >= entities.Length) _entityNext = 0;
                ChunkEntity e = entities[_entityNext++];
                if (e == null || !e.gameObject.activeInHierarchy) continue;
                byte s = StateAt(e.transform.position);
                if (e.ring != s) e._SetRing(s);
            }
        }

        /// <summary>World-space centre of chunk <paramref name="index"/> at the root's height.</summary>
        public Vector3 ChunkCenter(int index)
        {
            int x = index % chunksX;
            int z = index / chunksX;
            return transform.position + new Vector3((x + 0.5f) * chunkSize, 0f, (z + 0.5f) * chunkSize);
        }

        /// <summary>Switches on up to <paramref name="max"/> queued parts of chunks that are on. Returns how many.</summary>
        public int _ProcessParts(int max)
        {
            int applied = 0;
            while (_partCount > 0 && applied < max)
            {
                int p = _partQueue[_partHead];
                _partHead = (_partHead + 1) % _partQueue.Length;
                _partCount--;
                _partQueued[p] = false;
                GameObject part = chunkParts[p];
                // Its chunk may have gone off since.
                if (part == null || part.activeSelf || !part.transform.parent.gameObject.activeSelf) continue;
                part.SetActive(true);
                applied++;
            }
            return applied;
        }

        private void _ProcessAll(byte minState)
        {
            // Applies queued chunks that should be at least minState now; the others stay queued for Update.
            int n = _count;
            for (int k = 0; k < n; k++)
            {
                int i = _queue[_head];
                _head = (_head + 1) % _queue.Length;
                _count--;
                byte want = Wanted(i);
                if (want >= minState)
                {
                    _queued[i] = false;
                    if (want != state[i]) Apply(i, want);
                }
                else
                {
                    _queue[(_head + _count) % _queue.Length] = i;
                    _count++;
                }
            }
        }

        private Vector3 TargetPosition()
        {
            if (target != null) return target.position;
            VRCPlayerApi player = Networking.LocalPlayer;
            return Utilities.IsValid(player) ? player.GetPosition() : transform.position;
        }

        private void Enqueue(int x, int z)
        {
            if (x < 0 || z < 0 || x >= chunksX || z >= chunksZ) return;
            int i = z * chunksX + x;
            // With Grid Blocks every chunk streams: a downloaded layout may fill one that was empty at bake.
            if (_queued[i] || (chunkRoots[i] == null && !_hasGrid)) return;
            _queued[i] = true;
            _queue[(_head + _count) % _queue.Length] = i;
            _count++;
        }

        private byte Wanted(int i)
        {
            return RingState(Mathf.Max(Mathf.Abs(i % chunksX - _centerX), Mathf.Abs(i / chunksX - _centerZ)));
        }

        private byte RingState(int ring)
        {
            if (ring <= _nearRings) return StateNear;
            if (ring <= _midRings) return StateMid;
            return StateOff;
        }

        private void Apply(int i, byte want)
        {
            byte was = state[i];
            state[i] = want;
            if (want == StateOff)
            {
                if (chunkRoots[i] != null) chunkRoots[i].gameObject.SetActive(false);
                // Parts back off while the root is inactive (free), so the next switch-on spreads again.
                if (partStart != null)
                    for (int k = partStart[i]; k < partStart[i + 1]; k++)
                        if (chunkParts[k] != null) chunkParts[k].SetActive(false);
                int p = _activePos[i];
                _activeCount--;
                _active[p] = _active[_activeCount];
                _activePos[_active[p]] = p;
                _blocksDirty = true;
                return;
            }
            if (was == StateOff)
            {
                if (chunkRoots[i] != null) chunkRoots[i].gameObject.SetActive(true);
                if (partStart != null)
                    for (int p = partStart[i]; p < partStart[i + 1]; p++)
                    {
                        if (_partQueued[p]) continue;
                        _partQueued[p] = true;
                        _partQueue[(_partHead + _partCount) % _partQueue.Length] = p;
                        _partCount++;
                    }
                _activePos[i] = _activeCount;
                _active[_activeCount] = i;
                _activeCount++;
                if (cullClass != null) cullClass[i] = CullCast; // drawn until the next culling update says otherwise
                DecodeChunk(i);
                _blocksDirty = true;
            }
            if (colliderStart == null || colliderStart.Length <= i + 1) return;
            // The player's own chunk at once (a teleport must land on its floor); the others spread over frames.
            if (i % chunksX == _centerX && i / chunksX == _centerZ)
            {
                bool on = want == StateNear;
                for (int c = colliderStart[i]; c < colliderStart[i + 1]; c++)
                    if (chunkColliders[c] != null) chunkColliders[c].enabled = on;
                return;
            }
            if (_colQueued[i] || colliderStart[i] == colliderStart[i + 1]) return;
            _colQueued[i] = true;
            _colQueue[(_colHead + _colCount) % _colQueue.Length] = i;
            _colCount++;
        }

        /// <summary>
        /// Sets up to <paramref name="max"/> queued chunk colliders to their chunk's state (on when near). Udon pays
        /// per collider, so a chunk with hundreds of them takes a few frames instead of one long one.
        /// </summary>
        public void _SyncColliders(int max)
        {
            while (max > 0)
            {
                if (_colChunk < 0)
                {
                    if (_colCount == 0) return;
                    _colChunk = _colQueue[_colHead];
                    _colHead = (_colHead + 1) % _colQueue.Length;
                    _colCount--;
                    _colQueued[_colChunk] = false;
                    _colNext = colliderStart[_colChunk];
                }
                bool on = state[_colChunk] == StateNear;
                int end = colliderStart[_colChunk + 1];
                if (end - _colNext > max) end = _colNext + max;
                max -= end - _colNext;
                for (; _colNext < end; _colNext++)
                    if (chunkColliders[_colNext] != null) chunkColliders[_colNext].enabled = on;
                if (_colNext >= colliderStart[_colChunk + 1]) _colChunk = -1;
            }
        }
    }
}
