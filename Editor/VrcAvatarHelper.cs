using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor.Animations;
using UnityEngine;

namespace Mitsuki.AnimTester.Editor
{
    internal static class VrcAvatarHelper
    {
        public struct PlayableLayerItem
        {
            public string label;
            public AnimatorController controller;
        }

        public static List<PlayableLayerItem> GetAvatarPlayableControllers(GameObject go)
        {
            var results = new List<PlayableLayerItem>();
            if (go == null) return results;

            Component descriptor = FindDescriptorInParents(go);
            if (descriptor == null) return results;

            Type type = descriptor.GetType();
            CollectLayers(descriptor, type.GetField("baseAnimationLayers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), results);
            CollectLayers(descriptor, type.GetField("specialAnimationLayers", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), results);
            return results;
        }

        private static Component FindDescriptorInParents(GameObject go)
        {
            Transform current = go.transform;
            while (current != null)
            {
                var comps = current.GetComponents<Component>();
                foreach (var c in comps)
                {
                    if (c != null && c.GetType().FullName == "VRC.SDK3.Avatars.Components.VRCAvatarDescriptor")
                    {
                        return c;
                    }
                }
                current = current.parent;
            }
            return null;
        }

        private static void CollectLayers(Component descriptor, FieldInfo arrayField, List<PlayableLayerItem> results)
        {
            if (arrayField == null) return;
            var array = arrayField.GetValue(descriptor) as Array;
            if (array == null) return;

            foreach (var item in array)
            {
                if (item == null) continue;
                Type itemType = item.GetType();
                var layerTypeField = itemType.GetField("type");
                var isDefaultField = itemType.GetField("isDefault");
                var controllerField = itemType.GetField("animatorController");

                if (controllerField == null) continue;
                var ctrl = controllerField.GetValue(item) as AnimatorController;
                if (ctrl == null) continue;

                bool isDefault = isDefaultField != null && isDefaultField.GetValue(item) is bool b && b;
                if (isDefault) continue;

                string label = layerTypeField != null ? layerTypeField.GetValue(item)?.ToString() ?? ctrl.name : ctrl.name;
                results.Add(new PlayableLayerItem { label = label, controller = ctrl });
            }
        }
    }
}
