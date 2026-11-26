# OpenWorld — Design

Last updated: 2026-10-27 · Status: draft v0.1

## 1. Goals

| Goal | How |
|---|---|
| Small world download | Ship meshes and low-res fallbacks only. Stream big data (textures, lightmaps, impostors, placement) from the web after load. No baked occlusion data. |
| High FPS, no lag spikes | Only nearby chunks are active. Far chunks are one impostor each. Chunk activation is time-sliced (max K chunks per frame). |
| GPU over Udon | Udon is slow, so heavy per-object work goes to shaders: instancing from data textures, impostor frame picking, data decoding. |
| Easy authoring | Place normal prefabs in the scene like normal Unity, then click **Bake**. It can be a bit fussy (strict rules, validation), but it's one button. |

Non-goals: baked occlusion culling, per-object LOD chains, Minecraft-style cube mining.

## 2. Decisions so far

| # | Decision | Answer |
|---|---|---|
| D1 | Platform | **PC + Quest.** Every GPU feature needs a Quest-safe path: no geometry shaders, no compute; vertex texture fetch is OK. |
| D2 | World style | **Both:** normal models on a grid, plus optional voxel terrain. Voxel terrain reuses our own `com.logiccuteguy.digholeit` instead of a new mesher. |
| D3 | Runtime edit | **Both modes, per-world toggle:** Static (no edits; block entities still keep synced state) or Editable (players place, move and remove normal props on the grid, synced). No Minecraft cube mining. |
| D4 | Impostors | **Our own octahedral impostor bake and shader.** Amplify Impostors is reference only (its source can't be redistributed). Impostor atlases can be streamed. |
| D5 | Hosting | **Both:** GitHub Pages (`*.github.io`, trusted for both strings and images) by default, plus an optional custom host (players must enable Allow Untrusted URLs). |
| D6 | Scale | **~1 km²:** 32 m chunks, 32×32 grid. |
| D7 | First milestone | **Chunk streaming + impostors.** |
| D8 | Package name | **OpenWorld** (`com.logiccuteguy.openworld`). |
| D9 | Test scene | A **new clean test scene**, separate from production scenes. |
| D10 | Lighting | **All modes, chosen per region:** Baked (lightmap; a low-res copy ships, full-res streams in), Probes (light probes + a few realtime lights, no lightmap), or Mixed. |
| D11 | Compiler | **Stock UdonSharp** from the VRChat Worlds SDK (changed 2026-11-02; was LCGUdonSharp). |

## 3. Space layout

```
World (~1024 m)
└─ Region  256 m  = 8×8 chunks   ← unit of network download (one image set per region)
   └─ Chunk 32 m                 ← unit of load/unload and draw batching
      └─ Cell 1 m (optional snap grid for placement / runtime edit)
```

The region exists because of the VRChat download rate limit (section 7): we can't download per chunk.

## 4. Content model (Minecraft-inspired)

| Type | What it is | Has GameObject? | Rendered by | Example |
|---|---|---|---|---|
| **Block** | Static placed object: `(typeId, position, rotation, scale, variant)`. Data only. | No | GPU instancing from a data texture, one draw per (chunk, type) | Tables, trees, walls, rocks |
| **Block Entity** | Block + state + behaviour | Pooled, bound only while its chunk is near | Same as Block when idle; pooled object when active | Door, chest, light switch, chair (station) |
| **Entity** | Free-moving dynamic thing | Pooled, owner-synced | Normal renderer, culled by chunk ring | NPC, pickup, vehicle |
| **Terrain** (optional) | Voxel/SDF terrain per chunk | Per chunk | DigHoleIt mesher | Diggable ground |

Block entity state is stored in packed arrays on a **per-region synced manager**, not as one UdonBehaviour per object. This keeps the UdonBehaviour count and sync traffic small.

> **M6 as built:** Block Entities are normal GameObjects in their chunk (streamed with it, no pooling or instanced idle state yet); `ChunkRegionState` holds a synced `byte[]` per region, owner-authoritative with `[NetworkCallable]` requests from other players.

> **M7 as built:** `ChunkEntity` (Continuous sync, owner simulates in the near rings, asleep entities are taken over by a nearby player) culled by `OpenWorld.StateAt` round robin (body hidden outside the rings); pooled through `ChunkEntityPool` over a VRC Object Pool.

> **M8 as built:** Editable worlds get a `ChunkRegionEdits` per region (synced removed-index list + fixed add slots, owner-authoritative); OpenWorld hides removed Blocks with a zero matrix and draws added ones in the same instanced runs. Placement is not edited in a texture/CRT as sketched in section 6; the matrices are patched in Udon.

> **M9 as built:** Terrain is not meshed per OpenWorld chunk: DigHoleIt keeps its own zones, chunks, sync and mesher. An optional `ChunkTerrain` streams them with the rings (colliders near only, details inside the mid rings, meshes always, because of the terrain hole); Terrains and Dig Zones stay out of chunk roots.

> **M10 as built:** `WorldValidator` + Validation window check the section 10 budgets on the busiest active window (all chunks in view, Blocks instanced) per platform and report rule errors; a VRChat build stops on errors. The budgets are still the starting values: no Quest device profiling yet.

## 5. Distance rings (replaces LOD + occlusion)

Rings are counted in chunks from the player's chunk:

| Ring | Distance | Content |
|---|---|---|
| R0 Near | 0–1 | Full meshes, colliders, block entities bound, entities simulated |
| R1 Mid | 2–3 | Full meshes, **no colliders, no behaviours**, cheaper shader variant |
| R2 Far | 4+ | **One impostor card per chunk** (the whole chunk baked as one hemi-octahedral impostor, 8×8 × 32 px) |
| R2b Farther | block ring > merge (default 2 blocks ≈ 290 m) | **One impostor per 4×4-chunk block** (8×8 × 64 px) |
| R3 Horizon | outside the world | Skybox / horizon card |

- That is one detail step per chunk, not an LOD chain per object.
- Culling: ring on/off; normal renderers use Unity's own frustum + shadow-distance culling; Blocks are culled per chunk in Udon against the player's screen camera (view / shadow distance / sun-swept shadow); impostor pages are grid squares so Unity culls whole pages. No occlusion bake.
- Interiors (like the cafe): optional hand-placed **visibility groups**. Entering a room hides the outside groups. Cheap, and no bake.
- Ring sizes are per-platform settings (smaller on Quest).

## 6. GPU work in VRChat

Udon has **no ComputeShader**. Available tools:

- **Shaders + data textures**: vertex texture fetch for per-instance transforms (works on Quest).
- **CustomRenderTexture** and **`VRCGraphics.Blit`**: GPU passes that decode, unpack or generate data.
- **`VRCAsyncGPUReadback`**: brings GPU results back to Udon when needed (e.g. ground heights).
- Material **GPU Instancing** + `MaterialPropertyBlock`.

### Instance-by-texture renderer (core trick)

For each block type we ship **one mesh holding N copies** of the model (N up to e.g. 64–256, within vertex limits). Each copy's vertices carry `copyIndex` in a UV channel. The vertex shader:

1. Reads row `copyIndex` of the chunk's **placement texture** (RGBAHalf/RGBA32: position, rotation quaternion, scale/variant).
2. Transforms the vertex, or collapses it to a degenerate point if the slot is empty.

Results:

- One draw per (chunk, type), no GameObject per object.
- Placement can be **downloaded as a PNG** or edited at runtime by writing one pixel (a Blit into a CRT). This is the base for runtime edit.
- Distance fade and wind can run in the same shader.

> **Resolved at M4:** `VRCGraphics.DrawMeshInstanced` is exposed to Udon, so Blocks use it with the user's own instancing materials; the N-copy mesh above is not built. Placement still comes from a data texture (matrices), which M5 can stream.

## 7. Network streaming

### Hard limits (VRChat SDK 3.10.5)

- String download: **1 per 5 s**. Image download: **1 per 5 s, shared across the whole scene**, queued in random order.
- Images: **max 2048×2048**.
- **VRCUrl can't be built at runtime.** Every URL must exist in the editor, so the Bake step generates a `VRCUrl[]` table: `region_{x}_{y}_{kind}.png` × every region × every kind, for both the primary and the custom host.
- **No runtime mesh/AssetBundle loading.** Real meshes must ship in the world. Extra models can only come as data (placement of shipped meshes), as impostors, or as meshes encoded in textures (limited).
- Downloaded textures must be `Destroy`ed when unloaded. 2048² RGBA ≈ 16 MB VRAM (matters on Quest).

### What streams

| Kind | Format | Per region |
|---|---|---|
| Manifest | JSON string: version, regions, hashes, URL indices | 1 per world |
| Placement | Data PNG (lossless) holding all chunks of the region | 1 |
| Albedo/texture atlas | PNG/JPG 2048² | 0–2 |
| Lightmap | PNG 2048² (RGBM), sampled by our shader on UV2 | 1 |
| Impostor atlas | PNG 2048² (albedo + normal/depth packed) | 1 |

1 km² = 16 regions × ~4 images ≈ 64 images ≈ **~5.5 min for the whole world** at the rate limit. So:

- **Download order = distance to the player** (nearest region first), with lightmap/placement before cosmetics.
- **Ship low-res fallbacks in the world** so it works immediately and when URLs are blocked or offline.
- Pack more into fewer images. The data budget is per request, not per byte.

> **M5 status:** textures stream via `OpenWorldStream` (one entry per texture, nearest first, fallbacks swapped in at build by a scene processor). Confirmed: `LightmapSettings`, `Renderer.lightmapIndex` and `lightmapScaleOffset` are **not** exposed to Udon; `MaterialPropertyBlock.SetTexture` is. **Lightmaps (done):** a per-renderer MPB `unity_Lightmap` override works in Built-in RP; streamed lightmaps are RGBM PNGs decoded by one Blit into a RenderTexture in the platform's lightmap encoding, so the user's own shaders need no change. **Manifest (done):** `manifest.json` = format + placement hash; downloaded first and gates all image requests (offline = zero image requests). **Placement (done):** `blocks.bin` carries the Block layout (24-bit fixed point; raw RGBA32 bytes via the string downloader's `ResultBytes`, see the 2026-10-27 log), so layouts can change after upload without re-uploading the world; optionally the world ships no layout at all. One file for the whole world instead of per region (enough for ~230 k Blocks).

### Grid region format (after Minecraft's Anvil region files)

A second placement format for **grid Blocks**: dense, snapped content (floors, walls, grass, trees). Free-placed Blocks keep the matrix format above, so the two run side by side.

**Model.** Each chunk is **64 × 64 cells × 5 layers**: 0.5 m cells on a 32 m chunk, the same snap as `ChunkEditTool.gridSize`. A layer is a category (ground, underground, decoration, roof…), not a height. A cell holds at most one Block per layer.

| Anvil | Here |
|---|---|
| Region file = 32×32 chunks | **One PNG per region** (8×8 chunks, `region_{x}_{z}_grid.png`), downloaded nearest first |
| Header location table | Per-chunk offset + layer mask; **empty chunks and layers cost 0 pixels** |
| Sections (empty ones skipped) | Layers (empty ones skipped) |
| Palette + packed indices | Per-chunk palette (local index → global type id); cells store the local index |
| Timestamps | Per-region hash in `manifest.json`; only changed regions download again |
| zlib | PNG deflate |

Skipped: NBT, 4 KiB sector padding, compression choice, sub-pixel bit packing (1 cell = 1 pixel keeps the Udon decode cheap).

**Image layout** (a linear pixel buffer, 2048 px wide; all offsets in pixels from the start of the image):

```
header    2 px per chunk (64 chunks)
          px0: RGB = data offset (24 bit), A = layer mask (low 5 bits)
          px1: RG = palette offset (16 bit), B = palette length, A = reserved
palettes  1 px per entry: RG = global type id (16 bit), B = footprint w|d (4+4 bit, cells), A = reserved
cells     per chunk, per present layer in mask order, 64×64 px row-major (x, then z):
          R = palette index (0 = empty)
          G = yaw step (low 4 bits, 22.5°) | flags (high 4 bits: mirror, …)
          B = height step inside the layer
          A = variant
floor     per chunk, per present floor-mode layer (same order), 64×64 px:
          RG = floor height (signed 16 bit, cm, relative to OpenWorld Y), BA = reserved
```

Worst case (every chunk has all 5 layers, all in floor mode): 64 × 10 × 4096 = 2.62 M px ≈ 1024×2561 rows, so the image is 2048 wide (2048×1281), still under the 2048² limit. Sparse regions are much smaller.

**Y.** Each of the 5 layers picks one Y mode in `OpenWorldSettings` (baked into `OpenWorld`):

| Mode | World Y |
|---|---|
| **Snap Y** | layer base + B × layer step (fixed heights: floors of a building, a cave level) |
| **Snap Y to terrain/floor** | floor height at the cell centre + B × layer step (B = 0 sits on the floor) |

**Floor height** = a downward raycast onto colliders (terrain included), done **at export in the editor**, where every chunk is active. At runtime colliders exist only in the near rings, so nothing is cast in Udon; the result is the `floor` plane above.
- The ray for a cell starts at its layer's base Y and goes down. A ground layer gets a high base, so it lands on the topmost surface. An upstairs layer gets a base just under its ceiling, so it lands on that storey's floor and not on the roof.
- The cast uses a per-layer layer mask, so players, triggers and Blocks themselves are ignored.
- No hit = the cell is dropped and Bake warns.
- A layout changed later and re-exported gets new floor heights with it. If the *floor geometry* changes, the world must be re-uploaded, because colliders ship in the world.
- Runtime edits read the baked floor plane, so placing on a floor-mode layer needs no raycast in Udon.

**Multi-cell prefabs.** The palette entry carries the footprint. Only the anchor cell (min x, min z, before rotation) is written; the cells it covers stay empty.

**Runtime.** Download → `VRCAsyncGPUReadback` → `Color32[]` kept per region. When a chunk first streams in, its non-empty cells are turned into matrices and appended to the same instanced runs Blocks use now, so drawing doesn't change. A full chunk is 20 480 cells, too many to scan in Udon in one frame, so the decode is time-sliced (one layer or a cell budget per frame, like chunk changes) and skips layers not in the mask. A full region's `Color32[]` is up to ~10 MB, so it's dropped once all its chunks are decoded and downloaded again only after an unload.

**Runtime edit.** An edit is one cell write (chunk, layer, cell, RGBA), so `ChunkRegionEdits` can sync a short list of changed cells instead of fixed add slots.

**Authoring.** A Block type is marked as grid in `OpenWorldSettings` with its layer. Bake snaps its instances to cells and warns when one is off-grid or two collide in one cell.

**Open:**
- Whether a grid layer can replace `blocks.bin` for a world that has no free Blocks.

> **Grid as built (2026-10-27, bake + export + runtime decode; editor only, not yet in a VRChat build):** `GridBaker` (called from `BlockBaker`), `OpenWorld._SetGridRegion` / `DecodeGrid`, per-region download in `OpenWorldStream`. Differences from the sketch above:
> - File name `grid_{x}_{z}.png`. Two extra texels lead the header: magic `CWG1`, then format (cells, layers, floor-layer bits, region chunks), checked before a download is applied.
> - Anchor = the nearest **cell corner** (multiples of chunk size / 64 from the world root, like Unity's snap grid), not the cell centre; floor heights are sampled there too. Floor planes are written only for chunk layers that have Grid Blocks.
> - Grid prefabs are their own list (`Grid Prefabs`: prefab, layers, footprint); "global type id" = index in it. Their parts are registered as Block types even with no instances, so a streamed layout can place them.
> - The floor raycast ignores the colliders of the layer's own Grid Blocks, but lands on other layers' (decorations on ground tiles).
> - Decode is time-sliced (`_DecodeGrid`): activated chunks queue, one chunk at a time is scanned and built for `Grid Decode Per Frame` work (PC 8192 / Quest 2048; a cell scanned = 1, a Grid Block made = 16). A re-decoded chunk draws its old matrices until the new ones are done. `Start` decodes the near rings in one go. A region's texture is still read whole (`GetPixels32`) on its first chunk.
> - **Several layers per prefab:** a Grid Prefab has a first layer plus `Also On` (a layer mask). Bake places instances bottom to top on the first layer where they fit: height within 0-255 steps, a floor under them, and their cells free. So walls of one prefab stack on two storeys. The world keeps the layers per prefab in `gridPrefabLayers`.
> - **Footprint:** it is per prefab (`Footprint`, 1-15 × 1-15 cells), not in the palette. B of the palette texel stays reserved. The world keeps it in `gridPrefabFootprint`. Cells run from the anchor corner toward the prefab's local +X/+Z and turn with the nearest 90° of its yaw. The default 1×1 is just the anchor cell at any yaw, so walls meeting at a corner both fit. A Grid Block fits when no other one on the layer has the same anchor or covers one of its cells. Only the anchor cell is written to the region data.
> - **Runtime edits** are cell overrides. `ChunkRegionEdits` syncs `gridKey` / `gridValue` (up to `Max Grid Edits Per Region`; a cell changed again reuses its entry). Key = chunk × 20480 + layer × 4096 + cell. Value = `GridOverride` | prefab+1 | yaw | on-floor | height. OpenWorld keeps the overrides per chunk on top of the region data, so they survive a downloaded layout, and re-decodes the chunk (sliced).
>   - Placing: the owner runs `_GridResolve`, which applies the bake's layer, height and footprint rules to the current cells. A floor-mode layer's height is counted from the baked floor plane when the chunk has one; otherwise it is kept above the layer base, unchecked.
>   - Picking: `_PickBlock` also tests the decoded grid matrices of the near chunks (brute force, like baked Blocks). It returns `-(added slots + 1 + key)`, which `_RemoveBlock` / `_MoveBlock` / `BlockMatrix` accept.
>   - `ChunkEditTool.gridPrefab` places Grid Blocks.
> - Not built yet: flags and variant (0), dropping region pixels after decode.
> - With Grid Prefabs every chunk streams, also the ones empty at bake (a downloaded layout may fill them).

## 8. Loading / unloading flow

```
OpenWorld (one UdonBehaviour; streaming lives in the root component)
  every ~0.25 s: player chunk coord changed?
    → compute wanted rings
    → queue activate / deactivate / ring-change jobs, nearest first
  every frame: run at most K jobs (time-sliced, no spikes)
NetworkLoader
  queue of region downloads ordered by distance, respects the 5 s rule,
  writes results into per-region textures, swaps from fallback to streamed
```

Chunk GameObjects are **pooled** and only fed different data textures, never instantiated at runtime.

## 9. Editor workflow

1. Add a **OpenWorld** root to the scene. It draws the grid gizmo and holds the settings: chunk size, rings per platform, hosts.
2. Register block types (prefab → typeId). Place prefabs normally in the scene.
3. **Bake** does all of this:
   - Assigns objects to chunks and converts static ones to Block data.
   - Builds the N-copy meshes and placement textures.
   - Bakes a chunk impostor for every chunk.
   - Bakes lightmaps per region.
   - Exports `Export~/` (manifest + images), ready to push to GitHub Pages.
   - Generates the VRCUrl tables.
   - Builds the low-res fallbacks.
4. A **Validation** window shows per-chunk budgets (tris, draws, materials, texture memory) and errors for anything that breaks the rules.

## 10. Starting budgets (tune after profiling)

| | Quest | PC |
|---|---|---|
| Active rings R0+R1 | 2 | 3 |
| Draw calls visible | < 150 | < 400 |
| Visible tris | < 150k | < 1M |
| Streamed texture VRAM | < 128 MB | < 512 MB |
| Chunk activations per frame (K) | 1 | 2 |

## 11. Risks

- 5 s rate limit makes first full load slow → fallbacks + distance ordering.
- The N-copy mesh costs build size when N is big → keep N per type tuned; check DrawMeshInstanced first.
- Quest VRAM from downloaded 2048² textures → strict unload + Destroy.
- Lightmaps baked per region need matching UV2 atlas layout between Unity bake and runtime shader.
- Amplify license → write our own impostor code. Don't copy Amplify source.
