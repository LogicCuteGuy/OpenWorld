using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Turns instances of <see cref="OpenWorldSettings.gridPrefabs"/> into per-region grid data (layout in
    /// <see cref="Udon.OpenWorld._SetGridRegion"/>): each instance snaps to the nearest cell corner (chunk size / 64),
    /// yaw to 22.5° steps, height to a layer's steps above its base (Snap Y) or above the floor under the cell (Snap Y
    /// to terrain/floor: a downward raycast from the layer's base onto its Floor Mask, ignoring the Grid Blocks that
    /// may go on that layer). Instances go bottom to top onto the first of their prefab's layers where they fit
    /// (height in range, a floor, every footprint cell free). Off-grid, tilted or scaled instances are snapped with a
    /// warning; ones that fit no layer, or lie outside the grid, are dropped with a warning.
    /// Called by <see cref="BlockBaker.Bake"/>, which owns the Block types the grid prefabs are drawn with.
    /// </summary>
    public static class GridBaker
    {
        public const int Width = 2048;
        private const float Tolerance = 0.01f;
        private const int Cells = Udon.OpenWorld.GridCells;
        private const int Layers = Udon.OpenWorld.GridLayerCount;

        private sealed class CellPlane
        {
            public readonly int[] prefab = new int[Cells * Cells]; // grid prefab + 1, 0 = empty
            public readonly byte[] yaw = new byte[Cells * Cells];
            public readonly byte[] height = new byte[Cells * Cells];
        }

        /// <summary>The 5 layers from the settings, missing ones filled with defaults.</summary>
        public static GridLayer[] LayersOf(OpenWorldSettings cfg)
        {
            GridLayer[] defaults = GridLayer.Defaults();
            var result = new GridLayer[Layers];
            for (int l = 0; l < Layers; l++)
                result[l] = cfg.gridLayers != null && l < cfg.gridLayers.Length && cfg.gridLayers[l] != null ? cfg.gridLayers[l] : defaults[l];
            return result;
        }

        /// <summary>The layers packed as in <see cref="Udon.OpenWorld.gridPrefabLayers"/>, in the order they are tried.</summary>
        public static List<int> LayerOrder(int packed)
        {
            int first = packed & 7;
            var order = new List<int> { first };
            for (int l = 0; l < Layers; l++)
                if (l != first && (packed >> 3 & (1 << l)) != 0) order.Add(l);
            return order;
        }

        /// <summary>
        /// Footprint cells relative to the anchor cell (min x, min z, size x, size z) for a footprint packed as in
        /// <see cref="Udon.OpenWorld.gridPrefabFootprint"/> at yaw step <paramref name="yaw"/>; the same rule as
        /// OpenWorld.GridFootprint.
        /// </summary>
        public static RectInt Footprint(int packed, int yaw)
        {
            int w = packed & 15;
            int d = packed >> 4 & 15;
            if (w <= 1 && d <= 1) return new RectInt(0, 0, 1, 1); // the anchor's cell at any yaw (walls meeting at a corner)
            switch ((yaw + 2) / 4 % 4) // nearest 90°; Unity's +yaw turns local +X toward world -Z
            {
                case 1: return new RectInt(0, -w, d, w);
                case 2: return new RectInt(-w, -d, w, d);
                case 3: return new RectInt(-d, 0, d, w);
                default: return new RectInt(0, 0, w, d);
            }
        }

        /// <summary>
        /// Bakes <paramref name="instances"/> (grid prefab index from <paramref name="prefabOf"/>, settings entry per
        /// index in <paramref name="entries"/>) into world.gridRegionData and the layer and prefab tables. Returns the
        /// instances kept.
        /// </summary>
        internal static int Bake(Udon.OpenWorld world, OpenWorldSettings cfg, List<GameObject> instances,
            Dictionary<GameObject, int> prefabOf, List<GridPrefab> entries)
        {
            GridLayer[] layers = LayersOf(cfg);
            world.gridLayerBase = new float[Layers];
            world.gridLayerStep = new float[Layers];
            for (int l = 0; l < Layers; l++)
            {
                world.gridLayerBase[l] = layers[l].baseY;
                world.gridLayerStep[l] = Mathf.Max(1e-3f, layers[l].step);
            }
            int floorBits = 0;
            for (int l = 0; l < Layers; l++)
                if (layers[l].snapToFloor) floorBits |= 1 << l;
            world.gridFloorLayers = floorBits;
            world.gridPrefabLayers = new int[entries.Count];
            world.gridPrefabFootprint = new int[entries.Count];
            var order = new List<int>[entries.Count];
            for (int p = 0; p < entries.Count; p++)
            {
                int first = Mathf.Clamp(entries[p].layer, 0, Layers - 1);
                world.gridPrefabLayers[p] = first | (entries[p].alsoOn & ((1 << Layers) - 1) & ~(1 << first)) << 3;
                order[p] = LayerOrder(world.gridPrefabLayers[p]);
                world.gridPrefabFootprint[p] = Mathf.Clamp(entries[p].footprint.x, 1, 15) | Mathf.Clamp(entries[p].footprint.y, 1, 15) << 4;
            }

            int regions = world.RegionsX() * world.RegionsZ();
            world.gridRegionData = new Texture2D[regions];
            if (instances.Count == 0) return 0;

            float cell = world.chunkSize / Cells;
            Vector3 o = world.transform.position;
            var planes = new Dictionary<(int c, int l), CellPlane>();
            var floors = new Dictionary<(int c, int l), short[]>();
            // Per layer: colliders of the Grid Blocks that may go on it, which its floor raycast must not land on.
            var own = new HashSet<Collider>[Layers];
            for (int l = 0; l < Layers; l++) own[l] = new HashSet<Collider>();
            foreach (GameObject inst in instances)
                foreach (int l in order[prefabOf[inst]])
                    own[l].UnionWith(inst.GetComponentsInChildren<Collider>(true));
            Physics.SyncTransforms();
            // Cells taken per layer (global cell x, z), footprints included; may run past the chunk and the grid.
            var taken = new HashSet<(int x, int z, int l)>();
            var anchors = new HashSet<(int x, int z, int l)>();

            int kept = 0;
            // Bottom to top (stable), so stacked instances of one prefab fill its layers in order.
            foreach (GameObject inst in instances.OrderBy(i => i.transform.position.y))
            {
                int p = prefabOf[inst];
                GameObject prefab = entries[p].prefab;
                Transform tr = inst.transform;
                Vector3 local = tr.position - o;
                int gx = Mathf.RoundToInt(local.x / cell);
                int gz = Mathf.RoundToInt(local.z / cell);
                if (Mathf.Abs(local.x - gx * cell) > Tolerance || Mathf.Abs(local.z - gz * cell) > Tolerance)
                    Debug.LogWarning("[OpenWorld] Grid Block " + inst.name + " is off the " + cell + " m grid; snapped.", inst);
                int cx = FloorDiv(gx, Cells);
                int cz = FloorDiv(gz, Cells);
                if (cx < 0 || cz < 0 || cx >= world.chunksX || cz >= world.chunksZ)
                {
                    Debug.LogWarning("[OpenWorld] Grid Block " + inst.name + " is outside the grid; left out.", inst);
                    continue;
                }
                int c = cz * world.chunksX + cx;
                int i = gx - cx * Cells + (gz - cz * Cells) * Cells;

                int yaw = ((Mathf.RoundToInt(tr.eulerAngles.y / Udon.OpenWorld.GridYawStep) % 16) + 16) % 16;
                Quaternion snapped = Quaternion.Euler(0f, yaw * Udon.OpenWorld.GridYawStep, 0f) * prefab.transform.rotation;
                if (Quaternion.Angle(tr.rotation, snapped) > 0.5f)
                    Debug.LogWarning("[OpenWorld] Grid Block " + inst.name + " is rotated off the 22.5° yaw steps; snapped.", inst);
                if ((tr.lossyScale - prefab.transform.localScale).sqrMagnitude > 1e-6f)
                    Debug.LogWarning("[OpenWorld] Grid Block " + inst.name + " is scaled; Grid Blocks use the prefab's scale.", inst);
                RectInt foot = Footprint(world.gridPrefabFootprint[p], yaw);

                string why = null;
                foreach (int l in order[p])
                {
                    float baseY = o.y + layers[l].baseY;
                    if (layers[l].snapToFloor)
                    {
                        short h = Floor(world, layers[l], own[l], floors, c, l)[i];
                        if (h == short.MinValue)
                        {
                            why = why ?? "has no floor under it (layer " + l + " Floor Mask)";
                            continue;
                        }
                        baseY = o.y + h * 0.01f;
                    }
                    float step = world.gridLayerStep[l];
                    float steps = (tr.position.y - baseY) / step;
                    int hs = Mathf.RoundToInt(steps);
                    if (hs < 0 || hs > 255)
                    {
                        why = why ?? "is " + (tr.position.y - baseY) + " m above layer " + l + "'s base, outside 0-255 steps of " + step + " m";
                        continue;
                    }
                    bool free = !anchors.Contains((gx, gz, l)); // the plane holds one Grid Block per cell
                    for (int x = foot.xMin; x < foot.xMax && free; x++)
                    for (int z = foot.yMin; z < foot.yMax && free; z++)
                        free = !taken.Contains((gx + x, gz + z, l));
                    if (!free)
                    {
                        why = why ?? "shares a cell of layer " + l + " with another";
                        continue;
                    }
                    if (Mathf.Abs(steps - hs) * step > Tolerance)
                        Debug.LogWarning("[OpenWorld] Grid Block " + inst.name + " is between height steps; snapped.", inst);
                    for (int x = foot.xMin; x < foot.xMax; x++)
                    for (int z = foot.yMin; z < foot.yMax; z++)
                        taken.Add((gx + x, gz + z, l));
                    anchors.Add((gx, gz, l));
                    if (!planes.TryGetValue((c, l), out CellPlane plane))
                    {
                        plane = new CellPlane();
                        planes[(c, l)] = plane;
                    }
                    plane.prefab[i] = p + 1;
                    plane.yaw[i] = (byte)yaw;
                    plane.height[i] = (byte)hs;
                    kept++;
                    why = null;
                    break;
                }
                if (why != null)
                    Debug.LogWarning("[OpenWorld] Grid Block " + inst.name + " " + why + (order[p].Count > 1 ? " (no other layer fits either)" : "") + "; left out.", inst);
            }

            for (int r = 0; r < regions; r++)
            {
                Texture2D tex = Encode(world, r, planes, floors, floorBits);
                if (tex == null) continue;
                int rx = r % world.RegionsX();
                int rz = r / world.RegionsX();
                tex.name = "GridRegion_" + rx + "_" + rz;
                world.gridRegionData[r] = BlockBaker.SaveAsset(world, tex, tex.name + ".asset");
            }
            return kept;
        }

        /// <summary>Floor heights (cm above the world root, short.MinValue = none) at every cell corner of chunk c, layer l.</summary>
        private static short[] Floor(Udon.OpenWorld world, GridLayer layer, HashSet<Collider> ignore,
            Dictionary<(int c, int l), short[]> floors, int c, int l)
        {
            if (floors.TryGetValue((c, l), out short[] f)) return f;
            f = new short[Cells * Cells];
            float cell = world.chunkSize / Cells;
            Vector3 o = world.transform.position;
            float ox = o.x + c % world.chunksX * world.chunkSize;
            float oz = o.z + c / world.chunksX * world.chunkSize;
            for (int i = 0; i < f.Length; i++)
            {
                var from = new Vector3(ox + i % Cells * cell, o.y + layer.baseY, oz + i / Cells * cell);
                float best = float.MaxValue;
                foreach (RaycastHit hit in Physics.RaycastAll(from, Vector3.down, float.PositiveInfinity, layer.floorMask, QueryTriggerInteraction.Ignore))
                    if (hit.distance < best && !ignore.Contains(hit.collider)) best = hit.distance;
                f[i] = best == float.MaxValue ? short.MinValue
                    : (short)Mathf.Clamp(Mathf.RoundToInt((from.y - best - o.y) * 100f), short.MinValue + 1, short.MaxValue);
            }
            floors[(c, l)] = f;
            return f;
        }

        /// <summary>Region r's texture (null when it holds no Grid Block).</summary>
        private static Texture2D Encode(Udon.OpenWorld world, int r, Dictionary<(int c, int l), CellPlane> planes,
            Dictionary<(int c, int l), short[]> floors, int floorBits)
        {
            int rc = Mathf.Max(1, world.regionChunks);
            int rx = r % world.RegionsX();
            int rz = r / world.RegionsX();
            int slots = rc * rc;
            var px = new List<Color32>
            {
                IntTexel(Udon.OpenWorld.GridMagic),
                new Color32(Cells, Layers, (byte)floorBits, (byte)rc),
            };
            for (int s = 0; s < slots * 2; s++) px.Add(default);
            var chunkOf = new int[slots];
            var palettes = new List<int>[slots];
            bool any = false;

            // Palettes first (right after the header, so their 16-bit offsets stay small).
            for (int s = 0; s < slots; s++)
            {
                int cx = rx * rc + s % rc;
                int cz = rz * rc + s / rc;
                chunkOf[s] = cx < world.chunksX && cz < world.chunksZ ? cz * world.chunksX + cx : -1;
                if (chunkOf[s] < 0) continue;
                var pal = new List<int>();
                for (int l = 0; l < Layers; l++)
                {
                    if (!planes.TryGetValue((chunkOf[s], l), out CellPlane plane)) continue;
                    for (int i = 0; i < plane.prefab.Length; i++)
                    {
                        int p = plane.prefab[i] - 1;
                        if (p < 0 || pal.Contains(p)) continue;
                        if (pal.Count == 255) throw new System.InvalidOperationException("Chunk " + chunkOf[s] + " uses more than 255 grid prefabs.");
                        pal.Add(p);
                    }
                }
                if (pal.Count == 0) continue;
                any = true;
                palettes[s] = pal;
                px[Udon.OpenWorld.GridHeader + s * 2 + 1] = new Color32((byte)px.Count, (byte)(px.Count >> 8), (byte)pal.Count, 0);
                foreach (int p in pal) px.Add(new Color32((byte)p, (byte)(p >> 8), 0, 0));
            }
            if (!any) return null;

            for (int s = 0; s < slots; s++)
            {
                if (palettes[s] == null) continue;
                int c = chunkOf[s];
                int mask = 0;
                for (int l = 0; l < Layers; l++)
                    if (planes.ContainsKey((c, l))) mask |= 1 << l;
                int at = px.Count;
                px[Udon.OpenWorld.GridHeader + s * 2] = new Color32((byte)at, (byte)(at >> 8), (byte)(at >> 16), (byte)mask);
                for (int l = 0; l < Layers; l++)
                {
                    if ((mask & (1 << l)) == 0) continue;
                    CellPlane plane = planes[(c, l)];
                    for (int i = 0; i < plane.prefab.Length; i++)
                    {
                        int p = plane.prefab[i] - 1;
                        px.Add(p < 0 ? default : new Color32((byte)(palettes[s].IndexOf(p) + 1), plane.yaw[i], plane.height[i], 0));
                    }
                }
                for (int l = 0; l < Layers; l++)
                {
                    if ((mask & floorBits & (1 << l)) == 0) continue;
                    foreach (short h in floors[(c, l)])
                        px.Add(new Color32((byte)h, (byte)(h >> 8), 0, 0));
                }
            }

            int height = (px.Count + Width - 1) / Width;
            if (height > StreamData.Editor.StreamExporter.MaxSize)
                throw new System.InvalidOperationException("Grid region " + rx + "_" + rz + " needs more than " + Width + " x " + StreamData.Editor.StreamExporter.MaxSize + " texels.");
            while (px.Count < Width * height) px.Add(default);
            var tex = new Texture2D(Width, height, TextureFormat.RGBA32, false, true)
            {
                filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            tex.SetPixels32(px.ToArray());
            tex.Apply(false, false); // stays readable: OpenWorld reads it with GetPixels32
            return tex;
        }

        private static int FloorDiv(int a, int b) => a >= 0 ? a / b : (a - b + 1) / b;

        private static Color32 IntTexel(int v) => new Color32((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24));
    }
}
