using UnityEngine;

namespace LogicCuteGuy.OpenWorld
{
    /// <summary>
    /// Editor-side settings of the OpenWorld on the same GameObject: bake inputs and gizmos. Nothing
    /// here is read at runtime; builds and Play mode remove this component (the OpenWorld keeps only what it streams).
    /// Added automatically when a OpenWorld is selected.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("OpenWorld/OpenWorld Settings")]
    public class OpenWorldSettings : MonoBehaviour
    {
        [Header("Mask")]
        [Tooltip("Only objects on these layers are sorted into chunks; the others stay always active. OpenWorld Area components in the scene limit it to their boxes as well.")]
        public LayerMask chunkLayers = ~0;
        [Tooltip("Scene objects outside this world whose content is chunked too. They stay where they are in the edit scene; builds and Play mode move their content into the chunks.")]
        public GameObject[] contentRoots = new GameObject[0];

        [Header("Blocks")]
        [Tooltip("Prefabs whose instances under this world are drawn as GPU-instanced Blocks (baked by Assign To Chunks). Instances without colliders are left out of the build; ones with colliders keep only their colliders. Terrain tree prototypes are added here.")]
        public GameObject[] blockPrefabs = new GameObject[0];

        [Header("Grid Blocks")]
        [Tooltip("The 5 grid layers (index 0-4). Each chunk holds 64 x 64 cells per layer, one Grid Block per cell.")]
        public GridLayer[] gridLayers = GridLayer.Defaults();
        [Tooltip("Prefabs placed on the grid: their instances snap to cell corners (chunk size / 64), yaw in 22.5° steps, and are stored per region (grid_x_z) instead of as free Blocks.")]
        public GridPrefab[] gridPrefabs = new GridPrefab[0];

        [Header("Impostors")]
        [Tooltip("Chunk impostors (shown just outside the mid rings): capture directions per side of the hemi-octahedron. More = smoother turning.")]
        public int impostorFrames = 8;
        [Tooltip("Chunk impostors: pixels per frame. Tile = Frames x Frame Size; memory grows with its square.")]
        public int impostorFrameSize = 32;
        [Tooltip("Chunks per side of a block. Beyond the merge ring a whole block is drawn as one impostor.")]
        public int impostorBlockChunks = 4;
        [Tooltip("Blocks (counted from the player's block) that still use chunk impostors. Merge Rings x Block Chunks + 1 must exceed the mid rings.")]
        public int impostorMergeRings = 2;
        public int blockImpostorFrames = 8;
        public int blockImpostorFrameSize = 64;

        [Header("Build")]
        [Tooltip("Before every VRChat build: Assign To Chunks (re-reads terrain trees), Bake Impostors, then saves the scene.")]
        public bool bakeOnBuild = true;
        [Tooltip("Builds and Play mode drop normal, metallic/specular, occlusion, height and detail maps from every material in the scene and render it flat: Metallic and Smoothness 0, Specular Highlights and Reflections off (on copies; your materials keep them), so those textures stay out of the world and shaders run their cheapest variants.")]
        public bool stripDetailMaps;
        [Tooltip("Builds and Play mode turn static batching off: the world no longer carries a combined copy of every static mesh (a much smaller download) but draws each object on its own (more draw calls).")]
        public bool noStaticBatching;
        [Tooltip("Builds and Play mode keep static batching but leave out every mesh at least this many renderers share (0 = off): each of those is shipped once instead of once per copy in the combined meshes. Turn on GPU Instancing on their materials to keep their draw calls low.")]
        [Min(0)] public int unbatchRepeatedMeshes;

        [Header("Gizmos")]
        [Tooltip("Box around each chunk's content (in Play mode coloured by ring: green near, yellow mid, grey off).")]
        public bool showChunkBoxes = true;
        [Tooltip("Label per chunk: name, Blocks, terrain trees, colliders. Only while the world is selected.")]
        public bool showChunkDetails = true;
        [Tooltip("Labels are drawn for chunks closer than this to the Scene view camera.")]
        public float detailsDistance = 200f;
        [Tooltip("Minecraft F3+G style borders around the chunk the camera is in: yellow wall grid, blue lines every chunk size in height, red corners of the neighbour chunks.")]
        public bool showChunkBorders = true;

        // Baked by Bake Impostors: one mesh + material per impostor page, placed under the world in builds and Play mode.
        [HideInInspector] public Mesh[] impostorPageMeshes;
        [HideInInspector] public Material[] impostorPageMaterials;

        // Baked by Assign To Chunks: prefab instances that became Blocks (their tags are restored on the next bake).
        [HideInInspector] public GameObject[] blockSourceRoots;
        // Recorded in the edit scene before Play and builds (PrefabSources): outermost prefab instances under the world
        // and its content roots, and the prefab each comes from. The scene copies there have lost their prefab links.
        [HideInInspector] public GameObject[] prefabInstances;
        [HideInInspector] public GameObject[] prefabSources;
    }

    [System.Serializable]
    public class GridLayer
    {
        public string name;
        [Tooltip("Off = Snap Y: Y = Base Y + step x n. On = Snap Y to terrain/floor: Y = floor + step x n, the floor found by a downward raycast from Base Y at bake.")]
        public bool snapToFloor;
        [Tooltip("Metres above the OpenWorld root. Snap Y: height of step 0. Floor: where the floor raycast starts (just under the ceiling of the storey).")]
        public float baseY;
        [Tooltip("Height step in metres (0-255 steps).")]
        public float step = 0.25f;
        [Tooltip("Floor: colliders the raycast can land on.")]
        public LayerMask floorMask = ~0;

        public static GridLayer[] Defaults() => new[]
        {
            new GridLayer { name = "Ground", snapToFloor = true, baseY = 500f },
            new GridLayer { name = "Ground Decoration", snapToFloor = true, baseY = 500f },
            new GridLayer { name = "Underground", baseY = -32f },
            new GridLayer { name = "Building", baseY = 0f },
            new GridLayer { name = "Roof", baseY = 0f },
        };
    }

    [System.Serializable]
    public class GridPrefab
    {
        public GameObject prefab;
        [Tooltip("Grid layer 0-4 its instances go on first.")]
        public int layer;
        [Tooltip("Further layers it may go on, tried in order when the first doesn't fit (cell taken, height out of range, no floor), e.g. walls stacked on two storeys. Instances are placed bottom to top.")]
        [GridLayers] public int alsoOn;
        [Tooltip("Cells it covers (1-15 each way) from its pivot toward its local +X and +Z; turns with the nearest 90° of its yaw (1 x 1 = just the anchor cell, at any yaw). No other Grid Block of the layer may take them.")]
        public Vector2Int footprint = Vector2Int.one;
    }

    /// <summary>Draws an int as a mask of the 5 grid layers, named after the settings' layers.</summary>
    public class GridLayersAttribute : PropertyAttribute { }
}
