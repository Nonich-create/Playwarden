using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Sprites for the tests of tile maps: opaque squares of one unit.</summary>
    internal static class TileTestSprites
    {
        /// <summary>Pixels on a side, which is also the pixels per unit of the sprites.</summary>
        public const int Side = 16;

        /// <summary>A plain picture, not imported.</summary>
        public static void WritePicture(string path)
        {
            var texture = new Texture2D(Side, Side);
            texture.SetPixels32(Enumerable.Repeat(new Color32(90, 160, 60, 255), Side * Side).ToArray());
            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
        }

        /// <summary>An asset with a sprite for each name inside of it, as a sprite sheet has; its main object is the texture.</summary>
        public static string MakeSheet(string folder, string file, params string[] names)
        {
            var path = folder + "/" + file + ".asset";
            var texture = new Texture2D(Side * names.Length, Side) { name = file };
            AssetDatabase.CreateAsset(texture, path);
            for (var i = 0; i < names.Length; i++)
            {
                var sprite = Sprite.Create(texture, new Rect(Side * i, 0, Side, Side), new Vector2(0.5f, 0.5f), Side);
                sprite.name = names[i];
                AssetDatabase.AddObjectToAsset(sprite, texture);
            }

            AssetDatabase.SaveAssetIfDirty(texture);
            AssetDatabase.ImportAsset(path);
            return path;
        }

        /// <summary>The sprite folder/name.png, made once for each name.</summary>
        public static string Make(string folder, string name)
        {
            var path = folder + "/" + name + ".png";
            if (AssetDatabase.AssetPathExists(path))
            {
                return path;
            }

            WritePicture(path);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.spritePixelsPerUnit = Side;
            importer.SaveAndReimport();
            return path;
        }
    }
}
