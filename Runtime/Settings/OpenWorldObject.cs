using UnityEngine;

namespace LogicCuteGuy.OpenWorld
{
    /// <summary>
    /// Optional per-object setting (editor only, removed from builds). Put it on an object under a OpenWorld, at any
    /// depth: builds and Play mode move that object into a far root of its chunk that stays visible
    /// <see cref="extraRings"/> rings beyond the mid rings, e.g. walls or glass seen from far away.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("OpenWorld/OpenWorld Object")]
    public class OpenWorldObject : MonoBehaviour
    {
        [Tooltip("Rings beyond the world's mid rings in which this object stays visible. 0 = like the rest of its chunk.")]
        [Min(0)] public int extraRings = 2;
    }
}
