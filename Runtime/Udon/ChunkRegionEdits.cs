using UdonSharp;
using UnityEngine;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Synced runtime Block edits of one region (8x8 chunks by default): baked Blocks players removed, slots for
    /// Blocks players added, and grid cells players changed (Grid Blocks placed or removed). Created by Assign To Chunks for every region when the world is Editable. Late joiners get
    /// the arrays with the normal sync, so every edit of the instance shows for them too.
    /// The owner is the authority: other players send <see cref="_OwnerPlace"/> / <see cref="_OwnerRemove"/> and see the
    /// result when the owner's serialization arrives (no prediction, so two players can't take the same slot).
    /// Use the edits through OpenWorld (_PlaceBlock, _RemoveBlock, _MoveBlock, _PickBlock).
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public class ChunkRegionEdits : UdonSharpBehaviour
    {
        // Baked Block indices removed in this region (append-only).
        [UdonSynced] public int[] removed;
        // Per added slot: Block type (-1 = free) and pose.
        [UdonSynced] public short[] addType;
        [UdonSynced] public Vector3[] addPosition;
        [UdonSynced] public Quaternion[] addRotation;
        [UdonSynced] public Vector3[] addScale;
        // Grid cells changed in this region: cell key and value (OpenWorld._SetGridCell). A cell changed again
        // reuses its entry.
        [UdonSynced] public int[] gridKey;
        [UdonSynced] public int[] gridValue;

        [HideInInspector] public OpenWorld world;
        [HideInInspector] public int regionIndex;

        private int[] _shownGridValue;
        private int _appliedRemoved;
        private short[] _shownType;
        private Vector3[] _shownPosition;
        private Quaternion[] _shownRotation;
        private Vector3[] _shownScale;

        private void Start()
        {
            if (_shownType == null) _Init();
        }

        /// <summary>Creates the arrays and shows the current edits. Called by Start; public for tests.</summary>
        public void _Init()
        {
            int n = Mathf.Max(0, world.maxAddsPerRegion);
            if (removed == null) removed = new int[0];
            if (addType == null || addType.Length != n)
            {
                addType = new short[n];
                for (int i = 0; i < n; i++) addType[i] = -1;
                addPosition = new Vector3[n];
                addRotation = new Quaternion[n];
                addScale = new Vector3[n];
            }
            _shownType = new short[n];
            for (int i = 0; i < n; i++) _shownType[i] = -1;
            _shownPosition = new Vector3[n];
            _shownRotation = new Quaternion[n];
            _shownScale = new Vector3[n];
            _appliedRemoved = 0;
            if (gridKey == null || gridValue == null || gridValue.Length != gridKey.Length)
            {
                gridKey = new int[0];
                gridValue = new int[0];
            }
            _shownGridValue = new int[0];
            Show();
        }

        /// <summary>
        /// The world (re)built its Block layout: push every edit again (this Start or a deserialization may have run
        /// before the world was ready).
        /// </summary>
        public void _Reapply()
        {
            if (_shownType == null)
            {
                _Init();
                return;
            }
            _appliedRemoved = 0;
            for (int i = 0; i < _shownType.Length; i++) _shownType[i] = -2;
            _shownGridValue = new int[0];
            Show();
        }

        public void _RequestPlace(int type, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            if (Networking.IsOwner(gameObject))
            {
                Place(type, position, rotation, scale);
                return;
            }
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerPlace), type, position, rotation, scale);
        }

        public void _RequestRemove(int block)
        {
            if (Networking.IsOwner(gameObject))
            {
                Remove(block);
                return;
            }
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerRemove), block);
        }

        public void _RequestGridPlace(int prefab, Vector3 position, float yawDegrees)
        {
            if (Networking.IsOwner(gameObject))
            {
                GridPlace(prefab, position, yawDegrees);
                return;
            }
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerGridPlace), prefab, position, yawDegrees);
        }

        public void _RequestGridRemove(int key)
        {
            if (Networking.IsOwner(gameObject))
            {
                GridRemove(key);
                return;
            }
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerGridRemove), key);
        }

        // Open policy: any player may edit (the world is Editable). A world that needs restrictions checks
        // NetworkCalling.CallingPlayer here. Inputs are validated in Place / Remove / GridPlace / GridRemove.
        [NetworkCallable(10)]
        public void _OwnerPlace(int type, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            Place(type, position, rotation, scale);
        }

        [NetworkCallable(10)]
        public void _OwnerRemove(int block)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            Remove(block);
        }

        [NetworkCallable(10)]
        public void _OwnerGridPlace(int prefab, Vector3 position, float yawDegrees)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            GridPlace(prefab, position, yawDegrees);
        }

        [NetworkCallable(10)]
        public void _OwnerGridRemove(int key)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            GridRemove(key);
        }

        /// <summary>
        /// Owner side: puts a Grid Block where OpenWorld._GridResolve says it fits. Returns false when it fits
        /// nowhere, its cell is in another region, or the region's grid edits are full.
        /// </summary>
        public bool GridPlace(int prefab, Vector3 position, float yawDegrees)
        {
            if (_shownType == null) _Init();
            int key = world._GridResolve(prefab, position, yawDegrees);
            if (key < 0 || world.RegionOfChunk(key / OpenWorld.GridKeysPerChunk) != regionIndex) return false;
            return SetGrid(key, world.gridResolved);
        }

        /// <summary>Owner side: empties grid cell <paramref name="key"/> of this region. Returns false when it is empty.</summary>
        public bool GridRemove(int key)
        {
            if (_shownType == null) _Init();
            if (world.GridCell(key) == 0 || world.RegionOfChunk(key / OpenWorld.GridKeysPerChunk) != regionIndex) return false;
            return SetGrid(key, OpenWorld.GridOverride);
        }

        private bool SetGrid(int key, int value)
        {
            int at = -1;
            for (int i = 0; i < gridKey.Length && at < 0; i++)
                if (gridKey[i] == key) at = i;
            if (at < 0)
            {
                if (gridKey.Length >= world.maxGridEditsPerRegion)
                {
                    Debug.LogWarning("[OpenWorld] Region " + regionIndex + " has no room for another grid edit (Max Grid Edits Per Region).");
                    return false;
                }
                at = gridKey.Length;
                int[] keys = new int[at + 1];
                int[] values = new int[at + 1];
                System.Array.Copy(gridKey, keys, at);
                System.Array.Copy(gridValue, values, at);
                keys[at] = key;
                gridKey = keys;
                gridValue = values;
            }
            gridValue[at] = value;
            Show();
            RequestSerialization();
            return true;
        }

        /// <summary>Owner side: adds a Block into a free slot. Returns false when invalid or the region is full.</summary>
        public bool Place(int type, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            if (_shownType == null) _Init();
            if (world.blockMeshes == null || type < 0 || type >= world.blockMeshes.Length) return false;
            if (!(position.sqrMagnitude < 1e10f) || world.RegionAt(position) != regionIndex) return false;
            if (!(Mathf.Abs(Quaternion.Dot(rotation, rotation) - 1f) < 0.01f)) return false;
            if (!(scale.x > 0.01f && scale.x < 100f && scale.y > 0.01f && scale.y < 100f && scale.z > 0.01f && scale.z < 100f))
                return false;
            for (int i = 0; i < addType.Length; i++)
            {
                if (addType[i] >= 0) continue;
                addType[i] = (short)type;
                addPosition[i] = position;
                addRotation[i] = rotation;
                addScale[i] = scale;
                Show();
                RequestSerialization();
                return true;
            }
            Debug.LogWarning("[OpenWorld] Region " + regionIndex + " has no free slot for another Block (Max Adds Per Region).");
            return false;
        }

        /// <summary>Owner side: removes a baked Block or frees an added slot of this region.</summary>
        public bool Remove(int block)
        {
            if (_shownType == null) _Init();
            if (block >= 0)
            {
                int c = world.BlockChunk(block);
                if (c < 0 || world.RegionOfChunk(c) != regionIndex || world._IsRemoved(block)) return false;
                int[] grown = new int[removed.Length + 1];
                System.Array.Copy(removed, grown, removed.Length);
                grown[removed.Length] = block;
                removed = grown;
            }
            else
            {
                if (block == OpenWorld.NoBlock) return false;
                int i = -block - 1 - regionIndex * addType.Length;
                if (i < 0 || i >= addType.Length || addType[i] < 0) return false;
                addType[i] = -1;
            }
            Show();
            RequestSerialization();
            return true;
        }

        public override void OnDeserialization()
        {
            if (_shownType == null || addType == null || _shownType.Length != addType.Length) _Init();
            else Show();
        }

        /// <summary>Pushes what changed since the last call to the world.</summary>
        private void Show()
        {
            if (removed != null)
            {
                for (int i = _appliedRemoved; i < removed.Length; i++) world._SetRemoved(removed[i]);
                _appliedRemoved = removed.Length;
            }
            int b = regionIndex * addType.Length;
            for (int i = 0; i < addType.Length; i++)
            {
                short t = addType[i];
                if (t == _shownType[i] && (t < 0 || (addPosition[i] == _shownPosition[i]
                    && addRotation[i] == _shownRotation[i] && addScale[i] == _shownScale[i]))) continue;
                _shownType[i] = t;
                _shownPosition[i] = addPosition[i];
                _shownRotation[i] = addRotation[i];
                _shownScale[i] = addScale[i];
                world._SetAdded(b + i, t, t < 0 ? Matrix4x4.zero : Matrix4x4.TRS(addPosition[i], addRotation[i], addScale[i]));
            }
            if (gridKey == null || gridValue == null) return;
            int n = Mathf.Min(gridKey.Length, gridValue.Length);
            if (_shownGridValue.Length != n)
            {
                int[] grown = new int[n];
                System.Array.Copy(_shownGridValue, grown, Mathf.Min(n, _shownGridValue.Length));
                _shownGridValue = grown;
            }
            for (int i = 0; i < n; i++)
            {
                if (gridValue[i] == _shownGridValue[i]) continue;
                _shownGridValue[i] = gridValue[i];
                // Cells of other regions never come from this region's owner.
                if (world.RegionOfChunk(gridKey[i] / OpenWorld.GridKeysPerChunk) == regionIndex) world._SetGridCell(gridKey[i], gridValue[i]);
            }
        }
    }
}
