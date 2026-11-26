using UdonSharp;
using UnityEngine;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Synced states of the Block Entities in one region (8x8 chunks by default), packed into one byte array.
    /// Created and filled by Assign To Chunks under the world's region root; always active, so states stay synced
    /// while the entities' chunks are streamed out.
    /// The owner is the authority: other players send <see cref="_OwnerSet"/> to it and show their own change at once
    /// (the owner's serialization then confirms or corrects it). Ownership moves with VRChat's usual rules, so a
    /// leaving owner hands the array over.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public class ChunkRegionState : UdonSharpBehaviour
    {
        [UdonSynced] public byte[] states;
        // Baked: entity i of this region (entities[i].index == i).
        [HideInInspector] public BlockEntity[] entities;
        // Baked: start values; states is created from them.
        [HideInInspector] public byte[] initialStates;

        private byte[] _shown;

        private void Start()
        {
            _Init();
        }

        /// <summary>Creates the arrays from the baked start values. Called by Start; public for tests.</summary>
        public void _Init()
        {
            int n = initialStates == null ? 0 : initialStates.Length;
            if (states == null || states.Length != n)
            {
                states = new byte[n];
                System.Array.Copy(initialStates, states, n);
            }
            _shown = new byte[n];
            System.Array.Copy(states, _shown, n);
        }

        public int _Get(int index)
        {
            if (_shown == null) _Init(); // an entity's OnEnable can run before this Start
            if (states == null || index < 0 || index >= states.Length) return 0;
            return states[index];
        }

        /// <summary>Local entry point for entities: applies on the owner, otherwise forwards to it and predicts.</summary>
        public void _Request(int index, int value)
        {
            if (_shown == null) _Init();
            if (states == null || index < 0 || index >= states.Length || value < 0 || value > 255) return;
            if (Networking.IsOwner(gameObject))
            {
                _Set(index, value);
                return;
            }
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(_OwnerSet), index, value);
            states[index] = (byte)value; // prediction; the next deserialization overwrites it
            Show(index);
        }

        // Open policy: any player in the instance may change any entity of this world (doors, switches).
        // A world that needs restrictions checks NetworkCalling.CallingPlayer here.
        [NetworkCallable(20)]
        public void _OwnerSet(int index, int value)
        {
            if (!NetworkCalling.InNetworkCall) return;
            VRCPlayerApi caller = NetworkCalling.CallingPlayer;
            if (caller == null || !caller.IsValid()) return;
            if (!Networking.IsOwner(gameObject)) return;
            if (states == null || index < 0 || index >= states.Length || value < 0 || value > 255) return;
            _Set(index, value);
        }

        /// <summary>Owner-side change: store, show, serialize. Public for tests.</summary>
        public void _Set(int index, int value)
        {
            if (states[index] == value) return;
            states[index] = (byte)value;
            Show(index);
            RequestSerialization();
        }

        public override void OnDeserialization()
        {
            if (states == null) return;
            if (_shown == null || _shown.Length != states.Length) _shown = new byte[states.Length];
            for (int i = 0; i < states.Length; i++)
                if (states[i] != _shown[i]) Show(i);
        }

        private void Show(int i)
        {
            _shown[i] = states[i];
            if (entities == null || i >= entities.Length) return;
            BlockEntity e = entities[i];
            // Entities in streamed-out chunks pick the state up in their OnEnable.
            if (e != null && e.gameObject.activeInHierarchy) e._ApplyState(states[i]);
        }
    }
}
