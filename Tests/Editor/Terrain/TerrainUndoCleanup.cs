using NUnit.Framework;
using UnityEditor;

namespace LogicCuteGuy.OpenWorld.Tests
{
    /// <summary>
    /// Same as UndoCleanup in the main test assembly: a SetUpFixture only covers its own assembly, and without it the
    /// runner's undo revert put these tests' "World" back into the user's scene, where its empty impostor bake broke builds.
    /// </summary>
    [SetUpFixture]
    public class TerrainUndoCleanup
    {
        [OneTimeTearDown]
        public void ClearUndo() => Undo.ClearAll();
    }
}
