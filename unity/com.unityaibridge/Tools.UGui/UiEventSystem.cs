#nullable enable

using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
#if UAB_INPUT_SYSTEM
using UnityEngine.InputSystem.UI;
#endif

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>The EventSystem, without which no element of uGUI reacts, and its input module for the input that the project has turned on.</summary>
    internal static class UiEventSystem
    {
        /// <summary>The class of the module that works with the active input of the project (Player Settings > Active Input Handling).</summary>
        public static System.Type ModuleType()
        {
#if UAB_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            return typeof(InputSystemUIInputModule);
#else
            return typeof(StandaloneInputModule);
#endif
        }

        /// <summary>All of the open scenes, also those that are switched off.</summary>
        public static List<EventSystem> InScenes()
        {
            var scenes = SceneAccess.Loaded();
            return Object.FindObjectsByType<EventSystem>(FindObjectsInactive.Include, FindObjectsSortMode.InstanceID)
                .Where(s => scenes.Contains(s.gameObject.scene)).ToList();
        }

        public static EventSystem Create(Scene scene)
        {
            var go = new GameObject("EventSystem");
            if (go.scene != scene)
            {
                SceneManager.MoveGameObjectToScene(go, scene);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create EventSystem");
            var system = go.AddComponent<EventSystem>();
            go.AddComponent(ModuleType());
            return system;
        }

        /// <returns>Why the input does not reach the UI, as a sentence; null when the module fits the input of the project.</returns>
        public static string? ModuleProblem(EventSystem system)
        {
            var modules = system.GetComponents<BaseInputModule>().Where(m => m != null && m.enabled).ToList();
            if (modules.Count == 0)
            {
                return $"The EventSystem '{system.name}' has no input module that is turned on: add {ModuleType().Name}.";
            }

#if !ENABLE_LEGACY_INPUT_MANAGER
            if (modules.All(m => m is StandaloneInputModule))
            {
                return $"The EventSystem '{system.name}' has a StandaloneInputModule, which works only with the old input, and that is turned off in this project: "
                       + $"replace it with {ModuleType().Name}.";
            }
#endif
#if UAB_INPUT_SYSTEM && !ENABLE_INPUT_SYSTEM
            if (modules.All(m => m is InputSystemUIInputModule))
            {
                return $"The EventSystem '{system.name}' has an InputSystemUIInputModule, and the new input is turned off in this project: "
                       + $"replace it with {ModuleType().Name}.";
            }
#endif
            return null;
        }
    }
}
