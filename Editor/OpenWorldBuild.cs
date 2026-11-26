using UdonSharp;
using UdonSharpEditor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LogicCuteGuy.OpenWorld.Editor
{
    /// <summary>
    /// The edit scene keeps its hierarchy as authored. On the scene copy of a build or of Play mode, every OpenWorld
    /// gets its impostor pages placed and Assign To Chunks run (chunk roots, Blocks, terrain trees, entities,
    /// colliders); a build then stops on validation errors. Runs before the other OpenWorld scene processors, which
    /// read what this bakes. The Block data a build uses is written by the pre-build bake (<see cref="ValidationBuildCheck"/>).
    /// </summary>
    internal sealed class OpenWorldBuild : IProcessSceneWithReport
    {
        public int callbackOrder => -2000;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (!scene.IsValid()) return;
            bool any = false;
            BlockBaker.Assets = Application.isPlaying ? BlockBaker.AssetMode.Memory : BlockBaker.AssetMode.Reuse;
            ChunkAssigner.Temp = true; // a scene copy: nothing to undo
            try
            {
                foreach (GameObject root in scene.GetRootGameObjects())
                foreach (Udon.OpenWorld w in root.GetComponentsInChildren<Udon.OpenWorld>(true))
                {
                    any = true;
                    ImpostorBaker.Place(w);
                    int outside = ChunkAssigner.Assign(w);
                    if (outside > 0)
                        Debug.LogWarning("[OpenWorld] " + outside + " object(s) are outside the grid and are never streamed.", w);
                    if (Application.isPlaying) continue;
                    WorldValidator.Report r = WorldValidator.Run(w);
                    if (r.Count(WorldValidator.Level.Error) > 0)
                        throw new BuildFailedException("[OpenWorld] " + w.name + " has validation errors (Tools > OpenWorld > Validation).");
                }
            }
            finally
            {
                BlockBaker.Assets = BlockBaker.AssetMode.Save;
                ChunkAssigner.Temp = false;
            }
            if (!any) return;
            // The Udon programs read the backing UdonBehaviours, not the U# proxies this changed.
            foreach (GameObject root in scene.GetRootGameObjects())
            foreach (UdonSharpBehaviour b in root.GetComponentsInChildren<UdonSharpBehaviour>(true))
            {
                VRC.Udon.UdonBehaviour backing = UdonSharpEditorUtility.GetBackingUdonBehaviour(b);
                if (backing != null && backing.programSource != null) UdonSharpEditorUtility.CopyProxyToUdon(b);
            }
        }
    }
}
