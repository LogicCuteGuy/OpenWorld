using UdonSharp;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Base for Block Entities: objects in a chunk with a small synced state (0..255), e.g. a door, chest or switch.
    /// The state does not live here but in the region's <see cref="ChunkRegionState"/> (one synced behaviour per
    /// 8x8 chunks), so a world with thousands of entities has only a few network objects, entities in streamed-out
    /// chunks keep their state, and late joiners get it.
    /// Subclass it, override <see cref="OnStateChanged"/> to show a state and call <see cref="_SetState"/> to change
    /// it. A subclass that needs OnEnable must override it and call base.OnEnable().
    /// Assign To Chunks bakes <see cref="region"/> and <see cref="index"/>.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class BlockEntity : UdonSharpBehaviour
    {
        [Tooltip("State when the world starts (0..255).")]
        public int initialState;

        [HideInInspector] public ChunkRegionState region;
        [HideInInspector] public int index = -1;

        private int _localState = -1;

        /// <summary>Current state (the region's synced value; the local one when not baked into a region).</summary>
        public int _GetState()
        {
            if (region != null && index >= 0) return region._Get(index);
            return _localState < 0 ? initialState : _localState;
        }

        /// <summary>Asks for a new state; every player (and late joiners) will see it.</summary>
        public void _SetState(int value)
        {
            value = Mathf.Clamp(value, 0, 255);
            if (region != null && index >= 0)
            {
                region._Request(index, value);
                return;
            }
            _localState = value;
            OnStateChanged(value);
        }

        /// <summary>Called by the region when the state changed while this object is active.</summary>
        public void _ApplyState(int value)
        {
            OnStateChanged(value);
        }

        protected virtual void OnEnable()
        {
            // The chunk just streamed in: show whatever the state became while it was off.
            OnStateChanged(_GetState());
        }

        /// <summary>Show <paramref name="state"/>. Runs on every player; must not change the state itself.</summary>
        protected virtual void OnStateChanged(int state)
        {
        }
    }
}
