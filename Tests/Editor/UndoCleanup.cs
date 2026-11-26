using NUnit.Framework;
using UnityEditor;

namespace LogicCuteGuy.OpenWorld.Tests
{
    /// <summary>
    /// The tests record undo steps on objects in the test runner's temporary scenes. After the run the runner reloads
    /// the user's scenes and reverts its undo history, and steps pointing at those unloaded objects brought test
    /// "World" objects back into the user's scene and once crashed Unity. Clearing the history after the last test
    /// leaves the runner nothing stale to revert.
    /// </summary>
    [SetUpFixture]
    public class UndoCleanup
    {
        [OneTimeTearDown]
        public void ClearUndo() => Undo.ClearAll();
    }
}
