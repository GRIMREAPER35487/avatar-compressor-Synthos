using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Synthos.TextureAnalysis;
using UnityEditor;
using UnityEngine;

namespace dev.limitex.avatar.compressor.editor.texture
{
    /// <summary>
    /// Keeps each texture's compressed result between builds, so a texture already compressed
    /// with the same inputs (the same pixels, size, settings, platform and compressor version)
    /// is loaded instead of resized, checked and compressed again. Most outfits share the
    /// body, face and many clothing textures, so later builds skip most of the work.
    /// </summary>
    /// <remarks>
    /// Entries live in <c>Library/AvatarCompressorCache/Results</c>; the least recently used
    /// are deleted once the folder passes <see cref="MaxBytes"/>. A cached result is exactly
    /// the bytes the compression made, so the build gets the same texture either way.
    /// </remarks>
    internal static class CompressedResultCache
    {
        // Bump when what a result depends on changes in a way the key can't see.
        private const int Version = 1;
        private const string Magic = "LACR";

        internal const long MaxBytes = 2L * 1024 * 1024 * 1024;

        /// <summary>Test seam and switch: false skips the cache (always compresses).</summary>
        internal static bool Enabled = true;

        internal static string Folder =>
            Path.GetFullPath(
                Path.Combine(Application.dataPath, "..", "Library", "AvatarCompressorCache", "Results")
            );

        internal sealed class Entry
        {
            /// <summary>The texture is kept as imported (nothing was made).</summary>
            public bool Keep;
            public bool FromSource;
            public int Width, Height, MipCount;
            public TextureFormat Format;
            public bool Linear;
            public byte[] Data;
        }

        private static string s_packageVersion;

        private static string PackageVersion
        {
            get
            {
                if (s_packageVersion == null)
                {
                    try
                    {
                        s_packageVersion =
                            UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(CompressedResultCache).Assembly)?.version
                            ?? "dev";
                    }
                    catch (Exception)
                    {
                        s_packageVersion = "dev";
                    }
                }
                return s_packageVersion;
            }
        }

