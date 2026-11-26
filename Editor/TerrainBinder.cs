using UnityEngine;
#if OPENWORLD_DIGHOLEIT
using System.Linq;
using LogicCuteGuy.DigHoleIt;
using LogicCuteGuy.DigHoleIt.Udon;
using UdonSharpEditor;
using UnityEditor;
#endif

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// DigHoleIt voxel terrain (compiled only when the package is in the project): Dig Zones stay out of the chunk roots,
    /// and a world in a scene with DigZoneRuntimes gets a <see cref="Udon.ChunkTerrain"/> on its own GameObject.
    /// </summary>
    internal static class TerrainBinder
    {
#if OPENWORLD_DIGHOLEIT
        public static bool IsZone(Transform t) =>
            t.GetComponentInChildren<DigZone>(true) != null || t.GetComponentInChildren<DigZoneRuntime>(true) != null;

        public static void Bind(Udon.OpenWorld world)
        {
            DigZoneRuntime[] zones = Object.FindObjectsOfType<DigZoneRuntime>(true)
                .Where(z => z.gameObject.scene == world.gameObject.scene).ToArray();
            var terrain = world.GetComponent<Udon.ChunkTerrain>();
            if (zones.Length == 0)
            {
                if (terrain != null) UdonSharpUndo.DestroyImmediate(terrain);
                return;
            }
            if (terrain == null)
                terrain = (Udon.ChunkTerrain)UdonSharpUndo.AddComponent(world.gameObject, typeof(Udon.ChunkTerrain));
            Undo.RecordObject(terrain, "Assign To Chunks");
            terrain.world = world;
            terrain.zones = zones;
        }

        public static void Remove(Udon.OpenWorld world)
        {
            var terrain = world.GetComponent<Udon.ChunkTerrain>();
            if (terrain != null) UdonSharpUndo.DestroyImmediate(terrain);
        }
#else
        public static bool IsZone(Transform t) => false;

        public static void Bind(Udon.OpenWorld world) { }

        public static void Remove(Udon.OpenWorld world) { }
#endif
    }
}
