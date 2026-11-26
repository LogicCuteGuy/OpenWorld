using UdonSharp;
using UnityEngine;
using VRC.SDK3.Components;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Spawns and returns pooled <see cref="ChunkEntity"/> objects for every player, on top of a VRC Object Pool on the
    /// same GameObject (which syncs which objects are out, also for late joiners). Any player may call
    /// <see cref="_Spawn"/> / <see cref="ChunkEntity._Despawn"/>; non-owners forward the request to the pool's owner.
    /// Put the entities as children of this object and click Assign To Chunks: that fills the VRC Object Pool.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.NoVariableSync)]
    public class ChunkEntityPool : UdonSharpBehaviour
    {
        public VRCObjectPool objectPool;
        // Baked: same order as objectPool.Pool (entities[i].poolIndex == i).
        [HideInInspector] public ChunkEntity[] entities;

        /// <summary>
        /// Takes a free entity out of the pool at the given pose. Returns it on the pool owner; returns null when the
        /// pool is empty or the request was forwarded to the owner (the entity then appears for everyone shortly).
        /// </summary>
        public ChunkEntity _Spawn(Vector3 position, Quaternion rotation)
        {
            if (Networking.IsOwner(gameObject)) return DoSpawn(position, rotation);
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerSpawn), position, rotation);
            return null;
        }

        // Open policy: any player may spawn. The pool size bounds what a caller can take.
        [NetworkCallable(10)]
        public void _OwnerSpawn(Vector3 position, Quaternion rotation)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            // Rejects NaN/huge positions and non-unit rotations.
            if (!(position.sqrMagnitude < 1e10f)) return;
            if (!(Mathf.Abs(Quaternion.Dot(rotation, rotation) - 1f) < 0.01f)) return;
            DoSpawn(position, rotation);
        }

        /// <summary>Puts the entity back into the pool for every player.</summary>
        public void _Return(ChunkEntity entity)
        {
            if (entity == null || entity.poolIndex < 0) return;
            if (Networking.IsOwner(gameObject))
            {
                objectPool.Return(entity.gameObject);
                return;
            }
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerReturn), entity.poolIndex);
        }

        [NetworkCallable(10)]
        public void _OwnerReturn(int index)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            if (entities == null || index < 0 || index >= entities.Length || entities[index] == null) return;
            objectPool.Return(entities[index].gameObject);
        }

        private ChunkEntity DoSpawn(Vector3 position, Quaternion rotation)
        {
            GameObject go = objectPool.TryToSpawn();
            if (go == null) return null;
            for (int i = 0; i < entities.Length; i++)
            {
                ChunkEntity e = entities[i];
                if (e == null || e.gameObject != go) continue;
                e._Place(position, rotation);
                return e;
            }
            return null;
        }
    }
}
