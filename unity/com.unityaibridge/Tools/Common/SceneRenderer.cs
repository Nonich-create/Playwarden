#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>Turns cameras and the Game View into PNG files. Main thread only.</summary>
    internal static class SceneRenderer
    {
        private const int Samples = 4;
        private static string? _loggedTexture;
        private const float FieldOfView = 50;

        // Some space around the object.
        private const float Margin = 1.1f;

        /// <summary>Renders what the camera sees, without changing the camera.</summary>
        public static byte[] Render(Camera camera, int width, int height)
        {
            var picture = Capture(camera, width, height);
            try
            {
                return picture.EncodeToPNG();
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }
        }

        /// <summary>The pixels of what the camera sees, without changing the camera. The caller destroys the texture.</summary>
        public static Texture2D Capture(Camera camera, int width, int height)
        {
            var texture = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, Samples);
            var oldTarget = camera.targetTexture;
            var oldAsync = ShaderUtil.allowAsyncCompilation;
            try
            {
                // Otherwise objects whose shaders are not compiled yet are drawn in cyan.
                ShaderUtil.allowAsyncCompilation = false;
                Canvas.ForceUpdateCanvases();
                camera.targetTexture = texture;
                camera.Render();
                if (GraphicsSettings.currentRenderPipeline != null)
                {
                    // URP draws a material whose shader variant is compiled during this very picture with another variant, such as one without emission.
                    camera.Render();
                }

                return ReadPixels(texture);
            }
            finally
            {
                camera.targetTexture = oldTarget;
                ShaderUtil.allowAsyncCompilation = oldAsync;
                RenderTexture.ReleaseTemporary(texture);
            }
        }

        /// <summary>Calls the function with a camera that is in no scene and leaves no trace.</summary>
        public static T WithCamera<T>(Func<Camera, T> use)
        {
            var go = new GameObject("AI Bridge Camera") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                var camera = go.AddComponent<Camera>();
                camera.enabled = false;
                camera.fieldOfView = FieldOfView;
                return use(camera);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        /// <summary>Hides everything but the object and its children while the action runs. The scene does not count as changed: these switches are never saved.</summary>
        public static void DrawOnly(GameObject root, Action action)
        {
            var renderers = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None)
                .Where(r => !r.forceRenderingOff && !r.transform.IsChildOf(root.transform)).ToList();
            var terrains = Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None)
                .Where(t => !t.transform.IsChildOf(root.transform)).Select(t => (Terrain: t, t.drawHeightmap, t.drawTreesAndFoliage)).ToList();
            try
            {
                renderers.ForEach(r => r.forceRenderingOff = true);
                foreach (var (terrain, _, _) in terrains)
                {
                    terrain.drawHeightmap = false;
                    terrain.drawTreesAndFoliage = false;
                }

                action();
            }
            finally
            {
                foreach (var renderer in renderers.Where(r => r != null))
                {
                    renderer.forceRenderingOff = false;
                }

                foreach (var (terrain, heightmap, trees) in terrains.Where(t => t.Terrain != null))
                {
                    terrain.drawHeightmap = heightmap;
                    terrain.drawTreesAndFoliage = trees;
                }
            }
        }

        /// <summary>Puts the camera where the whole sphere around the bounds is in the picture.</summary>
        /// <param name="yaw">Direction of the look around the vertical axis: 0 is along +Z, 90 along +X.</param>
        /// <param name="pitch">How steeply the camera looks down.</param>
        /// <param name="hideFront">Cut away what stands between the camera and the bounds.</param>
        public static void Frame(Camera camera, Bounds bounds, float yaw, float pitch, float aspect, bool hideFront)
        {
            var radius = Mathf.Max(bounds.extents.magnitude, 0.01f) * Margin;
            var vertical = camera.fieldOfView * Mathf.Deg2Rad / 2;
            var narrow = Mathf.Min(vertical, Mathf.Atan(Mathf.Tan(vertical) * aspect));
            var distance = radius / Mathf.Sin(narrow);
            var rotation = Quaternion.Euler(pitch, yaw, 0);
            camera.transform.SetPositionAndRotation(bounds.center - rotation * Vector3.forward * distance, rotation);
            camera.nearClipPlane = hideFront ? distance - radius : Mathf.Min(0.3f, (distance - radius) / 2);
            camera.farClipPlane = Mathf.Max(1000, distance + radius * 10);
        }

        /// <summary>Makes the camera see what the Scene window shows.</summary>
        public static void LookAs(Camera camera, SceneView window, float aspect)
        {
            // Nothing from the camera of the window, also not through window.cameraDistance: it follows only when the window
            // is drawn, and its tab may be hidden. A window switched to 2D meanwhile would give a distance near infinity.
            var size = Mathf.Max(window.size, 0.0001f);
            var far = Mathf.Clamp(size * 2000, 1000, 1e9f);
            float distance;
            camera.orthographic = window.orthographic;
            if (window.orthographic)
            {
                distance = size * 2;
                camera.orthographicSize = aspect < 1 ? size / aspect : size;
                // In 2D everything is shown, also what is behind the camera.
                camera.nearClipPlane = -far;
            }
            else
            {
                // Like Unity: the angle is the vertical one, and a narrow window gets a wider angle.
                var half = window.cameraSettings.fieldOfView * Mathf.Deg2Rad / 2;
                distance = size / Mathf.Sin(half);
                camera.fieldOfView = Mathf.Atan(Mathf.Tan(half) / Mathf.Min(1, aspect)) * 2 * Mathf.Rad2Deg;
                camera.nearClipPlane = Mathf.Max(far * 0.000005f, 0.01f);
            }

            camera.farClipPlane = far;
            camera.transform.SetPositionAndRotation(window.pivot - window.rotation * Vector3.forward * distance, window.rotation);
        }

        /// <summary>The size of everything visible in the objects, or null when they show nothing.</summary>
        public static Bounds? BoundsOf(params GameObject[] objects)
        {
            return BoundsOf(false, objects);
        }

        /// <summary>
        /// As <see cref="BoundsOf(GameObject[])"/>, for an object that has just been put into a pose: Unity updates the bounds of a skinned mesh
        /// only later, and they need not hold the pose, so the mesh is made in its pose.
        /// </summary>
        public static Bounds? PosedBoundsOf(GameObject root)
        {
            return BoundsOf(root.GetComponentsInChildren<Renderer>(), root.GetComponentsInChildren<Terrain>(), true);
        }

        /// <param name="includeInactive">Also count what would be visible if the objects and their children were active.</param>
        public static Bounds? BoundsOf(bool includeInactive, params GameObject[] objects)
        {
            return BoundsOf(
                objects.SelectMany(o => o.GetComponentsInChildren<Renderer>(includeInactive)), objects.SelectMany(o => o.GetComponentsInChildren<Terrain>(includeInactive)), false);
        }

        private static Bounds? BoundsOf(IEnumerable<Renderer> visible, IEnumerable<Terrain> ground, bool posed)
        {
            var renderers = visible.Where(r => r.enabled).Select(r => posed && r is SkinnedMeshRenderer skin && skin.sharedMesh != null ? BakedBounds(skin) : r.bounds);
            var terrains = ground
                .Where(t => t.enabled && t.terrainData != null)
                .Select(t => new Bounds(t.terrainData.bounds.center + t.transform.position, t.terrainData.bounds.size));
            Bounds? all = null;
            foreach (var bounds in renderers.Concat(terrains))
            {
                if (all == null)
                {
                    all = bounds;
                }
                else
                {
                    var sum = all.Value;
                    sum.Encapsulate(bounds);
                    all = sum;
                }
            }

            return all;
        }

        private static Bounds BakedBounds(SkinnedMeshRenderer skin)
        {
            var mesh = new Mesh();
            try
            {
                skin.BakeMesh(mesh, true);
                mesh.RecalculateBounds();
                var matrix = skin.transform.localToWorldMatrix;
                var corner = mesh.bounds.extents;
                var bounds = new Bounds(matrix.MultiplyPoint3x4(mesh.bounds.center), Vector3.zero);
                for (var i = 0; i < 8; i++)
                {
                    bounds.Encapsulate(matrix.MultiplyPoint3x4(
                        mesh.bounds.center + new Vector3((i & 1) == 0 ? -corner.x : corner.x, (i & 2) == 0 ? -corner.y : corner.y, (i & 4) == 0 ? -corner.z : corner.z)));
                }

                return mesh.vertexCount == 0 ? skin.bounds : bounds;
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        /// <summary>Whether a Game View window is open.</summary>
        public static bool HasGameView()
        {
            return FindGameView(out _, out _, out _) != null;
        }

        /// <summary>
        /// What the Game View shows now, with the overlay UI: its own render texture, drawn anew. When its tab is behind another
        /// one, it is brought to the front: Unity draws only visible tabs. Do not keep or change the texture.
        /// </summary>
        /// <returns>Null when there is no Game View or this version of Unity does not give its picture.</returns>
        public static RenderTexture? GameViewTexture()
        {
            var view = FindGameView(out var field, out var repaint, out _);
            if (view == null || field == null || repaint == null)
            {
                return null;
            }

            if (!view.hasFocus && !IsVisible(view))
            {
                view.ShowTab();
            }

            // UI elements rebuild themselves in the player loop, which has not run since the last command.
            Canvas.ForceUpdateCanvases();
            repaint.Invoke(view, null);
            if (ShaderUtil.anythingCompiling)
            {
                // What has just been drawn is partly cyan. Cameras drawn by us wait for their shaders.
                foreach (var camera in Camera.allCameras.Where(c => c.targetTexture == null))
                {
                    Render(camera, 64, 64);
                }

                repaint.Invoke(view, null);
            }

            var source = field.GetValue(view) as RenderTexture;
            return source == null || !source.IsCreated() ? null : source;
        }

        /// <summary>
        /// The picture of the Game View, with the overlay UI.
        /// </summary>
        /// <returns>Null when there is no Game View or this version of Unity does not give its picture.</returns>
        public static byte[]? RenderGameView(int maxSize, out Vector2Int size)
        {
            size = default;
            var source = GameViewTexture();
            if (source == null)
            {
                return null;
            }

            size = Fit(source.width, source.height, maxSize);
            LogTexture(source);
            var picture = CopyUpright(source, size.x, size.y);
            try
            {
                return picture.EncodeToPNG();
            }
            finally
            {
                Object.DestroyImmediate(picture);
            }
        }

        /// <summary>
        /// The texture of the Game View as pixels of the given size, the way the player sees them. The caller destroys the result.
        /// </summary>
        public static Texture2D CopyUpright(RenderTexture source, int width, int height)
        {
            // Both ends of the copy must treat the numbers the same way. A texture that stores what is shown (sRGB)
            // is copied into one that does, and one that stores plain values into one that does not: the bytes stay as they are.
            var texture = RenderTexture.GetTemporary(
                width, height, 0, RenderTextureFormat.ARGB32, source.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
            var oldActive = RenderTexture.active;
            try
            {
                // Unity keeps this texture as the graphics API draws it: with some of them the first row is the top one.
                var flip = SystemInfo.graphicsUVStartsAtTop;
                Graphics.Blit(source, texture, new Vector2(1, flip ? -1 : 1), new Vector2(0, flip ? 1 : 0));
                return ReadPixels(texture);
            }
            finally
            {
                // Blit leaves its target active, and Unity warns about the release of such a texture.
                RenderTexture.active = oldActive;
                RenderTexture.ReleaseTemporary(texture);
            }
        }

        /// <summary>The picture as pixels of another size. The caller destroys the result.</summary>
        public static Texture2D Resize(Texture2D source, int width, int height)
        {
            var texture = RenderTexture.GetTemporary(
                width, height, 0, RenderTextureFormat.ARGB32, source.isDataSRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
            var oldActive = RenderTexture.active;
            try
            {
                Graphics.Blit(source, texture);
                return ReadPixels(texture);
            }
            finally
            {
                RenderTexture.active = oldActive;
                RenderTexture.ReleaseTemporary(texture);
            }
        }

        /// <summary>Tells the log what the Game View gives, once for every change: the colors depend on it.</summary>
        public static void LogTexture(RenderTexture texture)
        {
            var text = Describe(texture);
            if (text != _loggedTexture)
            {
                _loggedTexture = text;
                ToolLog.Trace("The texture of the Game window: " + text + ".");
            }
        }

        /// <summary>What the render texture of the Game View is, for the log: size, format and the way it stores colors.</summary>
        public static string Describe(RenderTexture texture)
        {
            return $"{texture.width}x{texture.height} {texture.graphicsFormat} sRGB={texture.sRGB}, color space {QualitySettings.activeColorSpace}";
        }

        private static EditorWindow? FindGameView(out FieldInfo? field, out MethodInfo? repaint, out Type? type)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            type = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            field = type?.GetField("m_RenderTexture", any);
            repaint = typeof(EditorWindow).GetMethod("RepaintImmediately", any, null, Type.EmptyTypes, null);
            return type == null ? null : Resources.FindObjectsOfTypeAll(type).OfType<EditorWindow>().FirstOrDefault();
        }

        /// <summary>The size with the same proportions whose longer side is not over the limit.</summary>
        public static Vector2Int Fit(int width, int height, int maxSize)
        {
            var scale = Mathf.Min(1f, maxSize / (float)Mathf.Max(width, height));
            return new Vector2Int(Mathf.Max(1, Mathf.RoundToInt(width * scale)), Mathf.Max(1, Mathf.RoundToInt(height * scale)));
        }

        /// <summary>The size with these proportions whose longer side is the given one.</summary>
        public static Vector2Int Size(float aspect, int longSide)
        {
            // A collapsed window has strange proportions.
            aspect = Mathf.Clamp(aspect, 0.25f, 4);
            return aspect >= 1
                ? new Vector2Int(longSide, Mathf.RoundToInt(longSide / aspect))
                : new Vector2Int(Mathf.RoundToInt(longSide * aspect), longSide);
        }

        private static bool IsVisible(EditorWindow view)
        {
            // Only the tab in front belongs to the panel of its dock area.
            return view.rootVisualElement?.panel != null;
        }

        /// <summary>The pixels of a texture that was drawn to, without alpha. The caller destroys the result.</summary>
        public static Texture2D ReadPixels(RenderTexture source)
        {
            var oldActive = RenderTexture.active;
            // Without alpha: what the cameras leave there would make parts of the picture transparent.
            var picture = new Texture2D(source.width, source.height, TextureFormat.RGB24, false);
            try
            {
                RenderTexture.active = source;
                picture.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
                picture.Apply();
                return picture;
            }
            catch
            {
                Object.DestroyImmediate(picture);
                throw;
            }
            finally
            {
                RenderTexture.active = oldActive;
            }
        }
    }
}
