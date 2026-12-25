using System;
using System.Linq;
using NUnit.Framework;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// Another Render Pipeline until it is disposed; the project of the tests uses the Built-in one. URP is an optional package, so its
    /// classes are known by name only. Nothing is written to a file.
    /// </summary>
    internal sealed class TestPipeline : IDisposable
    {
        private const string Namespace = "UnityEngine.Rendering.Universal.";

        private readonly RenderPipelineAsset _oldDefault = GraphicsSettings.defaultRenderPipeline;
        private readonly RenderPipelineAsset _oldQuality = QualitySettings.renderPipeline;
        // URP sets these for the whole project when it starts.
        private readonly int _oldAntiAliasing = QualitySettings.antiAliasing;
        private readonly bool _oldCrossFade = QualitySettings.enableLODCrossFade;
        private readonly bool _oldBatching = GraphicsSettings.useScriptableRenderPipelineBatching;
        private readonly bool _oldLinearIntensity = GraphicsSettings.lightsUseLinearIntensity;
        private readonly bool _oldColorTemperature = GraphicsSettings.lightsUseColorTemperature;
        private readonly ScriptableObject _renderer;

        private TestPipeline(string rendererClass)
        {
            _renderer = ScriptableObject.CreateInstance(TypeOf(rendererClass));
            try
            {
                Asset = (RenderPipelineAsset)TypeOf("UniversalRenderPipelineAsset").GetMethod("Create", new[] { TypeOf("ScriptableRendererData") }).Invoke(null, new object[] { _renderer });
                Asset.name = "Test pipeline";
                // As in a project that was made from the template of URP.
                GraphicsSettings.defaultRenderPipeline = Asset;
                QualitySettings.renderPipeline = Asset;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public RenderPipelineAsset Asset { get; }

        public static bool HasUrp => TypeOf("UniversalRenderPipelineAsset") != null;

        /// <param name="name">BuiltIn, URP or URP2D.</param>
        /// <returns>Null for the Built-in Render Pipeline.</returns>
        public static TestPipeline Use(string name)
        {
            if (name == "BuiltIn")
            {
                return null;
            }

            if (!HasUrp)
            {
                Assert.Ignore("The package of URP is not installed.");
            }

            return new TestPipeline(name == "URP2D" ? "Renderer2DData" : "UniversalRendererData");
        }

        public void Dispose()
        {
            GraphicsSettings.defaultRenderPipeline = _oldDefault;
            QualitySettings.renderPipeline = _oldQuality;
            Object.DestroyImmediate(Asset);
            Object.DestroyImmediate(_renderer);
            QualitySettings.antiAliasing = _oldAntiAliasing;
            QualitySettings.enableLODCrossFade = _oldCrossFade;
            GraphicsSettings.useScriptableRenderPipelineBatching = _oldBatching;
            GraphicsSettings.lightsUseLinearIntensity = _oldLinearIntensity;
            GraphicsSettings.lightsUseColorTemperature = _oldColorTemperature;

            // The settings are as in their files again: a test after this one must not take them for unsaved work of the user.
            foreach (var file in new[] { "ProjectSettings/QualitySettings.asset", "ProjectSettings/GraphicsSettings.asset" })
            {
                if (!SettingsSections.Differs(file))
                {
                    foreach (var live in AssetDatabase.LoadAllAssetsAtPath(file).Where(o => o != null))
                    {
                        EditorUtility.ClearDirty(live);
                    }
                }
            }
        }

        private static Type TypeOf(string name)
        {
            return Type.GetType(Namespace + name + ", Unity.RenderPipelines.Universal.Runtime") ?? Type.GetType(Namespace + name + ", Unity.RenderPipelines.Universal.2D.Runtime");
        }
    }
}
