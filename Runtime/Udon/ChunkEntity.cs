using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// A free-moving thing (NPC, pickup, vehicle) that is culled by the chunk rings instead of being streamed with a
    /// chunk: outside the streamed rings its <see cref="body"/> is hidden and it does no work; in the mid rings it is
    /// shown and follows the owner; in the near rings the owner also simulates it (<see cref="OnSimulate"/>).
    /// The owner syncs position and rotation (Continuous, interpolated). When the entity leaves the owner's near rings
    /// it falls "asleep", and the next player who has it in their near rings takes ownership and wakes it, so an NPC
    /// keeps running wherever players are.
    /// Keep the entity outside the chunk roots (Assign To Chunks leaves it under the world root): its own GameObject must
    /// stay active because it carries the sync. Spawn many through a <see cref="ChunkEntityPool"/>.
    /// Assign To Chunks bakes <see cref="world"/>, <see cref="pool"/> and <see cref="poolIndex"/>.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Continuous)]
    public class ChunkEntity : UdonSharpBehaviour
    {
        [Tooltip("Shown only inside the streamed rings (renderers, colliders, effects). A child, never this GameObject.")]
        public GameObject body;
        [Tooltip("Sync position and rotation from the owner. Turn off when a VRC Object Sync moves this object.")]
        public bool syncTransform = true;

        [HideInInspector] public OpenWorld world;
        [HideInInspector] public ChunkEntityPool pool;
        [HideInInspector] public int poolIndex = -1;
        // The chunk state (OpenWorld.StateOff/Mid/Near) at this entity; set by the world's round-robin check.
        [System.NonSerialized] public byte ring = OpenWorld.StateNear;

        [UdonSynced(UdonSyncMode.Linear)] private Vector3 _position;
        [UdonSynced(UdonSyncMode.Linear)] private Quaternion _rotation = Quaternion.identity;
        [UdonSynced] private bool _awake;

        private void Start()
        {
            _position = transform.position;
            _rotation = transform.rotation;
        }

        private void OnEnable()
        {
            if (world != null) _SetRing(world.StateAt(transform.position));
        }

        private void Update()
        {
            if (ring == OpenWorld.StateOff) return;
            if (Networking.IsOwner(gameObject))
            {
                if (ring == OpenWorld.StateNear)
                {
                    _awake = true;
                    OnSimulate(Time.deltaTime);
                }
                if (syncTransform)
                {
                    _position = transform.position;
                    _rotation = transform.rotation;
                }
                return;
            }
            if (ring == OpenWorld.StateNear && !_awake)
            {
                VRCPlayerApi local = Networking.LocalPlayer;
                if (Utilities.IsValid(local)) Networking.SetOwner(local, gameObject);
                return;
            }
            if (syncTransform) transform.SetPositionAndRotation(_position, _rotation);
        }

        /// <summary>Called by the world when the chunk state at this entity changed.</summary>
        public void _SetRing(byte value)
        {
            ring = value;
            if (body != null) body.SetActive(value != OpenWorld.StateOff);
            // Out of the owner's near rings: let a nearby player take over the simulation.
            if (value != OpenWorld.StateNear && Networking.IsOwner(gameObject)) _awake = false;
        }

        public override void OnOwnershipTransferred(VRCPlayerApi player)
        {
            // Handed over (e.g. the owner left) to a player who doesn't have it near: let a nearby player take it.
            if (Utilities.IsValid(player) && player.isLocal && ring != OpenWorld.StateNear) _awake = false;
        }

        /// <summary>Owner side: moves the entity at once (no interpolation on the owner). Used by the pool on spawn.</summary>
        public void _Place(Vector3 position, Quaternion rotation)
        {
            VRCPlayerApi local = Networking.LocalPlayer;
            if (Utilities.IsValid(local) && !Networking.IsOwner(gameObject)) Networking.SetOwner(local, gameObject);
            transform.SetPositionAndRotation(position, rotation);
            _position = position;
            _rotation = rotation;
            if (world != null) _SetRing(world.StateAt(position));
        }

        /// <summary>Returns this entity to its pool (for every player). Does nothing when it is not pooled.</summary>
        public void _Despawn()
        {
            if (pool != null) pool._Return(this);
        }

        /// <summary>Runs every frame on the owner only, while the entity is in the owner's near rings.</summary>
        protected virtual void OnSimulate(float deltaTime)
        {
        }
    }
}
