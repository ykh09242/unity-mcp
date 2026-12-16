using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    public static class TextureOps
    {
        internal static string PendingImporterEdits(AssetImporter importer)
        {
            if (importer == null || !EditorUtility.IsDirty(importer))
                return null;
            string importerKind = importer is AudioImporter ? "Audio" : "Texture";
            return $"{importerKind} importer has pending unsaved edits. Save or discard them before reimporting '{importer.assetPath}'.";
        }

        internal static string OutputExtension(string assetPath)
        {
            string extension = Path.GetExtension(assetPath)?.ToLowerInvariant();
            if (extension != ".png" && extension != ".jpg" && extension != ".jpeg")
                throw new ArgumentException("Texture output must use .png, .jpg or .jpeg.");
            return extension;
        }

        public static byte[] EncodeTexture(Texture2D texture, string assetPath, bool pixelEdit = false)
        {
            if (texture == null)
                return null;
            return OutputExtension(assetPath) == ".png" ? texture.EncodeToPNG()
                : pixelEdit ? texture.EncodeToJPG(100)
                : texture.EncodeToJPG();
        }

        public static void FillTexture(Texture2D texture, Color32 color)
        {
            if (texture == null)
                return;

            if (texture.format == TextureFormat.RGBA32)
            {
                var data = texture.GetPixelData<Color32>(0);
                for (int i = 0; i < data.Length; i++)
                    data[i] = color;
                return;
            }
            Color32[] pixels = new Color32[texture.width * texture.height];
            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = color;
            }
            texture.SetPixels32(pixels);
        }

        public static Color32 ParseColor32(JArray colorArray)
        {
            if (colorArray == null || colorArray.Count < 3)
                return new Color32(255, 255, 255, 255);

            byte r = (byte)Mathf.Clamp(colorArray[0].ReadScalar<int>(), 0, 255);
            byte g = (byte)Mathf.Clamp(colorArray[1].ReadScalar<int>(), 0, 255);
            byte b = (byte)Mathf.Clamp(colorArray[2].ReadScalar<int>(), 0, 255);
            byte a = colorArray.Count > 3 ? (byte)Mathf.Clamp(colorArray[3].ReadScalar<int>(), 0, 255) : (byte)255;

            return new Color32(r, g, b, a);
        }

        internal static Color32 ParseRequiredColor32(JArray colorArray)
        {
            if (colorArray == null || colorArray.Count < 3)
                throw new ArgumentException("Pixel colors must contain at least RGB components.");
            for (int i = 0; i < Math.Min(colorArray.Count, 4); i++)
            {
                var type = colorArray[i].Type;
                if (type != JTokenType.Integer && type != JTokenType.Float && type != JTokenType.String)
                    throw new ArgumentException("Pixel color components must be numeric.");
            }
            return ParseColor32(colorArray);
        }

        public static List<Color32> ParsePalette(JArray paletteArray)
        {
            if (paletteArray == null)
                return null;

            List<Color32> palette = new List<Color32>();
            foreach (var item in paletteArray)
            {
                if (item is JArray colorArray)
                {
                    palette.Add(ParseColor32(colorArray));
                }
            }
            return palette.Count > 0 ? palette : null;
        }

        public static void ApplyPixelData(Texture2D texture, JToken pixelsToken, int width, int height)
        {
            ApplyPixelDataToRegion(texture, pixelsToken, 0, 0, width, height);
        }

        public static void ApplyPixelDataToRegion(Texture2D texture, JToken pixelsToken, int offsetX, int offsetY, int regionWidth, int regionHeight)
        {
            if (texture == null || pixelsToken == null)
                return;

            var pixels = PreparePixelData(pixelsToken, regionWidth, regionHeight);
            ApplyPreparedPixelDataToRegion(texture, pixels, offsetX, offsetY, regionWidth, regionHeight);
        }

        internal sealed class PreparedPixelData
        {
            private readonly Color32[] colors;
            private readonly byte[] bytes;

            internal PreparedPixelData(Color32[] value) => colors = value;

            internal PreparedPixelData(byte[] value) => bytes = value;

            internal Color32 this[int index] =>
                colors != null ? colors[index] : new Color32(bytes[index * 4], bytes[index * 4 + 1], bytes[index * 4 + 2], bytes[index * 4 + 3]);
        }

        internal static PreparedPixelData PreparePixelData(JToken pixelsToken, int regionWidth, int regionHeight)
        {
            if (regionWidth <= 0 || regionHeight <= 0)
                throw new ArgumentException("Pixel region width and height must be positive.");
            long expectedCount = (long)regionWidth * regionHeight;
            var pixelArray = pixelsToken as JArray;

            // Parse once, before a native texture is allocated or decoded.
            if (pixelArray != null)
            {
                if (pixelArray.Count != expectedCount)
                    throw new ArgumentException($"Pixel array size mismatch: expected {expectedCount} entries, got {pixelArray.Count}.");
                var colors = new Color32[pixelArray.Count];
                for (int i = 0; i < colors.Length; i++)
                    colors[i] = ParseRequiredColor32(pixelArray[i] as JArray);
                return new PreparedPixelData(colors);
            }
            if (pixelsToken?.Type == JTokenType.String)
            {
                string pixelString = pixelsToken.ToString();
                string base64 = pixelString.StartsWith("base64:") ? pixelString.Substring(7) : pixelString;
                if (!pixelString.StartsWith("base64:"))
                {
                    McpLog.Warn("[TextureOps] Base64 pixel data missing 'base64:' prefix; attempting to decode.");
                }

                byte[] rawData = Convert.FromBase64String(base64);

                // Assume RGBA32 format: 4 bytes per pixel
                // Compare pixels after divisibility to avoid overflowing count * 4.
                if (rawData.Length % 4 != 0 || rawData.Length / 4 != expectedCount)
                    throw new ArgumentException($"Base64 data size mismatch: expected {expectedCount} RGBA32 pixels, got {rawData.Length} bytes.");
                return new PreparedPixelData(rawData);
            }
            throw new ArgumentException("Pixels must be an array of colors or a base64 RGBA32 string.");
        }

        internal static bool RegionHasPixelChanges(
            Texture2D texture,
            PreparedPixelData pixels,
            Color32 fillColor,
            int offsetX,
            int offsetY,
            int regionWidth,
            int regionHeight,
            bool compareAlpha
        )
        {
            int startX = Math.Max(0, offsetX);
            int startY = Math.Max(0, offsetY);
            int endX = (int)Math.Min((long)offsetX + regionWidth, texture.width);
            int endY = (int)Math.Min((long)offsetY + regionHeight, texture.height);
            for (int y = startY; y < endY; y++)
            for (int x = startX; x < endX; x++)
            {
                int index = (int)(((long)y - offsetY) * regionWidth + ((long)x - offsetX));
                Color32 current = texture.GetPixel(x, y);
                Color32 requested = pixels == null ? fillColor : pixels[index];
                if (current.r != requested.r || current.g != requested.g || current.b != requested.b || (compareAlpha && current.a != requested.a))
                    return true;
            }
            return false;
        }

        internal static void ApplyPreparedPixelDataToRegion(
            Texture2D texture,
            PreparedPixelData pixels,
            int offsetX,
            int offsetY,
            int regionWidth,
            int regionHeight
        )
        {
            int startX = Math.Max(0, offsetX);
            int startY = Math.Max(0, offsetY);
            int endX = (int)Math.Min((long)offsetX + regionWidth, texture.width);
            int endY = (int)Math.Min((long)offsetY + regionHeight, texture.height);
            if (startX >= endX || startY >= endY)
                return;
            int clippedWidth = endX - startX;
            int clippedHeight = endY - startY;
            if (texture.format == TextureFormat.RGBA32)
            {
                var data = texture.GetPixelData<Color32>(0);
                for (int py = startY; py < endY; py++)
                for (int px = startX; px < endX; px++)
                {
                    int index = (int)(((long)py - offsetY) * regionWidth + ((long)px - offsetX));
                    data[py * texture.width + px] = pixels[index];
                }
                return;
            }
            var colors = new Color32[clippedWidth * clippedHeight];
            // Iterate only the intersection; source indices still address the requested region.
            for (int py = startY; py < endY; py++)
            {
                for (int px = startX; px < endX; px++)
                {
                    int index = (int)(((long)py - offsetY) * regionWidth + ((long)px - offsetX));
                    colors[(py - startY) * clippedWidth + px - startX] = pixels[index];
                }
            }
            texture.SetPixels32(startX, startY, clippedWidth, clippedHeight, colors);
        }
    }
}
