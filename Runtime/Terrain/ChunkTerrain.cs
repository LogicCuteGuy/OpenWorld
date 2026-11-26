using LogicCuteGuy.DigHoleIt.Udon;
using UdonSharp;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Streams DigHoleIt voxel terrain with the OpenWorld rings: a Dig Zone chunk's collider is on only in the near
    /// rings, and the zone's detail meshes (grass) only inside the mid rings. Chunk meshes stay visible everywhere,
    /// since the Unity Terrain has a hole under them. Chunks the zone creates at runtime are picked up too.
    /// Assign To Chunks adds this next to a world when the scene has a DigZoneRuntime and fills <see cref="zones"/>.
    /// Compiled only when the DigHoleIt package is in the project.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class ChunkTerrain : UdonSharpBehaviour
    {
        public OpenWorld world;
        public DigZoneRuntime[] zones;
        [Tooltip("Terrain chunks and detail meshes checked per frame.")]
        public int checksPerFrame = 16;

        private Transform[] _containers;
        private int[] _seenChildren;
        // One item per chunk collider or detail renderer: its ring is checked at its centre.
        private Collider[] _cols;
        private Renderer[] _details;
        private Vector3[] _centers;
        private byte[] _ring;
        private int _n;
        private int _next;
        private int _zoneCheck;
        private bool _started;

        private void Update()
        {
            if (world == null || zones == null || !world._HasCenter()) return;
            if (!_started)
            {
                _started = true;
                _Rebuild();
                _Check(_n); // the player's ground first, before anyone can fall through
                return;
            }
            if (zones.Length > 0)
            {
                // Runtime chunks are copies of the zone's Chunk Template next to it.
                _zoneCheck = (_zoneCheck + 1) % zones.Length;
                Transform c = _containers[_zoneCheck];
                if (c != null && c.childCount != _seenChildren[_zoneCheck]) _Rebuild();
            }
            _Check(checksPerFrame);
        }

        /// <summary>Collects every chunk collider and detail renderer of the zones. Public for tests.</summary>
        public void _Rebuild()
        {
            int z = zones.Length;
            _containers = new Transform[z];
            _seenChildren = new int[z];
            int cap = 0;
            for (int i = 0; i < z; i++)
            {
                DigZoneRuntime zone = zones[i];
                if (zone == null) continue;
                Transform c = null;
                if (zone.chunkTemplate != null) c = zone.chunkTemplate.transform.parent;
                else if (zone.chunkFilters != null && zone.chunkFilters.Length > 0 && zone.chunkFilters[0] != null)
                    c = zone.chunkFilters[0].transform.parent;
                _containers[i] = c;
                if (c != null) cap += c.childCount;
                if (zone.detailRenderers != null) cap += zone.detailRenderers.Length;
            }
            Collider[] oldCols = _cols;
            Renderer[] oldDetails = _details;
            byte[] oldRing = _ring;
            int oldN = _n;
            _cols = new Collider[cap];
            _details = new Renderer[cap];
            _centers = new Vector3[cap];
            _ring = new byte[cap];
            _n = 0;
            for (int i = 0; i < z; i++)
            {
                DigZoneRuntime zone = zones[i];
                if (zone == null) continue;
                Transform c = _containers[i];
                if (c != null)
                {
                    _seenChildren[i] = c.childCount;
                    Vector3 half = Vector3.one * (zone.chunkCells * zone.voxelSize * 0.5f);
                    for (int k = 0; k < c.childCount; k++)
                    {
                        Transform t = c.GetChild(k);
                        if (!t.gameObject.activeSelf) continue; // the Chunk Template
                        Collider col = t.GetComponent<Collider>();
                        if (col == null) continue;
                        _cols[_n] = col;
                        _centers[_n] = t.position + half;
                        _n++;
                    }
                }
                if (zone.detailRenderers == null) continue;
                for (int k = 0; k < zone.detailRenderers.Length; k++)
                {
                    Renderer r = zone.detailRenderers[k];
                    if (r == null) continue;
                    _details[_n] = r;
                    _centers[_n] = r.bounds.center;
                    _n++;
                }
            }
            // Keep what is already applied, so a rebuild doesn't re-toggle everything.
            for (int k = 0; k < _n; k++)
            {
                _ring[k] = 255;
                for (int o = 0; o < oldN; o++)
                {
                    if (_cols[k] != null ? oldCols[o] != _cols[k] : oldDetails[o] != _details[k]) continue;
                    _ring[k] = oldRing[o];
                    break;
                }
            }
            // ponytail: O(n * old) match on rebuild (only when a zone gains a chunk), index map if zones get huge.
            _next = 0;
        }

        /// <summary>Checks up to <paramref name="max"/> items against the ring at their centre. Public for tests.</summary>
        public void _Check(int max)
        {
            int n = Mathf.Min(max, _n);
            for (int k = 0; k < n; k++)
            {
                if (_next >= _n) _next = 0;
                int i = _next++;
                byte s = world.StateAt(_centers[i]);
                if (s == _ring[i]) continue;
                _ring[i] = s;
                if (_cols[i] != null) _cols[i].enabled = s == OpenWorld.StateNear;
                else _details[i].enabled = s != OpenWorld.StateOff;
            }
        }
    }
}
