using UdonSharp;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Ready-made edit tool for an Editable world: put it on a VRC Pickup (Auto Hold) and aim with its forward axis.
    /// Use = act in the current mode: Place puts <see cref="blockType"/> (or Grid Block <see cref="gridPrefab"/>) on
    /// the surface hit (snapped to the grid, yaw snapped to the tool's heading); Remove deletes the Block or Grid Block
    /// aimed at; Move picks one, the next Use puts it on the surface hit. Wire UI buttons to <see cref="_NextMode"/> / <see cref="_NextType"/>.
    /// Surfaces are found with Physics.Raycast, so the ground needs colliders; Blocks are found by their mesh bounds.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class ChunkEditTool : UdonSharpBehaviour
    {
        public const int ModePlace = 0;
        public const int ModeRemove = 1;
        public const int ModeMove = 2;

        public OpenWorld world;
        [Tooltip("0 = Place, 1 = Remove, 2 = Move.")]
        public int mode;
        [Tooltip("Index into the world's Block types (Block Prefabs order).")]
        public int blockType;
        [Tooltip("Index into the world's Grid Prefabs; Place puts that Grid Block on the grid instead of Block Type. -1 = off.")]
        public int gridPrefab = -1;
        [Tooltip("Placement snap in metres (0 = none).")]
        public float gridSize = 0.5f;
        [Tooltip("Yaw snap in degrees (0 = none).")]
        public float yawStep = 90f;
        public float maxDistance = 10f;
        public LayerMask surfaceLayers = ~0;

        private int _held = OpenWorld.NoBlock;

        public override void OnPickupUseDown()
        {
            _Use();
        }

        /// <summary>Acts once from this transform along its forward axis. Public for desktop buttons and tests.</summary>
        public void _Use()
        {
            if (world == null) return;
            Vector3 origin = transform.position;
            Vector3 dir = transform.forward;
            if (mode == ModeRemove)
            {
                int block = world._PickBlock(origin, dir, maxDistance);
                if (block != OpenWorld.NoBlock) world._RemoveBlock(block);
                return;
            }
            if (mode == ModeMove && _held == OpenWorld.NoBlock)
            {
                _held = world._PickBlock(origin, dir, maxDistance);
                return;
            }
            RaycastHit hit;
            if (!Physics.Raycast(origin, dir, out hit, maxDistance, surfaceLayers, QueryTriggerInteraction.Ignore)) return;
            Vector3 p = hit.point;
            float yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
            if (yawStep > 0f) yaw = Mathf.Round(yaw / yawStep) * yawStep;
            // Grid Blocks snap to the world's grid themselves.
            if (mode == ModePlace && gridPrefab >= 0)
            {
                world._PlaceGridBlock(gridPrefab, p, yaw);
                return;
            }
            if (gridSize > 0f)
            {
                p.x = Mathf.Round(p.x / gridSize) * gridSize;
                p.z = Mathf.Round(p.z / gridSize) * gridSize;
            }
            Quaternion rot = Quaternion.Euler(0f, yaw, 0f);
            if (mode == ModeMove)
            {
                world._MoveBlock(_held, p, rot);
                _held = OpenWorld.NoBlock;
                return;
            }
            world._PlaceBlock(blockType, p, rot, Vector3.one);
        }

        public void _NextMode()
        {
            mode = (mode + 1) % 3;
            _held = OpenWorld.NoBlock;
        }

        public void _NextType()
        {
            int types = world == null || world.blockMeshes == null ? 0 : world.blockMeshes.Length;
            blockType = types == 0 ? 0 : (blockType + 1) % types;
            // Skip LOD 1+ copies: they only draw far away.
            float[] near = world == null ? null : world.blockLodNear;
            for (int i = 0; i < types && near != null && blockType < near.Length && near[blockType] > 0f; i++)
                blockType = (blockType + 1) % types;
        }

        /// <summary>True in Move mode after a Block was picked (for the world's own UI).</summary>
        public bool _IsHolding()
        {
            return _held != OpenWorld.NoBlock;
        }
    }
}
