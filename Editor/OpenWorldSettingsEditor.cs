using System.Collections.Generic;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// The editor face of a world: the runtime <see cref="Udon.OpenWorld"/> next to it is hidden from the Inspector (it
    /// stays on the GameObject so other scripts can reference it) and its settings are edited here, with the bake tools.
    /// </summary>
    [CustomEditor(typeof(OpenWorldSettings))]
    public sealed class OpenWorldSettingsEditor : UnityEditor.Editor
    {
        // Written by the bakes; shown nowhere.
        private static readonly HashSet<string> Baked = new HashSet<string>
        {
            "m_Script", "chunkRoots", "impostorRoot", "impostorMaterials", "regionRoot", "entities",
        };

        private Udon.OpenWorld _world;
        private SerializedObject _worldObject;

        /// <summary>The world's <see cref="OpenWorldSettings"/>, added (undoable) when missing.</summary>
        public static OpenWorldSettings Of(Udon.OpenWorld world)
        {
            var s = world.GetComponent<OpenWorldSettings>();
            if (s != null) return s;
            return Application.isPlaying
                ? world.gameObject.AddComponent<OpenWorldSettings>()
                : Undo.AddComponent<OpenWorldSettings>(world.gameObject);
        }

        /// <summary>
        /// Edit scene: gives the world its settings, hides the runtime component from the Inspector and puts back a
        /// world sorted by an older version (chunk roots now only exist in builds and Play mode).
        /// </summary>
        internal static void Prepare(Udon.OpenWorld world)
        {
            if (Application.isPlaying || EditorUtility.IsPersistent(world)) return;
            Of(world);
            if ((world.hideFlags & HideFlags.HideInInspector) == 0)
            {
                world.hideFlags |= HideFlags.HideInInspector;
                EditorUtility.SetDirty(world);
            }
            if (ChunkAssigner.Unpack(world))
                Debug.Log("[OpenWorld] Moved the content of the old Chunk_x_z roots back under " + world.name +
                          ". Chunk roots and impostors are now made only in builds and Play mode (Undo restores them).", world);
        }

        private void OnEnable()
        {
            var settings = (OpenWorldSettings)target;
            if (settings == null) return;
            _world = settings.GetComponent<Udon.OpenWorld>();
            if (_world == null && !Application.isPlaying && !EditorUtility.IsPersistent(settings))
                _world = (Udon.OpenWorld)UdonSharpUndo.AddComponent(settings.gameObject, typeof(Udon.OpenWorld));
            if (_world == null) return;
            Prepare(_world);
            _worldObject = new SerializedObject(_world);
        }

        public override void OnInspectorGUI()
        {
            if (_world == null || _worldObject == null)
            {
                DrawDefaultInspector();
                return;
            }
            EditorGUILayout.HelpBox("Builds and Play mode add the chunks and impostors to this world. The hierarchy stays as " +
                                    "you built it; the gizmo shows the chunks.", MessageType.None);
            if (GUILayout.Button(new GUIContent("Fit Grid To Terrains",
                    "Moves the grid corner to the Terrains under this world or its Content Roots and sets Chunks X / Z to cover them (Chunk Size kept). Children stay where they are.")))
                OpenWorldEditor.FitToTerrains(_world);
            if (GUILayout.Button(new GUIContent("Bake Impostors",
                    "Captures every chunk into hemi-octahedral impostor atlases shown for chunks beyond the mid rings. Save the scene first; re-bake after changing content or lighting.")))
            {
                try { Debug.Log("[OpenWorld] " + ImpostorBaker.Bake(_world), _world); }
                catch (System.Exception e) { Debug.LogError("[OpenWorld] Impostor bake failed: " + e.Message, _world); }
            }
            if (GUILayout.Button(new GUIContent("Validate",
                    "Opens the Validation window: budgets of the busiest window on PC and Quest, rule errors and the heaviest chunks.")))
                ValidationWindow.Open(_world);

            // The runtime component's settings, then the editor-only ones.
            _worldObject.Update();
            SerializedProperty p = _worldObject.GetIterator();
            for (bool enter = true; p.NextVisible(enter); enter = false)
                if (!Baked.Contains(p.name)) EditorGUILayout.PropertyField(p, true);
            _worldObject.ApplyModifiedProperties();
            serializedObject.Update();
            DrawPropertiesExcluding(serializedObject, "m_Script");
            serializedObject.ApplyModifiedProperties();
        }
    }

    /// <summary>Builds and Play mode: OpenWorld Settings, Area and Object are editor data, so they never reach a player or Udon.</summary>
    internal sealed class OpenWorldSettingsStripper : IProcessSceneWithReport
    {
        public int callbackOrder => -1400;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (OpenWorldSettings s in root.GetComponentsInChildren<OpenWorldSettings>(true)) Object.DestroyImmediate(s);
                foreach (OpenWorldArea a in root.GetComponentsInChildren<OpenWorldArea>(true)) Object.DestroyImmediate(a);
                foreach (OpenWorldObject o in root.GetComponentsInChildren<OpenWorldObject>(true)) Object.DestroyImmediate(o);
            }
        }
    }
}
