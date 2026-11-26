using UdonSharp;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Ready-made Block Entity with two states (off = 0, on = 1), switched by Interact: shows/hides objects and drives
    /// an Animator bool. Covers doors (Animator), lights and switches (objects). Needs a collider for Interact.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class BlockEntityToggle : BlockEntity
    {
        [Tooltip("Active only while on.")]
        public GameObject[] onObjects;
        [Tooltip("Active only while off.")]
        public GameObject[] offObjects;
        [Tooltip("Optional. Gets the bool below set to the state.")]
        public Animator animator;
        public string animatorBool = "On";

        public override void Interact()
        {
            _SetState(_GetState() == 0 ? 1 : 0);
        }

        protected override void OnStateChanged(int state)
        {
            bool on = state != 0;
            if (onObjects != null)
                for (int i = 0; i < onObjects.Length; i++)
                    if (onObjects[i] != null) onObjects[i].SetActive(on);
            if (offObjects != null)
                for (int i = 0; i < offObjects.Length; i++)
                    if (offObjects[i] != null) offObjects[i].SetActive(!on);
            if (animator != null && animator.isActiveAndEnabled) animator.SetBool(animatorBool, on);
        }
    }
}
