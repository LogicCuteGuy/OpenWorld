using LogicCuteGuy.OpenWorld.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LogicCuteGuy.OpenWorld.Tests
{
    public class BuildSlimmerTests
    {
        // A bright _SpecColor with its map stripped leaves no diffuse: the surface renders flat grey, hiding its albedo.
        [Test]
        public void Strip_SpecularSetup_ClearsSpecColor()
        {
            var mat = new Material(Shader.Find("Standard (Specular setup)"));
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                mat.SetFloat("_Glossiness", 0f);
                mat.SetFloat("_GlossMapScale", 0f);
                mat.SetFloat("_SpecularHighlights", 0f);
                mat.SetFloat("_GlossyReflections", 0f);
                mat.SetColor("_SpecColor", Color.white); // the only thing left to strip
                go.GetComponent<Renderer>().sharedMaterial = mat;

                BuildSlimmer.Strip(SceneManager.GetActiveScene());

                Assert.AreEqual(Color.black, mat.GetColor("_SpecColor"));
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(mat);
            }
        }
    }
}
