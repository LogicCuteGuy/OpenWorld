using System.Linq;
using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>Tools > OpenWorld > Validation: budgets of the busiest window, rule errors and the heaviest chunks.</summary>
    internal sealed class ValidationWindow : EditorWindow
    {
        private Udon.OpenWorld _world;
        private WorldValidator.Report _report;
        private Vector2 _scroll;

        [MenuItem("Tools/OpenWorld/Validation")]
        public static void Open() => Open(Object.FindObjectOfType<Udon.OpenWorld>());

        public static void Open(Udon.OpenWorld world)
        {
            var win = GetWindow<ValidationWindow>("OpenWorld Validation");
            win._world = world;
            win.Run();
        }

        /// <summary>Validates the chunk layout a build gets (sorted for the check, then undone).</summary>
        private void Run()
        {
            _report = null;
            if (_world != null) ChunkAssigner.WithTempAssign(_world, true, () => _report = WorldValidator.Run(_world));
        }

        private void OnGUI()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                _world = (Udon.OpenWorld)EditorGUILayout.ObjectField(_world, typeof(Udon.OpenWorld), true);
                if (GUILayout.Button("Validate", GUILayout.Width(80))) Run();
            }
            if (_report == null)
            {
                EditorGUILayout.HelpBox("Pick a OpenWorld and click Validate.", MessageType.Info);
                return;
            }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.LabelField("Busiest active window (all chunks in view)", EditorStyles.boldLabel);
            foreach (var b in new[] { _report.pc, _report.quest })
            {
                string where = b.worstChunk < 0 ? "" : " around chunk " + (b.worstChunk % _world.chunksX) + "," + (b.worstChunk / _world.chunksX);
                EditorGUILayout.HelpBox(
                    b.name + " (" + b.rings + " rings" + where + ")\n" +
                    "Draw calls  " + b.draws + " / " + b.drawLimit + "\n" +
                    "Triangles   " + b.tris.ToString("N0") + " / " + b.trisLimit.ToString("N0") + "\n" +
                    "Textures    " + WorldValidator.Mb(b.textureBytes) + " (as imported for the active platform)\n" +
                    "Streamed    " + WorldValidator.Mb(b.streamedBytes) + " / " + WorldValidator.Mb(b.streamedLimit),
                    b.Ok ? MessageType.Info : MessageType.Warning);
            }
            EditorGUILayout.LabelField("Terrains, Dig Zones, entities and avatars are not counted. Budgets are starting values; profile on a Quest.", EditorStyles.miniLabel);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Issues (" + _report.Count(WorldValidator.Level.Error) + " errors, " + _report.Count(WorldValidator.Level.Warning) + " warnings)", EditorStyles.boldLabel);
            if (_report.issues.Count == 0) EditorGUILayout.LabelField("None.");
            foreach (var i in _report.issues.OrderByDescending(i => i.level))
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.HelpBox(i.message, i.level == WorldValidator.Level.Error ? MessageType.Error : MessageType.Warning);
                    if (i.context != null && GUILayout.Button("Select", GUILayout.Width(60), GUILayout.Height(38)))
                    {
                        Selection.activeObject = i.context;
                        EditorGUIUtility.PingObject(i.context);
                    }
                }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Heaviest chunks", EditorStyles.boldLabel);
            var heavy = Enumerable.Range(0, _report.tris.Length).Where(c => _report.draws[c] + _report.blocks[c] > 0)
                .OrderByDescending(c => _report.tris[c]).Take(20);
            foreach (int c in heavy)
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField("Chunk " + (c % _world.chunksX) + "," + (c / _world.chunksX), GUILayout.Width(90));
                    EditorGUILayout.LabelField(_report.draws[c] + " draws  " + _report.tris[c].ToString("N0") + " tris  " +
                        _report.blocks[c] + " Blocks  " + WorldValidator.Mb(_report.textureBytes[c]));
                    if (GUILayout.Button("Select", GUILayout.Width(60)))
                        Selection.objects = ChunkAssigner.Partition(_world, out _).Where(p => p.chunk == c)
                            .Select(p => (Object)p.item.gameObject).ToArray();
                }
            EditorGUILayout.EndScrollView();
        }
    }

    /// <summary>
    /// Before a VRChat build, per OpenWorld: Bake Impostors when Bake On Build is on (then saves the scene), and the
    /// pre-build bake: the build's chunk layout is made once in the edit scene, validated and undone, leaving the Block
    /// data assets the build uses (<see cref="OpenWorldBuild"/>), and the prefab record (<see cref="PrefabSources"/>,
    /// the scene is saved when it changed). Validation errors stop the build; warnings only log.
    /// </summary>
    internal sealed class ValidationBuildCheck : VRC.SDKBase.Editor.BuildPipeline.IVRCSDKBuildRequestedCallback
    {
        public int callbackOrder => 0;

        public bool OnBuildRequested(VRC.SDKBase.Editor.BuildPipeline.VRCSDKRequestedBuildType requestedBuildType)
        {
            bool ok = true;
            bool baked = false;
            foreach (Udon.OpenWorld w in Object.FindObjectsOfType<Udon.OpenWorld>())
            {
                WorldValidator.Report report = null;
                try
                {
                    if (OpenWorldSettingsEditor.Of(w).bakeOnBuild)
                    {
                        Debug.Log("[OpenWorld] Bake on build: " + ImpostorBaker.Bake(w), w);
                        baked = true;
                    }
                    // The build reads the scene file, whose copy has no prefab links: it needs the record saved.
                    baked |= PrefabSources.Record(w);
                    ChunkAssigner.WithTempAssign(w, true, () => report = WorldValidator.Run(w));
                }
                catch (System.Exception e)
                {
                    Debug.LogError("[OpenWorld] Pre-build bake failed: " + e.Message, w);
                    return false;
                }
                foreach (var i in report.issues)
                {
                    if (i.level == WorldValidator.Level.Error) Debug.LogError("[OpenWorld] " + i.message, i.context);
                    else Debug.LogWarning("[OpenWorld] " + i.message, i.context);
                }
                if (report.Count(WorldValidator.Level.Error) > 0) ok = false;
            }
            AssetDatabase.SaveAssets();
            if (baked) UnityEditor.SceneManagement.EditorSceneManager.SaveOpenScenes();
            if (!ok) Debug.LogError("[OpenWorld] Build stopped: fix the errors above (Tools > OpenWorld > Validation).");
            return ok;
        }
    }
}
