using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// Sorts the content under a <see cref="Udon.OpenWorld"/> into one child root per chunk ("Chunk_x_z").
    /// The edit scene is never left sorted: <see cref="OpenWorldBuild"/> runs this on the scene copy of builds and
    /// Play mode, and editor tools that need the layout use <see cref="WithTempAssign"/>.
    /// Content = every direct child of the world that is not a chunk root, plus every direct child of the chunk roots,
    /// so running it again re-sorts objects that were moved. An object belongs to the chunk holding the centre of its
    /// renderers' bounds (its position when it has no renderer). Objects outside the grid stay directly under the
    /// world, and so do objects holding Chunk Entities, Terrains or Dig Zones. Empty chunk roots are removed. Terrain trees become Block instances (TerrainTreeBaker). Also bakes each chunk's colliders for streaming. Undoable.
    /// </summary>
    public static class ChunkAssigner
    {
        private const string Prefix = "Chunk_";
        private const string UndoName = "Assign To Chunks";
        private const string SkewHolderName = "Skew_Holder";

        /// <summary>
        /// Set while <see cref="WithTempAssign"/> runs (it puts content items and Block source tags back and removes the
        /// chunk roots itself) and on the scene copies of <see cref="OpenWorldBuild"/>: item moves, chunk roots and
        /// Block source tags then skip the undo stack, which a record per object overflows on scenes with 10k+ objects.
        /// </summary>
        internal static bool Temp;

        private static void Move(Transform item, Transform parent)
        {
            if (IsSkewHolder(item.parent) && item.IsChildOf(parent)) return; // already held by an earlier run
            if (Temp && !Skewed(item)) item.SetParent(parent, true);
            else if (Temp) item.SetParent(SkewHolder(item, parent, false), false);
            else MoveUndoable(item, parent);
        }

        private static void MoveUndoable(Transform item, Transform parent)
        {
            if (!Skewed(item))
            {
                Undo.SetTransformParent(item, parent, UndoName);
                return;
            }
            Vector3 pos = item.localPosition;
            Quaternion rot = item.localRotation;
            Vector3 scale = item.localScale;
            Undo.SetTransformParent(item, SkewHolder(item, parent, true), UndoName);
            Undo.RecordObject(item, UndoName);
            item.localPosition = pos;
            item.localRotation = rot;
            item.localScale = scale;
        }

        /// <summary>
        /// Whether <paramref name="t"/> is sheared by a rotation under a non-uniform scale above it. A position, rotation
        /// and scale can't hold a shear, so moving it out from under those parents would resize it.
        /// </summary>
        private static bool Skewed(Transform t)
        {
            Matrix4x4 now = t.localToWorldMatrix;
            Matrix4x4 trs = Matrix4x4.TRS(t.position, t.rotation, t.lossyScale);
            for (int i = 0; i < 12; i++)
                if (i % 4 != 3 && Mathf.Abs(now[i] - trs[i]) > 1e-4f) return true;
            return false;
        }

        /// <summary>
        /// A copy of the parents above <paramref name="item"/> under <paramref name="parent"/>, up to the first that can
        /// be placed by position, rotation and scale alone. With its local values the item keeps its exact world matrix there.
        /// </summary>
        private static Transform SkewHolder(Transform item, Transform parent, bool undo)
        {
            var chain = new List<Transform>();
            Transform a = item.parent;
            for (; a != null; a = a.parent)
            {
                chain.Add(a);
                if (!Skewed(a)) break;
            }
            Transform holder = parent;
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var go = new GameObject(SkewHolderName);
                if (undo) Undo.RegisterCreatedObjectUndo(go, UndoName);
                Transform h = go.transform;
                h.SetParent(holder, false);
                if (i == chain.Count - 1)
                {
                    h.SetPositionAndRotation(chain[i].position, chain[i].rotation);
                    Vector3 ps = parent.lossyScale;
                    Vector3 s = chain[i].lossyScale;
                    h.localScale = new Vector3(s.x / ps.x, s.y / ps.y, s.z / ps.z);
                }
                else
                {
                    h.localPosition = chain[i].localPosition;
                    h.localRotation = chain[i].localRotation;
                    h.localScale = chain[i].localScale;
                }
                holder = h;
            }
            return holder;
        }

        private static bool IsSkewHolder(Transform t) => t != null && t.name == SkewHolderName;

        /// <summary>Returns how many objects were outside the grid.</summary>
        public static int Assign(Udon.OpenWorld world)
        {
            Transform root = world.transform;
            int count = world.chunksX * world.chunksZ;
            var roots = new Transform[count];
            var oldRoots = new List<Transform>();
            TerrainTreeBaker.Clear(world);
            AssignFar(world);

            foreach (Transform child in root)
            {
                int index = IsGenerated(world, child) ? -1 : ParseIndex(child.name, world);
                if (index < 0) continue;
                oldRoots.Add(child);
                if (roots[index] == null) roots[index] = child;
            }

            List<(Transform item, int chunk)> items = Partition(world, out int outside);
            foreach ((Transform item, int index) in items)
            {
                if (index < 0)
                {
                    if (item.parent != root) Move(item, root);
                    continue;
                }
                if (roots[index] == null) roots[index] = CreateRoot(world, index);
                if (item.parent != roots[index]) Move(item, roots[index]);
            }

            foreach (Transform old in oldRoots)
            {
                // Parts of an earlier run: their items were sorted above (a part is a plain folder).
                var emptyParts = new List<Transform>();
                foreach (Transform c in old)
                    if (IsPart(c) && c.childCount == 0) emptyParts.Add(c);
                foreach (Transform c in emptyParts) Undo.DestroyObjectImmediate(c.gameObject);
                if (old.childCount > 0) continue;
                int index = ParseIndex(old.name, world);
                if (roots[index] == old) roots[index] = null;
                Undo.DestroyObjectImmediate(old.gameObject);
            }
            TerrainTreeBaker.Generate(world, roots);

            var colliders = new List<Collider>();
            var colliderStart = new int[count + 1];
            var boundsCenter = new Vector3[count];
            var boundsExtents = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                colliderStart[i] = colliders.Count;
                boundsCenter[i] = world.ChunkCenter(i);
                if (roots[i] == null) continue;
                colliders.AddRange(roots[i].GetComponentsInChildren<Collider>(true));
                bool any = false;
                var b = new Bounds();
                foreach (Renderer r in roots[i].GetComponentsInChildren<Renderer>(true))
                {
                    if (r.bounds.size == Vector3.zero) continue; // never-simulated particle renderers report an empty box at the origin
                    if (any) b.Encapsulate(r.bounds);
                    else b = r.bounds;
                    any = true;
                }
                if (!any) continue;
                boundsCenter[i] = b.center;
                boundsExtents[i] = b.extents;
            }
            colliderStart[count] = colliders.Count;

            Undo.RecordObject(world, UndoName);
            world.chunkRoots = roots;
            world.chunkColliders = colliders.ToArray();
            world.colliderStart = colliderStart;
            world.chunkBoundsCenter = boundsCenter;
            world.chunkBoundsExtents = boundsExtents;
            if (world.shadowLight == null) world.shadowLight = FindSun();
            BlockBaker.Bake(world);
            EntityBaker.Bake(world);
            EntityBaker.BakeChunkEntities(world);
            TerrainBinder.Bind(world);
            SplitParts(world, roots);
            PrefabUtility.RecordPrefabInstancePropertyModifications(world);
            return outside;
        }

        /// <summary>Renderers + colliders + lights a part switches on at once: about 1 ms on a PC.</summary>
        internal const int PartWeight = 200;
        private const string PartPrefix = "Part_";

        /// <summary>
        /// Groups the items of every chunk heavier than <see cref="PartWeight"/> into "Part_k" children, which
        /// <see cref="Udon.OpenWorld"/> switches off at start and on one per frame after the chunk, so a dense chunk
        /// doesn't drop a frame. They stay active here: impostor and validator passes read active renderers. An item heavier than a part is a part
        /// by itself (ponytail: such an item still costs its own frame; split it in the scene if it shows).
        /// </summary>
        private static void SplitParts(Udon.OpenWorld world, Transform[] roots)
        {
            var parts = new List<GameObject>();
            var start = new int[roots.Length + 1];
            for (int i = 0; i < roots.Length; i++)
            {
                start[i] = parts.Count;
                if (roots[i] == null) continue;
                var items = new List<Transform>();
                var weights = new List<int>();
                int total = 0;
                foreach (Transform c in roots[i])
                {
                    if (c.name == TerrainTreeBaker.HolderName) continue;
                    items.Add(c);
                    weights.Add(Weight(c));
                    total += weights[weights.Count - 1];
                }
                if (total <= PartWeight) continue;
                Transform part = null;
                int w = 0;
                for (int k = 0; k < items.Count; k++)
                {
                    Transform item = items[k];
                    int iw = weights[k];
                    if (part == null || (w > 0 && w + iw > PartWeight))
                    {
                        var go = new GameObject(PartPrefix + (parts.Count - start[i]));
                        if (!Temp) Undo.RegisterCreatedObjectUndo(go, UndoName);
                        part = go.transform;
                        part.SetParent(roots[i], false);
                        parts.Add(go);
                        w = 0;
                    }
                    Move(item, part);
                    w += iw;
                }
            }
            start[roots.Length] = parts.Count;
            Undo.RecordObject(world, UndoName);
            world.chunkParts = parts.Count > 0 ? parts.ToArray() : null;
            world.partStart = parts.Count > 0 ? start : null;
        }

        /// <summary>Components that cost when switched on; EditorOnly subtrees (Block sources, stripped) don't count.</summary>
        private static int Weight(Transform t)
        {
            if (t.CompareTag("EditorOnly")) return 0;
            int n = 0;
            foreach (Component c in t.GetComponents<Component>())
                if (c is Renderer || c is Collider || c is Light) n++;
            foreach (Transform child in t) n += Weight(child);
            return n;
        }

        private static bool IsPart(Transform t) => t.name.StartsWith(PartPrefix) && t.GetComponents<Component>().Length == 1;

        /// <summary>
        /// Moves every object with a OpenWorld Object (extra rings &gt; 0) inside the grid into a far root per chunk and
        /// ring count ("Chunk_x_z_farN"), which <see cref="Udon.OpenWorld"/> shows over that many more rings. Far roots
        /// of an earlier run are emptied first.
        /// </summary>
        private static void AssignFar(Udon.OpenWorld world)
        {
            Transform root = world.transform;
            if (world.farRoots != null)
                foreach (Transform old in world.farRoots)
                {
                    if (old == null) continue;
                    var children = new List<Transform>();
                    foreach (Transform c in old) children.Add(c);
                    foreach (Transform c in children) Undo.SetTransformParent(c, root, UndoName);
                    Undo.DestroyObjectImmediate(old.gameObject);
                }

            var keys = new List<(int chunk, int rings)>();
            var farRoots = new List<Transform>();
            var objects = new List<OpenWorldObject>(root.GetComponentsInChildren<OpenWorldObject>(true));
            foreach (Transform t in ContentRoots(world)) objects.AddRange(t.GetComponentsInChildren<OpenWorldObject>(true));
            foreach (OpenWorldObject o in objects)
            {
                if (o.extraRings <= 0) continue;
                int c = world.ChunkIndexAt(Center(o.transform));
                if (c < 0) continue;
                int k = keys.IndexOf((c, o.extraRings));
                if (k < 0)
                {
                    k = keys.Count;
                    keys.Add((c, o.extraRings));
                    var go = new GameObject(RootName(c % world.chunksX, c / world.chunksX) + "_far" + o.extraRings);
                    Undo.RegisterCreatedObjectUndo(go, UndoName);
                    go.transform.SetParent(root, false);
                    go.transform.position = world.ChunkCenter(c);
                    farRoots.Add(go.transform);
                }
                MoveUndoable(o.transform, farRoots[k]);
            }
            Undo.RecordObject(world, UndoName);
            world.farRoots = farRoots.ToArray();
            world.farChunk = keys.ConvertAll(x => x.chunk).ToArray();
            world.farRings = keys.ConvertAll(x => x.rings).ToArray();
        }

        /// <summary>
        /// Chunk of every content item under the world (-1 = stays directly under it), without changing anything.
        /// Items = direct children of the world plus the children of chunk roots; plain folders (Transform only, not
        /// from a prefab) are opened, so their children are items instead. Always under the world: Chunk Entities,
        /// Terrains, Dig Zones, objects off the settings' Chunk Layers, and, when the scene has OpenWorld Areas, objects
        /// outside all of them. <paramref name="outside"/> counts the other items outside the grid.
        /// </summary>
        public static List<(Transform item, int chunk)> Partition(Udon.OpenWorld world, out int outside)
        {
            var result = new List<(Transform, int)>();
            int n = 0;
            var cfg = world.GetComponent<OpenWorldSettings>();
            int layers = cfg != null ? cfg.chunkLayers.value : ~0;
            var recorded = cfg != null ? PrefabSources.Map(cfg) : new Dictionary<GameObject, GameObject>();
            var areas = new List<OpenWorldArea>();
            foreach (OpenWorldArea a in Object.FindObjectsOfType<OpenWorldArea>())
                if (a.gameObject.scene == world.gameObject.scene) areas.Add(a);
            void Add(Transform item)
            {
                if (item.name == TerrainTreeBaker.HolderName) return;
                // A plain folder (only a Transform, not from a prefab) only groups the hierarchy: sort its children instead.
                if (item.childCount > 0 && item.GetComponents<Component>().Length == 1
                    && !PrefabSources.IsPrefabPart(item.gameObject, recorded))
                {
                    foreach (Transform c in item) Add(c);
                    return;
                }
                // Chunk Entities move and carry their own sync, a Terrain has its own LOD and Dig Zones fill holes in it
                // (ChunkTerrain streams their colliders): they must stay active, so never inside a chunk root.
                bool keep = item.GetComponentInChildren<Udon.ChunkEntity>(true) != null
                    || item.GetComponentInChildren<Terrain>(true) != null || TerrainBinder.IsZone(item);
                Vector3 center = Center(item);
                // Masked out (Chunk Layers, OpenWorld Areas): stays always active.
                keep |= (layers & (1 << item.gameObject.layer)) == 0
                        || (areas.Count > 0 && !areas.Exists(a => a.Contains(center)));
                int index = keep ? -1 : world.ChunkIndexAt(center);
                if (index < 0 && !keep) n++;
                result.Add((item, index));
            }
            foreach (Transform child in world.transform)
            {
                if (IsGenerated(world, child)) continue;
                if (ParseIndex(child.name, world) < 0) Add(child);
                else foreach (Transform c in child) Add(c);
            }
            foreach (Transform t in ContentRoots(world)) Add(t);
            outside = n;
            return result;
        }

        /// <summary>The settings' Content Roots not yet under the world (an ancestor of the world is skipped).</summary>
        internal static List<Transform> ContentRoots(Udon.OpenWorld world)
        {
            var result = new List<Transform>();
            var cfg = world.GetComponent<OpenWorldSettings>();
            if (cfg == null || cfg.contentRoots == null) return result;
            foreach (GameObject go in cfg.contentRoots)
                if (go != null && !go.transform.IsChildOf(world.transform) && !world.transform.IsChildOf(go.transform))
                    result.Add(go.transform);
            return result;
        }

        /// <summary>
        /// Runs <see cref="Assign"/> (and, with <paramref name="impostors"/>, places the impostor pages), calls
        /// <paramref name="action"/> on the sorted world, then undoes it all, so the edit scene keeps its hierarchy.
        /// Assets written meanwhile (Block data) stay.
        /// </summary>
        public static void WithTempAssign(Udon.OpenWorld world, bool impostors, System.Action action)
        {
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            // Content items and their tags are put back from here, not from the undo stack (see Temp).
            var home = new List<(Transform item, Transform parent, int index, Vector3 pos, Quaternion rot, Vector3 scale)>();
            var tags = new Dictionary<GameObject, string>();
            var before = new HashSet<Transform>();
            foreach (Transform child in world.transform) before.Add(child);
            foreach ((Transform item, int _) in Partition(world, out int _))
            {
                home.Add((item, item.parent, item.GetSiblingIndex(), item.localPosition, item.localRotation, item.localScale));
                foreach (Transform t in item.GetComponentsInChildren<Transform>(true))
                    if (!t.CompareTag("Untagged")) tags[t.gameObject] = t.tag;
            }
            GameObject[] sources = null;
            Temp = true;
            try
            {
                if (impostors) ImpostorBaker.Place(world);
                Assign(world);
                sources = OpenWorldSettingsEditor.Of(world).blockSourceRoots;
                action();
            }
            finally
            {
                Temp = false;
                // Revert first: undo restores the recorded child lists of the parents it touched, and destroys
                // children it doesn't know about (items moved back without undo) as dangling.
                Undo.RevertAllDownToGroup(group);
                foreach ((Transform item, Transform parent, int index, Vector3 pos, Quaternion rot, Vector3 scale) in home)
                {
                    if (item == null || parent == null) continue;
                    if (item.parent != parent) item.SetParent(parent, false);
                    item.SetSiblingIndex(index);
                    item.localPosition = pos;
                    item.localRotation = rot;
                    item.localScale = scale;
                }
                // A Block source left EditorOnly would be stripped from the build.
                if (sources != null)
                    foreach (GameObject go in sources)
                        if (go != null) go.tag = tags.TryGetValue(go, out string tag) ? tag : "Untagged";
                // The chunk roots this made (without undo, see Temp); their content is back home.
                var made = new List<GameObject>();
                foreach (Transform child in world.transform)
                    if (!before.Contains(child) && !IsGenerated(world, child) && ParseIndex(child.name, world) >= 0) made.Add(child.gameObject);
                foreach (GameObject go in made) Object.DestroyImmediate(go);
                bool lost = false;
                foreach (var h in home)
                    if (h.item != null && h.parent != null && h.item.parent != h.parent) lost = true;
                foreach (Transform child in world.transform)
                    if (!IsGenerated(world, child) && ParseIndex(child.name, world) >= 0) lost = true;
                if (lost)
                {
                    Debug.LogWarning("[OpenWorld] Undo lost part of the temporary chunk sort; restored the hierarchy by hand.", world);
                    Unpack(world);
                }
            }
        }

        /// <summary>
        /// Puts a world sorted by the old in-editor Assign To Chunks back the way it was authored: chunk roots, terrain
        /// trees, region managers, impostor objects and ChunkTerrain removed, Block sources untagged, baked fields
        /// cleared. Existing impostor pages are kept in the settings, so they need no re-bake. Returns false when there
        /// was nothing to undo.
        /// </summary>
        public static bool Unpack(Udon.OpenWorld world)
        {
            const string undo = "Unpack Chunks";
            Transform root = world.transform;
            var chunkRoots = new List<Transform>();
            foreach (Transform child in root)
                if (!IsGenerated(world, child) && ParseIndex(child.name, world) >= 0) chunkRoots.Add(child);
            if (chunkRoots.Count == 0 && world.impostorRoot == null && world.regionRoot == null) return false;

            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(world);
            Undo.RecordObject(cfg, undo);
            if (cfg.blockSourceRoots != null)
                foreach (GameObject go in cfg.blockSourceRoots)
                    if (go != null && go.CompareTag("EditorOnly"))
                    {
                        Undo.RecordObject(go, undo);
                        go.tag = "Untagged";
                    }
            cfg.blockSourceRoots = null;
            if (world.impostorRoot != null && (cfg.impostorPageMeshes == null || cfg.impostorPageMeshes.Length == 0))
                ImpostorBaker.KeepPages(world, cfg);

            TerrainTreeBaker.Clear(world);
            foreach (Transform r in chunkRoots)
            {
                var children = new List<Transform>();
                foreach (Transform c in r)
                    if (IsPart(c)) foreach (Transform pc in c) children.Add(pc);
                    else children.Add(c);
                foreach (Transform c in children) Undo.SetTransformParent(c, root, undo);
                Undo.DestroyObjectImmediate(r.gameObject);
            }
            if (world.impostorRoot != null) Undo.DestroyObjectImmediate(world.impostorRoot.gameObject);
            if (world.regionRoot != null) Undo.DestroyObjectImmediate(world.regionRoot.gameObject);
            TerrainBinder.Remove(world);

            Undo.RecordObject(world, undo);
            world.chunkRoots = null;
            world.chunkColliders = null;
            world.colliderStart = null;
            world.chunkBoundsCenter = null;
            world.chunkBoundsExtents = null;
            world.blockMeshes = null;
            world.blockSubmeshes = null;
            world.blockMaterials = null;
            world.blockTypeTotal = null;
            world.blockLodNear = null;
            world.blockLodFar = null;
            world.blockRange = null;
            world.blockData = null;
            world.blockLight = null;
            world.chunkLight = null;
            world.blockSourceRenderers = null;
            world.gridPartStart = null;
            world.gridPartType = null;
            world.gridPartMatrix = null;
            world.gridPrefabRadius = null;
            world.gridPrefabLayers = null;
            world.gridPrefabFootprint = null;
            world.gridRegionData = null;
            world.impostorRoot = null;
            world.impostorMaterials = null;
            world.regionRoot = null;
            world.regionEdits = null;
            world.farRoots = null;
            world.farChunk = null;
            world.farRings = null;
            world.chunkParts = null;
            world.partStart = null;
            PrefabUtility.RecordPrefabInstancePropertyModifications(world);
            return true;
        }

        private static bool IsGenerated(Udon.OpenWorld world, Transform t) =>
            t == world.impostorRoot || t == world.regionRoot || (world.farRoots != null && System.Array.IndexOf(world.farRoots, t) >= 0);

        public static string RootName(int x, int z) => Prefix + x + "_" + z;

        /// <summary>The Lighting window's sun, else the first shadow-casting directional light in the scene.</summary>
        private static Light FindSun()
        {
            if (RenderSettings.sun != null) return RenderSettings.sun;
            foreach (Light l in Object.FindObjectsOfType<Light>())
                if (l.type == LightType.Directional && l.shadows != LightShadows.None) return l;
            return null;
        }

        internal static Transform CreateRoot(Udon.OpenWorld world, int index)
        {
            var go = new GameObject(RootName(index % world.chunksX, index / world.chunksX));
            if (!Temp) Undo.RegisterCreatedObjectUndo(go, UndoName);
            go.transform.SetParent(world.transform, false);
            go.transform.position = world.ChunkCenter(index);
            return go.transform;
        }

        /// <summary>Chunk index named by "Chunk_x_z", or -1 when the name is not a chunk root inside the grid.</summary>
        private static int ParseIndex(string name, Udon.OpenWorld world)
        {
            if (!name.StartsWith(Prefix)) return -1;
            string[] parts = name.Substring(Prefix.Length).Split('_');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int x) || !int.TryParse(parts[1], out int z)) return -1;
            if (x < 0 || z < 0 || x >= world.chunksX || z >= world.chunksZ) return -1;
            return z * world.chunksX + x;
        }

        private static Vector3 Center(Transform t)
        {
            bool any = false;
            Bounds b = default;
            foreach (Renderer r in t.GetComponentsInChildren<Renderer>(true))
            {
                if (r.bounds.size == Vector3.zero) continue; // never-simulated particle renderers report an empty box at the origin
                if (any) b.Encapsulate(r.bounds);
                else b = r.bounds;
                any = true;
            }
            return any ? b.center : t.position;
        }
    }
}