        /// <summary>
        /// Identifies the pixels a texture is compressed from, or null when it can't be cached
        /// (a texture made during the build, e.g. a lilToon bake).
        /// </summary>
        internal static string ContentId(Texture2D texture, TextureSourceCache sourceCache)
        {
            if (texture == null || !EditorUtility.IsPersistent(texture) || !AssetDatabase.IsMainAsset(texture))
                return null;
            string path = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(path))
                return null;
            string imported =
                $"imp:{AssetDatabase.AssetPathToGUID(path)}:{AssetDatabase.GetAssetDependencyHash(path)}"
                + $":{texture.width}x{texture.height}:{texture.format}:{texture.mipmapCount}:{texture.isDataSRGB}";
            // From a source copy: its name covers the file's contents and import settings
            return sourceCache != null && sourceCache.TryGetCachePath(texture, out string source)
                ? imported + "|src:" + Path.GetFileName(source)
                : imported;
        }

        /// <summary>The key for one texture's result: every input, hashed.</summary>
        internal static string Key(params object[] parts)
        {
            var sb = new StringBuilder();
            sb.Append(Version).Append('\n').Append(PackageVersion).Append('\n').Append(Application.unityVersion);
            foreach (var part in parts)
            {
                sb.Append('\n');
                if (part is float f)
                    sb.Append(BitConverter.SingleToInt32Bits(f).ToString("x8"));
                else
                    sb.Append(Convert.ToString(part, System.Globalization.CultureInfo.InvariantCulture));
            }
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(32);
                foreach (byte b in hash)
                    hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        private static string PathFor(string key) => Path.Combine(Folder, key + ".bin");

        internal static bool TryRead(string key, out Entry entry)
        {
            entry = null;
            if (!Enabled || key == null)
                return false;
            string path = PathFor(key);
            if (!File.Exists(path))
                return false;
            try
            {
                using (var r = new BinaryReader(File.OpenRead(path)))
                {
                    if (new string(r.ReadChars(4)) != Magic || r.ReadInt32() != Version)
                        throw new InvalidDataException("old format");
                    var e = new Entry
                    {
                        Keep = r.ReadBoolean(),
                        FromSource = r.ReadBoolean(),
                        Width = r.ReadInt32(),
                        Height = r.ReadInt32(),
                        MipCount = r.ReadInt32(),
                        Format = (TextureFormat)r.ReadInt32(),
                        Linear = r.ReadBoolean(),
                    };
                    int length = r.ReadInt32();
                    e.Data = r.ReadBytes(length);
                    if (e.Data.Length != length)
                        throw new EndOfStreamException();
                    entry = e;
                }
                // Mark as used, for the size limit
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return true;
            }
            catch (Exception)
            {
                TryDelete(path);
                return false;
            }
        }

        internal static void WriteKeep(string key, bool fromSource) =>
            Write(key, new Entry { Keep = true, FromSource = fromSource, Data = Array.Empty<byte>() });

        internal static void WriteResult(string key, Texture2D compressed, bool fromSource)
        {
            if (!Enabled || key == null || compressed == null)
                return;
            Write(
                key,
                new Entry
                {
                    FromSource = fromSource,
                    Width = compressed.width,
                    Height = compressed.height,
                    MipCount = compressed.mipmapCount,
                    Format = compressed.format,
                    Linear = !compressed.isDataSRGB,
                    Data = compressed.GetRawTextureData(),
                }
            );
        }

        private static void Write(string key, Entry e)
        {
            if (!Enabled || key == null)
                return;
            string path = PathFor(key);
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Folder);
                using (var w = new BinaryWriter(File.Create(temp)))
                {
                    w.Write(Magic.ToCharArray());
                    w.Write(Version);
                    w.Write(e.Keep);
                    w.Write(e.FromSource);
                    w.Write(e.Width);
                    w.Write(e.Height);
                    w.Write(e.MipCount);
                    w.Write((int)e.Format);
                    w.Write(e.Linear);
                    w.Write(e.Data.Length);
                    w.Write(e.Data);
                }
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(temp, path);
                s_written = true;
            }
            catch (Exception ex)
            {
                TryDelete(temp);
                Debug.LogWarning($"[Avatar Compressor] Could not cache a compressed texture: {ex.Message}");
            }
        }

        /// <summary>
        /// Makes the cached texture, with the original texture's sampler settings (as the
        /// compression path copies them). Null if Unity can't make it here.
        /// </summary>
        internal static Texture2D ToTexture(Entry e, Texture2D original)
        {
            Texture2D texture = null;
            try
            {
                texture = new Texture2D(e.Width, e.Height, e.Format, e.MipCount, e.Linear);
                if (texture.format != e.Format || texture.mipmapCount != e.MipCount)
                    throw new InvalidOperationException("format not kept");
                texture.LoadRawTextureData(e.Data);
                texture.Apply(false, false);
                TextureReadback.CopyTextureSettings(original, texture);
                return texture;
            }
            catch (Exception)
            {
                if (texture != null)
                    UnityEngine.Object.DestroyImmediate(texture);
                return null;
            }
        }

        private static bool s_written;

        /// <summary>After a build that wrote entries: deletes the least recently used past the limit.</summary>
        internal static void TrimIfWritten()
        {
            if (!s_written)
                return;
            s_written = false;
            try
            {
                var files = new DirectoryInfo(Folder).GetFiles("*.bin").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
                long total = 0;
                foreach (var f in files)
                {
                    total += f.Length;
                    if (total > MaxBytes)
                        TryDelete(f.FullName);
                }
            }
            catch (Exception)
            {
                // Trimmed next time
            }
        }

        /// <summary>Deletes every cached result.</summary>
        internal static void Clear()
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, true);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception) { }
        }
    }
}
