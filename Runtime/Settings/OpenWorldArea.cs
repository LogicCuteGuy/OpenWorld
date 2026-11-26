using UnityEngine;

namespace LogicCuteGuy.OpenWorld
{
    /// <summary>
    /// Mask area (editor only, removed from builds): when a scene has any, only objects whose centre is inside one are
    /// sorted into chunks; the rest stay always active. A box of <see cref="size"/> around this transform (rotation and
    /// scale apply).
    /// </summary>
    [AddComponentMenu("OpenWorld/OpenWorld Area")]
    public class OpenWorldArea : MonoBehaviour
    {
        public Vector3 size = new Vector3(64f, 64f, 64f);

        public bool Contains(Vector3 worldPos)
        {
            Vector3 p = transform.InverseTransformPoint(worldPos);
            Vector3 h = size * 0.5f;
            return Mathf.Abs(p.x) <= h.x && Mathf.Abs(p.y) <= h.y && Mathf.Abs(p.z) <= h.z;
        }

        private void OnDrawGizmos()
        {
            Gizmos.matrix = transform.localToWorldMatrix;
            Gizmos.color = new Color(1f, 0.6f, 0.2f, 0.6f);
            Gizmos.DrawWireCube(Vector3.zero, size);
        }
    }
}
