// adds Reset context menu to inspector fields to most scripts (not all unity components are supported)

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Presets;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityLibrary.EditorTools
{
    [InitializeOnLoad]
    internal static class InspectorPropertyReset
    {
        static InspectorPropertyReset()
        {
            EditorApplication.contextualPropertyMenu -= AddMenu;
            EditorApplication.contextualPropertyMenu += AddMenu;
            AssemblyReloadEvents.beforeAssemblyReload -= Unsubscribe;
            AssemblyReloadEvents.beforeAssemblyReload += Unsubscribe;
        }

        private static void Unsubscribe()
        {
            EditorApplication.contextualPropertyMenu -= AddMenu;
            AssemblyReloadEvents.beforeAssemblyReload -= Unsubscribe;
        }

        private static void AddMenu(GenericMenu menu, SerializedProperty property)
        {
            if (property == null || !property.editable || IsInternal(property.propertyPath))
                return;

            Object[] targets = property.serializedObject.targetObjects;
            if (targets.Length == 0)
                return;

            foreach (Object target in targets)
                if (!(target is Component) && !(target is ScriptableObject))
                    return;

            string path = property.propertyPath;
            string label = property.displayName;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                menu.AddDisabledItem(new GUIContent("Reset (Edit Mode only)"));
                return;
            }

            bool rotation = targets[0] is Transform && IsRotationPath(path);
            // W is a raw quaternion component, not an Inspector Euler axis.
            if (rotation && path.EndsWith(".w", StringComparison.Ordinal))
                return;
            int axis = rotation ? RotationAxis(path) : -1;
            AddItem(menu, "Reset", targets, path, label, axis);

            if (rotation)
            {
                if (axis < 0)
                    AddAxisItems(menu, targets, path, label, 3);
                return;
            }

            int count = 0;
            switch (property.propertyType)
            {
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector2Int: count = 2; break;
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector3Int: count = 3; break;
                case SerializedPropertyType.Vector4: count = 4; break;
            }
            if (count > 0)
                AddAxisItems(menu, targets, path, label, count);
        }

        private static void AddAxisItems(GenericMenu menu, Object[] targets,
            string path, string label, int count)
        {
            const string names = "XYZW";
            for (int i = 0; i < count; i++)
                AddItem(menu, "Reset " + names[i], targets, path, label, i);
        }

        private static void AddItem(GenericMenu menu, string title, Object[] targets,
            string path, string label, int axis)
        {
            // Capture paths and objects, not a transient SerializedProperty.
            menu.AddItem(new GUIContent(title), false,
                () => ResetTargets(targets, path, label, axis));
        }

        private static bool IsInternal(string path)
        {
            string root = path.Split('.')[0];
            switch (root)
            {
                case "m_Script":
                case "m_GameObject":
                case "m_ObjectHideFlags":
                case "m_CorrespondingSourceObject":
                case "m_PrefabInstance":
                case "m_PrefabAsset":
                case "m_Father":
                case "m_Children":
                case "m_RootOrder":
                case "m_ConstrainProportionsScale":
                    return true;
                default: return false;
            }
        }

        private static bool IsRotationPath(string path)
        {
            return path == "m_LocalRotation" || path.StartsWith("m_LocalRotation.", StringComparison.Ordinal)
                || path == "m_LocalEulerAnglesHint" || path.StartsWith("m_LocalEulerAnglesHint.", StringComparison.Ordinal);
        }

        private static int RotationAxis(string path)
        {
            if (path.EndsWith(".x", StringComparison.Ordinal)) return 0;
            if (path.EndsWith(".y", StringComparison.Ordinal)) return 1;
            if (path.EndsWith(".z", StringComparison.Ordinal)) return 2;
            return -1;
        }

        private static void ResetTargets(Object[] targets, string path, string label, int axis)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return;

            string undoName = "Reset " + label + (axis >= 0 ? " " + "XYZW"[axis] : "");
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(undoName);

            try
            {
                foreach (Object target in targets)
                {
                    if (!target)
                        continue;
                    try
                    {
                        ResetOne(target, path, axis);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("Cannot reset " + path + " on " + target.name
                            + ": " + ex.Message, target);
                    }
                }
            }
            finally
            {
                Undo.SetCurrentGroupName(undoName);
                Undo.CollapseUndoOperations(group);
            }
        }

        private static void ResetOne(Object target, string path, int axis)
        {
            using (var defaults = new DefaultInstance(target))
            using (var source = new SerializedObject(defaults.Value))
            using (var destination = new SerializedObject(target))
            {
                source.Update();
                destination.Update();
                if (target is Transform && IsRotationPath(path))
                {
                    ResetRotation(source, destination, axis);
                }
                else
                {
                    string actualPath = axis >= 0 ? path + "." + "xyzw"[axis] : path;
                    SerializedProperty from = source.FindProperty(actualPath);
                    SerializedProperty to = destination.FindProperty(actualPath);
                    if (from == null || to == null || !to.editable || from.propertyType != to.propertyType)
                        throw new InvalidOperationException("No matching editable default property exists.");

                    if (from.propertyType == SerializedPropertyType.ExposedReference)
                        throw new NotSupportedException("Exposed references require an external binding context.");

                    // This copies only the matching property, not the component.
                    destination.CopyFromSerializedProperty(from);
                    to = destination.FindProperty(actualPath);
                    RemapTemporaryReferences(to, defaults, target);
                }

                if (destination.ApplyModifiedProperties())
                {
                    if (PrefabUtility.IsPartOfPrefabInstance(target))
                        PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                }
            }
        }

        private static void ResetRotation(SerializedObject source, SerializedObject destination, int axis)
        {
            SerializedProperty from = source.FindProperty("m_LocalRotation");
            SerializedProperty to = destination.FindProperty("m_LocalRotation");
            if (from == null || to == null || !to.editable)
                throw new InvalidOperationException("Rotation property is not editable.");

            Vector3 euler = ReadEuler(destination, to.quaternionValue);
            Vector3 defaultEuler = ReadEuler(source, from.quaternionValue);
            if (axis < 0)
            {
                to.quaternionValue = from.quaternionValue;
                euler = defaultEuler;
            }
            else
            {
                euler[axis] = defaultEuler[axis];
                to.quaternionValue = Quaternion.Euler(euler);
            }

            // Keep the Inspector's Euler representation where possible.
            SerializedProperty hint = destination.FindProperty("m_LocalEulerAnglesHint");
            if (hint != null)
                hint.vector3Value = euler;
        }

        private static Vector3 ReadEuler(SerializedObject serialized, Quaternion rotation)
        {
            SerializedProperty hint = serialized.FindProperty("m_LocalEulerAnglesHint");
            if (hint != null)
            {
                Vector3 euler = hint.vector3Value;
                if (Quaternion.Angle(Quaternion.Euler(euler), rotation) < 0.1f)
                    return euler;
            }
            return rotation.eulerAngles;
        }

        private static void RemapTemporaryReferences(SerializedProperty property,
            DefaultInstance defaults, Object target)
        {
            if (property == null)
                throw new InvalidOperationException("Copied property no longer exists.");

            // Traverse only the copied subtree. Avoid managed-reference cycles.
            using (SerializedProperty cursor = property.Copy())
            using (SerializedProperty end = cursor.GetEndProperty(true))
            {
                var visited = new HashSet<long>();
                bool more;
                do
                {
                    bool enter = cursor.hasChildren;
                    if (cursor.propertyType == SerializedPropertyType.ManagedReference)
                        enter = enter && cursor.managedReferenceValue != null
                            && visited.Add(cursor.managedReferenceId);

                    if (cursor.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        Object value = cursor.objectReferenceValue;
                        if (value && value == defaults.Value)
                            cursor.objectReferenceValue = target;
                        else if (value && defaults.Owns(value))
                        {
                            Object mapped = null;
                            if (target is Component component)
                            {
                                if (value == defaults.Root)
                                    mapped = component.gameObject;
                                else if (value is Component temp && temp.gameObject == defaults.Root)
                                    mapped = component.GetComponent(temp.GetType());
                            }
                            if (!mapped)
                                throw new InvalidOperationException("Default references a temporary object with no matching target.");
                            cursor.objectReferenceValue = mapped;
                        }
                    }
                    more = cursor.Next(enter);
                }
                while (more && !SerializedProperty.EqualContents(cursor, end));
            }
        }

        private sealed class DefaultInstance : IDisposable
        {
            private Scene scene;
            public GameObject Root { get; private set; }
            public Object Value { get; private set; }

            public DefaultInstance(Object target)
            {
                try
                {
                    if (target is Component component)
                    {
                        scene = EditorSceneManager.NewPreviewScene();
                        Root = ObjectFactory.CreateGameObject(scene, HideFlags.HideAndDontSave,
                            "Inspector Property Defaults");
                        Root.SetActive(false);

                        // Some components require a RectTransform rather than a Transform.
                        if (component.transform is RectTransform)
                            Root.AddComponent<RectTransform>();

                        if (component is Transform)
                        {
                            Value = Root.transform;
                            // Start from intrinsic Transform defaults before applying presets.
                            Root.transform.localPosition = Vector3.zero;
                            Root.transform.localRotation = Quaternion.identity;
                            Root.transform.localScale = Vector3.one;
                        }
                        else
                            Value = Root.AddComponent(target.GetType());
                    }
                    else
                    {
                        Value = ScriptableObject.CreateInstance(target.GetType());
                        if (Value)
                            Value.hideFlags = HideFlags.HideAndDontSave;
                    }

                    if (!Value)
                        throw new InvalidOperationException("Could not create an instance of " + target.GetType().Name);

                    // Use the real target for preset filters, not the temporary object's name.
                    foreach (Preset preset in Preset.GetDefaultPresetsForObject(target))
                        if (preset && !preset.ApplyTo(Value))
                            throw new InvalidOperationException("Could not apply default preset " + preset.name);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public bool Owns(Object value)
            {
                if (!scene.IsValid())
                    return false;
                if (value is GameObject go)
                    return go.scene == scene;
                if (value is Component component)
                    return component.gameObject.scene == scene;
                return false;
            }

            public void Dispose()
            {
                try
                {
                    if (Root)
                    {
                        // The factory can register creation undo. Remove only temp records.
                        foreach (Component component in Root.GetComponentsInChildren<Component>(true))
                            if (component)
                                Undo.ClearUndo(component);
                        Undo.ClearUndo(Root);
                        Object.DestroyImmediate(Root);
                    }
                    else if (Value is ScriptableObject && Value)
                    {
                        Undo.ClearUndo(Value);
                        Object.DestroyImmediate(Value);
                    }
                }
                finally
                {
                    if (scene.IsValid())
                        EditorSceneManager.ClosePreviewScene(scene);
                    Value = null;
                    Root = null;
                    scene = default;
                }
            }
        }
    }
}
