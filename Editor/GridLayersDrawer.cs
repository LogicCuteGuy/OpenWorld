using UnityEditor;
using UnityEngine;

namespace LogicCuteGuy.OpenWorld.Editor
{
    [CustomPropertyDrawer(typeof(GridLayersAttribute))]
    internal sealed class GridLayersDrawer : PropertyDrawer
    {
        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            var cfg = property.serializedObject.targetObject as OpenWorldSettings;
            GridLayer[] layers = cfg != null ? GridBaker.LayersOf(cfg) : GridLayer.Defaults();
            var names = new string[layers.Length];
            for (int l = 0; l < names.Length; l++) names[l] = l + " " + layers[l].name;
            EditorGUI.BeginProperty(position, label, property);
            EditorGUI.BeginChangeCheck();
            int mask = EditorGUI.MaskField(position, label, property.intValue, names);
            if (EditorGUI.EndChangeCheck()) property.intValue = mask & ((1 << names.Length) - 1);
            EditorGUI.EndProperty();
        }
    }
}
