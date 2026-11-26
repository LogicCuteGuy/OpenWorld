using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// The scene copies that Play mode and builds process have no prefab links, so the Block and Grid Prefab matching
    /// and the plain-folder check of Assign To Chunks can't ask <see cref="PrefabUtility"/> there. Before Play
    /// (<see cref="EditorApplication.playModeStateChanged"/>) and before a build (<see cref="ValidationBuildCheck"/>)
    /// every OpenWorld's outermost prefab instances and their prefabs are written to its settings; the lookups here
    /// ask <see cref="PrefabUtility"/> first and fall back to that record.
    /// </summary>
    [InitializeOnLoad]
    public static class PrefabSources
    {
        static PrefabSources()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s != PlayModeStateChange.ExitingEditMode) return;
                foreach (Udon.OpenWorld w in Object.FindObjectsOfType<Udon.OpenWorld>()) Record(w);
            };
        }

        /// <summary>Records the world's prefab instances; true when the record changed (the scene is then dirty).</summary>
        public static bool Record(Udon.OpenWorld world)
        {
            OpenWorldSettings cfg = OpenWorldSettingsEditor.Of(world);
            var instances = new List<GameObject>();
            var sources = new List<GameObject>();
            var seen = new HashSet<GameObject>(); // a content root may lie under the world
            var roots = new List<GameObject> { world.gameObject };
            if (cfg.contentRoots != null) roots.AddRange(cfg.contentRoots);
            foreach (GameObject root in roots)
            {
                if (root == null) continue;
                foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (!PrefabUtility.IsOutermostPrefabInstanceRoot(t.gameObject)) continue;
                    GameObject source = PrefabUtility.GetCorrespondingObjectFromSource(t.gameObject);
                    if (source == null || !seen.Add(t.gameObject)) continue;
                    instances.Add(t.gameObject);
                    sources.Add(source);
                }
            }
            if (Same(cfg.prefabInstances, instances) && Same(cfg.prefabSources, sources)) return false;
            cfg.prefabInstances = instances.ToArray();
            cfg.prefabSources = sources.ToArray();
            EditorUtility.SetDirty(cfg);
            return true;
        }

        /// <summary>Recorded instance → prefab, for <see cref="Outermost"/>.</summary>
        internal static Dictionary<GameObject, GameObject> Map(OpenWorldSettings cfg)
        {
            var map = new Dictionary<GameObject, GameObject>();
            if (cfg.prefabInstances != null && cfg.prefabSources != null)
                for (int i = 0; i < cfg.prefabInstances.Length && i < cfg.prefabSources.Length; i++)
                    if (cfg.prefabInstances[i] != null) map[cfg.prefabInstances[i]] = cfg.prefabSources[i];
            return map;
        }

        /// <summary>The outermost prefab instance <paramref name="go"/> is part of, or null; its prefab in <paramref name="source"/>.</summary>
        internal static GameObject Outermost(GameObject go, Dictionary<GameObject, GameObject> map, out GameObject source)
        {
            GameObject inst = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
            source = inst != null ? PrefabUtility.GetCorrespondingObjectFromSource(inst) : null;
            if (source != null) return inst;
            inst = null;
            for (Transform t = go.transform; t != null; t = t.parent)
                if (map.TryGetValue(t.gameObject, out GameObject s))
                {
                    inst = t.gameObject;
                    source = s;
                }
            return inst;
        }

        /// <summary>Whether <paramref name="go"/> is a prefab instance or part of one.</summary>
        internal static bool IsPrefabPart(GameObject go, Dictionary<GameObject, GameObject> map)
            => PrefabUtility.IsPartOfPrefabInstance(go) || Outermost(go, map, out _) != null;

        private static bool Same(GameObject[] a, List<GameObject> b)
        {
            if (a == null || a.Length != b.Count) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }
    }
}
