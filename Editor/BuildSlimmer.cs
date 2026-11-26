using System.Collections.Generic;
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
    /// The OpenWorld Settings' Build options, on the scene copy of builds and Play mode (the edit scene and the
    /// material assets are never changed). Strip Detail Maps: every material loses its normal, metallic/specular,
    /// occlusion, height and detail maps and renders flat: Metallic and Smoothness 0, Specular Highlights and
    /// Reflections off (asset materials are swapped for copies, the stream's fallback copies are stripped in place),
    /// so those textures stay out of the world and shaders run their cheapest variants. No Static Batching: clears Batching Static, so
    /// the build carries no combined copy of every static mesh. Runs after the stream's fallback swap.
    /// </summary>
    public sealed class BuildSlimmer : IProcessSceneWithReport
    {
        public int callbackOrder => -1400;

        /// <summary>Texture slots Strip Detail Maps empties, and the Standard shader keywords that sample them.</summary>
        public static readonly string[] Slots =
        {
            "_BumpMap", "_NormalMap", "_DetailNormalMap", "_MetallicGlossMap", "_SpecGlossMap", "_OcclusionMap",
            "_ParallaxMap", "_DetailAlbedoMap", "_DetailMask",
        };
        private static readonly string[] Keywords =
            { "_NORMALMAP", "_METALLICGLOSSMAP", "_SPECGLOSSMAP", "_PARALLAXMAP", "_DETAIL_MULX2" };
        /// <summary>Standard shader floats set to 0 (Metallic, Smoothness, Specular Highlights, Reflections) and the
        /// keywords the two toggles turn on.</summary>
        private static readonly string[] Flat = { "_Metallic", "_Glossiness", "_GlossMapScale", "_SpecularHighlights", "_GlossyReflections" };
        private static readonly string[] FlatKeywords = { "_SPECULARHIGHLIGHTS_OFF", "_GLOSSYREFLECTIONS_OFF" };
        /// <summary>Specular setup colour, set to black: without its map a bright one leaves no diffuse (energy
        /// conservation) and, with reflections off, the surface renders flat grey whatever its albedo.</summary>
        private const string SpecColor = "_SpecColor";

        // Read by ReadFlags before OpenWorldBuild (-2000) removes the settings component.
        internal static bool strip, unbatch;
        internal static int repeatedUses;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (!scene.IsValid()) return;
            if (strip) Strip(scene);
            if (unbatch) Unbatch(scene);
            else if (repeatedUses > 0) UnbatchRepeated(scene, repeatedUses);
        }

        internal sealed class ReadFlags : IProcessSceneWithReport
        {
            public int callbackOrder => -2100;

            public void OnProcessScene(Scene scene, BuildReport report)
            {
                strip = unbatch = false;
                repeatedUses = 0;
                if (!scene.IsValid()) return;
                foreach (GameObject root in scene.GetRootGameObjects())
                foreach (OpenWorldSettings cfg in root.GetComponentsInChildren<OpenWorldSettings>(true))
                {
                    strip |= cfg.stripDetailMaps;
                    unbatch |= cfg.noStaticBatching;
                    if (cfg.unbatchRepeatedMeshes > 0 && (repeatedUses == 0 || cfg.unbatchRepeatedMeshes < repeatedUses))
                        repeatedUses = cfg.unbatchRepeatedMeshes;
                }
            }
        }

        /// <summary>Returns how many materials were stripped.</summary>
        public static int Strip(Scene scene)
        {
            var map = new Dictionary<Material, Material>();
            Material Stripped(Material m)
            {
                if (m == null || !NeedsStrip(m)) return m;
                if (map.TryGetValue(m, out Material copy)) return copy;
                copy = EditorUtility.IsPersistent(m) ? new Material(m) { name = m.name + " (stripped)" } : m;
                foreach (string slot in Slots)
                    if (copy.HasProperty(slot)) copy.SetTexture(slot, null);
                foreach (string k in Keywords) copy.DisableKeyword(k);
                foreach (string f in Flat)
                    if (copy.HasProperty(f)) copy.SetFloat(f, 0f);
                if (copy.HasProperty(SpecColor)) copy.SetColor(SpecColor, Color.black);
                if (copy.HasProperty("_SpecularHighlights"))
                    foreach (string k in FlatKeywords) copy.EnableKeyword(k);
                map[m] = copy;
                return copy;
            }
            bool Swap(Material[] mats)
            {
                if (mats == null) return false;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material s = Stripped(mats[i]);
                    if (s != mats[i]) changed = true;
                    mats[i] = s;
                }
                return changed;
            }

            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
                {
                    Material[] mats = r.sharedMaterials;
                    if (Swap(mats)) r.sharedMaterials = mats;
                }
                foreach (Udon.OpenWorld w in root.GetComponentsInChildren<Udon.OpenWorld>(true))
                    if (Swap(w.blockMaterials)) Sync(w);
                foreach (Udon.OpenWorldStream s in root.GetComponentsInChildren<Udon.OpenWorldStream>(true))
                    if (Swap(s.targetMaterials)) Sync(s);
            }
            StreamData.Editor.StreamExporter.SwapDynamicMaterials(scene, map);
            return map.Count;
        }

        private static bool NeedsStrip(Material m)
        {
            foreach (string slot in Slots)
                if (m.HasProperty(slot) && m.GetTexture(slot) != null) return true;
            foreach (string f in Flat)
                if (m.HasProperty(f) && m.GetFloat(f) != 0f) return true;
            return m.HasProperty(SpecColor) && m.GetColor(SpecColor) != Color.black;
        }

        /// <summary>Returns how many objects lost Batching Static.</summary>
        public static int Unbatch(Scene scene)
        {
            int n = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                StaticEditorFlags f = GameObjectUtility.GetStaticEditorFlags(t.gameObject);
                if ((f & StaticEditorFlags.BatchingStatic) == 0) continue;
                GameObjectUtility.SetStaticEditorFlags(t.gameObject, f & ~StaticEditorFlags.BatchingStatic);
                n++;
            }
            return n;
        }

        /// <summary>Clears Batching Static on renderers whose mesh at least <paramref name="minUses"/> batched renderers
        /// share, so the combined meshes don't carry a copy per instance. Returns how many objects changed.</summary>
        public static int UnbatchRepeated(Scene scene, int minUses)
        {
            var users = new Dictionary<Mesh, List<GameObject>>();
            foreach (GameObject root in scene.GetRootGameObjects())
            foreach (MeshRenderer r in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if ((GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.BatchingStatic) == 0) continue;
                MeshFilter mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                if (!users.TryGetValue(mf.sharedMesh, out List<GameObject> list)) users[mf.sharedMesh] = list = new List<GameObject>();
                list.Add(r.gameObject);
            }
            int n = 0;
            foreach (List<GameObject> list in users.Values)
            {
                if (list.Count < minUses) continue;
                foreach (GameObject go in list)
                {
                    StaticEditorFlags f = GameObjectUtility.GetStaticEditorFlags(go);
                    GameObjectUtility.SetStaticEditorFlags(go, f & ~StaticEditorFlags.BatchingStatic);
                    n++;
                }
            }
            return n;
        }

        private static void Sync(UdonSharpBehaviour b)
        {
            VRC.Udon.UdonBehaviour backing = UdonSharpEditorUtility.GetBackingUdonBehaviour(b);
            if (backing != null && backing.programSource != null) UdonSharpEditorUtility.CopyProxyToUdon(b);
        }
    }
}
