using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace Synthos.TextureAnalysis
{
    /// <summary>
    /// Provides full-quality copies ("source textures") of texture assets so they can be
    /// compressed once, from the original image, instead of re-compressing Unity's
    /// already-compressed import.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A source texture is made by copying the image file into a temporary folder and importing
    /// the copy uncompressed with the creator's other import settings (normal-map conversion,
    /// alpha handling, color space). The pixels are saved as a lossless PNG in
    /// <c>Library/AvatarCompressorCache</c>, keyed by the asset's GUID, the image file's
    /// contents and those import settings, and the temporary import is deleted. Later builds
    /// load the PNG directly. The key leaves out the build platform (Unity's dependency hash
    /// changes with it), so switching between PC and mobile reuses the same copies.
    /// </para>
    /// <para>
    /// The original asset and its import settings are never modified. Textures without a
    /// source file (runtime-generated, lilToon bakes), HDR textures and non-2D textures are
    /// not supported; callers fall back to the imported texture.
    /// </para>
    /// </remarks>
    internal sealed class TextureSourceCache
    {
        /// <summary>Largest source texture dimension. Larger images are downscaled on import.</summary>
        internal const int MaxSourceSize = 4096;

        // Bump when the cached PNG contents change meaning, to invalidate old entries.
        private const string CacheVersion = "2";

        /// <summary>Where source files are imported while a build runs, unless the caller picks one.</summary>
        internal const string DefaultImportFolder = "Assets/_TextureAnalysisTemp";

        private readonly string _importFolder;

        private static readonly string[] s_hdrExtensions = { ".exr", ".hdr" };

        private readonly Dictionary<Texture2D, string> _cachePaths =
            new Dictionary<Texture2D, string>();

        /// <param name="importFolder">
        /// Temporary project folder for importing source files; deleted again after use.
        /// </param>
        public TextureSourceCache(string importFolder = DefaultImportFolder)
        {
            _importFolder = importFolder;
        }

        internal static string CacheFolder =>
            Path.GetFullPath(
                Path.Combine(Application.dataPath, "..", "Library", "AvatarCompressorCache")
            );

        /// <summary>
        /// Returns true if a source texture can be made for the texture.
        /// Cheap: does not import anything.
        /// </summary>
        public static bool CanUseSource(Texture2D texture)
        {
            return TryGetImporter(texture, out _, out _);
        }

        /// <summary>
        /// Returns the dimensions the source texture has (or will have): the image file's size,
        /// scaled to fit within <see cref="MaxSourceSize"/>. Returns false if unsupported.
        /// </summary>
        public static bool TryGetSourceSize(Texture2D texture, out Vector2Int size)
        {
            size = default;
            if (!TryGetImporter(texture, out _, out var importer))
                return false;

            importer.GetSourceTextureWidthAndHeight(out int width, out int height);
            if (width <= 0 || height <= 0)
                return false;

            if (importer.npotScale != TextureImporterNPOTScale.None)
            {
                width = Mathf.ClosestPowerOfTwo(width);
                height = Mathf.ClosestPowerOfTwo(height);
            }

            size = FitWithin(new Vector2Int(width, height), MaxSourceSize);
            return true;
        }

        /// <summary>
        /// The size a texture will be scaled from, decided without importing anything: the
        /// imported size, or — when not respecting the import Max Size and source files are
        /// used — the source file's size fit to <paramref name="maxResolution"/>.
        /// </summary>
        public static Vector2Int GetPlannedBaseSize(
            Texture2D texture,
            bool respectImportMaxSize,
            bool useSourceFiles,
            int maxResolution
        )
        {
            if (
                !respectImportMaxSize
                && useSourceFiles
                && TryGetSourceSize(texture, out var sourceSize)
            )
            {
                return FitWithin(sourceSize, maxResolution);
            }

            return new Vector2Int(texture.width, texture.height);
        }

        /// <summary>
        /// Scales a size down (never up) so its longest edge fits within <paramref name="max"/>,
        /// keeping the aspect ratio.
        /// </summary>
        public static Vector2Int FitWithin(Vector2Int size, int max)
        {
            int longest = Mathf.Max(size.x, size.y);
            if (longest <= max || longest <= 0)
                return size;

            float scale = (float)max / longest;
            return new Vector2Int(
                Mathf.Max(1, Mathf.RoundToInt(size.x * scale)),
                Mathf.Max(1, Mathf.RoundToInt(size.y * scale))
            );
        }

        /// <summary>
        /// Deletes every cached source texture. They are recreated on the next build.
        /// </summary>
        public static void ClearCache()
        {
            if (Directory.Exists(CacheFolder))
                Directory.Delete(CacheFolder, true);
        }

        /// <summary>The cached source copy prepared for a texture, if there is one.</summary>
        internal bool TryGetCachePath(Texture2D texture, out string cachePath)
        {
            cachePath = null;
            return texture != null && _cachePaths.TryGetValue(texture, out cachePath) && File.Exists(cachePath);
        }

        /// <summary>
        /// Returns the size of the cached source texture, read from the PNG header without
        /// decoding it. Returns false if no source is cached for the texture.
        /// </summary>
        public bool TryGetCachedSize(Texture2D texture, out Vector2Int size)
        {
            size = default;
            if (texture == null || !_cachePaths.TryGetValue(texture, out string cachePath))
                return false;

            try
            {
                var header = new byte[24];
                using (var stream = File.OpenRead(cachePath))
                {
                    if (stream.Read(header, 0, header.Length) != header.Length)
                        return false;
                }

                // PNG: 8-byte signature, IHDR length + type, then big-endian width and height.
                int width =
                    (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
                int height =
                    (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
                if (width <= 0 || height <= 0)
                    return false;

                size = new Vector2Int(width, height);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <summary>
        /// Makes sure a cached source exists for every supported texture, importing the
        /// missing ones in a single batch. Textures that fail are left out and fall back to
        /// their imported version.
        /// </summary>
        public void Prepare(IEnumerable<Texture2D> textures)
        {
            var missing =
                new List<(
                    Texture2D Texture,
                    string SourcePath,
                    TextureImporter Importer,
                    string CachePath
                )>();

            foreach (var texture in textures.Distinct())
            {
                if (texture == null || _cachePaths.ContainsKey(texture))
                    continue;
                if (!TryGetImporter(texture, out string path, out var importer))
                    continue;

                string cachePath = GetCachePath(path, importer);
                if (File.Exists(cachePath))
                    _cachePaths[texture] = cachePath;
                else
                    missing.Add((texture, path, importer, cachePath));
            }

            if (missing.Count > 0)
                Generate(missing);
        }


        // One buffer for every cache file read, grown to the next power of two. A new
        // exact-size array per file (up to ~30 MB for a 4K normal map) fragmented Mono's
        // non-moving heap, so it grew whenever an outfit brought new file sizes. LoadImage
        // stops at the end of the PNG, so the stale bytes after it are ignored.
        private static byte[] _readBuffer;

        private static byte[] ReadIntoSharedBuffer(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            long length = stream.Length;
            if (_readBuffer == null || _readBuffer.Length < length)
            {
                int size = 1 << 20;
                while (size < length) size <<= 1;
                _readBuffer = null;
                _readBuffer = new byte[size];
            }
            int read = 0;
            while (read < length)
            {
                int n = stream.Read(_readBuffer, read, (int)length - read);
                if (n <= 0) throw new EndOfStreamException(path);
                read += n;
            }
            return _readBuffer;
        }

        /// <summary>
        /// Loads the source texture for an imported texture, or returns null if none is cached.
        /// The result is a readable RGBA32 texture with the imported texture's color space,
        /// mipmap setting and sampler settings. The caller must destroy it.
        /// </summary>
        public Texture2D Load(Texture2D imported)
        {
            if (imported == null || !_cachePaths.TryGetValue(imported, out string cachePath))
                return null;

            bool linear = !imported.isDataSRGB;
            var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, linear);
            try
            {
                if (!File.Exists(cachePath) || !decoded.LoadImage(ReadIntoSharedBuffer(cachePath)))
                    return null;

                var source = new Texture2D(
                    decoded.width,
                    decoded.height,
                    TextureFormat.RGBA32,
                    imported.mipmapCount > 1,
                    linear
                );
                // Copy level 0 natively. LoadImage decodes PNGs to ARGB32, and the
                // GetPixels32 array this used to go through (64 MB at 4096x4096, every
                // texture, every build) was what grew the editor's heap across builds.
                if (decoded.format == TextureFormat.RGBA32)
                {
                    source.GetPixelData<Color32>(0).CopyFrom(decoded.GetPixelData<Color32>(0));
                }
                else if (decoded.format == TextureFormat.ARGB32)
                {
                    var argb = decoded.GetPixelData<byte>(0);
                    var rgba = source.GetPixelData<Color32>(0);
                    for (int i = 0, j = 0; i < rgba.Length; i++, j += 4)
                        rgba[i] = new Color32(argb[j + 1], argb[j + 2], argb[j + 3], argb[j]);
                }
                else
                {
                    source.SetPixels32(decoded.GetPixels32());
                }
                source.Apply(imported.mipmapCount > 1);
                TextureReadback.CopyTextureSettings(imported, source);
                source.name = imported.name;
                return source;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"[Avatar Compressor] Could not load source for '{imported.name}': {ex.Message}. "
                        + "Using the imported texture instead."
                );
                return null;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(decoded);
            }
        }

        /// <summary>
        /// Returns true if the source of a normal map is stored as plain RGB (XYZ).
        /// False means it was imported as a Unity normal map and its channel layout must be
        /// detected from the pixels.
        /// </summary>
        public static bool IsRawNormalSource(Texture2D texture)
        {
            return TryGetImporter(texture, out _, out var importer)
                && UsesRawNormalImport(importer);
        }

        private static bool UsesRawNormalImport(TextureImporter importer)
        {
            // Plain normal maps are imported as linear default textures so their channels are
            // exactly the file's XYZ. Height-map conversion and green flipping need Unity's
            // normal-map import, so those keep it.
            return importer.textureType == TextureImporterType.NormalMap
                && !importer.convertToNormalmap
                && !importer.flipGreenChannel;
        }

        // The copies are imported together so Unity can import them in parallel, in its import
        // worker processes when the project allows it. Workers don't share this editor's
        // memory, so each copy carries everything its import needs: the original's .meta (its
        // import settings, under a new GUID) and a marker in its file name that
        // SourceImportPostprocessor recognises.
        internal const string CopyMarker = ".synsrc";
        internal const string RawNormalCopyMarker = ".synsrc-raw";

        // Below this many copies, starting import workers costs more than it saves.
        private const int MinParallelImports = 3;

        // Pixels waiting to be written as PNG at once (4096x4096 RGBA is 64 MB)
        private const long MaxPendingWriteBytes = 512L * 1024 * 1024;

        private void Generate(
            List<(
                Texture2D Texture,
                string SourcePath,
                TextureImporter Importer,
                string CachePath
            )> jobs
        )
        {
            Directory.CreateDirectory(CacheFolder);
            EnsureFolder(_importFolder);

            var importPaths = new List<(int Job, string Path)>();
            try
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    var job = jobs[i];
                    string guid = AssetDatabase.AssetPathToGUID(job.SourcePath);
                    string marker = UsesRawNormalImport(job.Importer) ? RawNormalCopyMarker : CopyMarker;
                    string importPath =
                        $"{_importFolder}/{guid}{marker}{Path.GetExtension(job.SourcePath)}";

                    try
                    {
                        File.Copy(ToFullPath(job.SourcePath), ToFullPath(importPath), true);
                        CopyMeta(job.SourcePath, importPath);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning(
                            $"[Avatar Compressor] Could not copy source of '{job.Texture.name}': {ex.Message}"
                        );
                        continue;
                    }
                    importPaths.Add((i, importPath));
                }

                ImportCopies(importPaths.Select(p => p.Path).ToList());
                WriteCaches(jobs, importPaths);
            }
            finally
            {
                AssetDatabase.DeleteAsset(_importFolder);
            }
        }

        // The original's .meta under a new GUID: the copy imports with the original's settings.
        private static void CopyMeta(string sourcePath, string importPath)
        {
            string meta = File.ReadAllText(ToFullPath(sourcePath) + ".meta");
            var guidLine = new Regex(@"^guid: [0-9a-fA-F]{32}", RegexOptions.Multiline);
            if (!guidLine.IsMatch(meta))
                throw new InvalidDataException("no GUID in its .meta file");
            meta = guidLine.Replace(meta, "guid: " + GUID.Generate(), 1);
            // No platform overrides (a new importer has none) and no asset bundle
            meta = Regex.Replace(meta, @"^(\s*)overridden: 1\s*$", "$1overridden: 0", RegexOptions.Multiline);
            meta = Regex.Replace(meta, @"^(\s*assetBundle(?:Name|Variant):).*$", "$1", RegexOptions.Multiline);
            File.WriteAllText(ToFullPath(importPath) + ".meta", meta);
        }

        private static void ImportCopies(List<string> paths)
        {
            if (paths.Count == 0)
                return;

            if (paths.Count >= MinParallelImports)
            {
                // One refresh imports every new copy; out of process, textures import in parallel
                var mode = EditorSettings.refreshImportMode;
                try
                {
                    EditorSettings.refreshImportMode = AssetDatabase.RefreshImportMode.OutOfProcessPerQueue;
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Avatar Compressor] Parallel source import failed, importing one at a time: {ex.Message}");
                }
                finally
                {
                    EditorSettings.refreshImportMode = mode;
                }
            }

            // Anything the refresh didn't import (few copies, or a refresh held back by asset
            // editing elsewhere), or imported without the copy settings, is imported here, one
            // at a time
            foreach (string path in paths)
            {
                var copy = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                if (copy != null && copy.isReadable && copy.mipmapCount == 1)
                    continue;
                AssetDatabase.ImportAsset(
                    path,
                    ImportAssetOptions.ForceSynchronousImport | (copy != null ? ImportAssetOptions.ForceUpdate : 0)
                );
            }
        }

        // Reads each imported copy here (Unity objects are main-thread only) and writes the PNGs
        // on worker threads.
        private void WriteCaches(
            List<(Texture2D Texture, string SourcePath, TextureImporter Importer, string CachePath)> jobs,
            List<(int Job, string Path)> importPaths
        )
        {
            var pending = new List<(int Job, long Bytes, Task<string> Write)>();
            long pendingBytes = 0;

            void Finish((int Job, long Bytes, Task<string> Write) entry)
            {
                var job = jobs[entry.Job];
                string error;
                try
                {
                    error = entry.Write.Result;
                }
                catch (AggregateException ex)
                {
                    error = ex.InnerException?.Message ?? ex.Message;
                }
                if (error == null)
                {
                    DeleteOldVersions(job.CachePath);
                    _cachePaths[job.Texture] = job.CachePath;
                }
                else
                {
                    Debug.LogWarning(
                        $"[Avatar Compressor] Could not cache source of '{job.Texture.name}': {error}"
                    );
                }
            }

            foreach (var (jobIndex, importPath) in importPaths)
            {
                var job = jobs[jobIndex];
                if (!TryReadCopy(importPath, job.Texture.name, out byte[] rgba, out int width, out int height))
                    continue;

                while (pending.Count > 0 && pendingBytes + rgba.Length > MaxPendingWriteBytes)
                {
                    Finish(pending[0]);
                    pendingBytes -= pending[0].Bytes;
                    pending.RemoveAt(0);
                }

                string cachePath = job.CachePath;
                var write = Task.Run(() => WritePng(rgba, width, height, cachePath));
                pending.Add((jobIndex, rgba.Length, write));
                pendingBytes += rgba.Length;
            }

            foreach (var entry in pending)
                Finish(entry);
        }

        private static bool TryReadCopy(string importPath, string textureName, out byte[] rgba, out int width, out int height)
        {
            rgba = null;
            width = height = 0;
            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(importPath);
            if (imported == null || !imported.isReadable)
            {
                Debug.LogWarning(
                    $"[Avatar Compressor] Could not import source of '{textureName}'. "
                        + "Using the imported texture instead."
                );
                return false;
            }

            width = imported.width;
            height = imported.height;
            try
            {
                // Re-pack into RGBA32: the uncompressed import may be RGB24, R8 or Alpha8.
                if (imported.format == TextureFormat.RGBA32)
                {
                    rgba = imported.GetPixelData<byte>(0).ToArray();
                }
                else
                {
                    var pixels = imported.GetPixels32();
                    rgba = new byte[pixels.Length * 4];
                    for (int i = 0, j = 0; i < pixels.Length; i++, j += 4)
                    {
                        rgba[j] = pixels[i].r;
                        rgba[j + 1] = pixels[i].g;
                        rgba[j + 2] = pixels[i].b;
                        rgba[j + 3] = pixels[i].a;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"[Avatar Compressor] Could not cache source of '{textureName}': {ex.Message}"
                );
                return false;
            }
            finally
            {
                // The copies are deleted with their folder; free their pixels now
                Resources.UnloadAsset(imported);
            }
        }

        // Worker thread: encodes and writes one cached source. Returns an error, or null.
        private static string WritePng(byte[] rgba, int width, int height, string cachePath)
        {
            string temp = cachePath + ".tmp";
            try
            {
                byte[] png = ImageConversion.EncodeArrayToPNG(
                    rgba,
                    GraphicsFormat.R8G8B8A8_UNorm,
                    (uint)width,
                    (uint)height
                );
                File.WriteAllBytes(temp, png);
                if (File.Exists(cachePath))
                    File.Delete(cachePath);
                File.Move(temp, cachePath);
                return null;
            }
            catch (Exception ex)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception) { }
                return ex.Message;
            }
        }

        private static bool TryGetImporter(
            Texture2D texture,
            out string path,
            out TextureImporter importer
        )
        {
            path = null;
            importer = null;

            // Only the texture asset itself: build-time replacements (e.g. lilToon bakes) have
            // different pixels than the file their registry entry points at.
            if (
                texture == null
                || !EditorUtility.IsPersistent(texture)
                || !AssetDatabase.IsMainAsset(texture)
            )
                return false;

            path = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(path))
                return false;
            if (s_hdrExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                return false;

            importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null || importer.textureShape != TextureImporterShape.Texture2D)
                return false;

            return File.Exists(ToFullPath(path));
        }

        // File name: {guid}_{key}_{variant}_v{CacheVersion}.png. The key covers everything that
        // changes the copy's pixels; the variant is "any", or the normal-map encoding for normal
        // maps Unity converts itself, whose pixel layout follows the platform.
        private static string GetCachePath(string assetPath, TextureImporter importer)
        {
            string guid = AssetDatabase.AssetPathToGUID(assetPath);
            string key = Hash(
                FileContentHash(ToFullPath(assetPath))
                    + "|" + SettingsKey(importer)
                    + "|" + UsesRawNormalImport(importer)
                    + "|" + MaxSourceSize
            );
            return Path.Combine(CacheFolder, $"{guid}_{key}_{Variant(importer)}_v{CacheVersion}.png");
        }

        private static string Variant(TextureImporter importer)
        {
            if (importer.textureType != TextureImporterType.NormalMap || UsesRawNormalImport(importer))
                return "any";
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            return "nm" + (int)PlayerSettings.GetNormalMapEncoding(NamedBuildTarget.FromBuildTargetGroup(group));
        }

        // The importer's general settings (not its per-platform ones, which the copy doesn't use)
        private static string SettingsKey(TextureImporter importer)
        {
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            var sb = new StringBuilder();
            foreach (var p in typeof(TextureImporterSettings)
                         .GetProperties(BindingFlags.Instance | BindingFlags.Public)
                         .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                         .OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (p.GetCustomAttribute<ObsoleteAttribute>() != null)
                    continue;
                object value;
                try
                {
                    value = p.GetValue(settings);
                }
                catch (Exception)
                {
                    continue;
                }
                if (value == null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum
                    || value is Vector2 || value is Vector4)
                    sb.Append(p.Name).Append('=').Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)).Append(';');
            }
            return sb.ToString();
        }

        // Hashing a big image once per editor session: later builds reuse it while the file's
        // size and write time are unchanged
        private static readonly Dictionary<string, (long Length, long Ticks, string Hash)> s_fileHashes =
            new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);

        private static string FileContentHash(string fullPath)
        {
            var info = new FileInfo(fullPath);
            long length = info.Length, ticks = info.LastWriteTimeUtc.Ticks;
            if (s_fileHashes.TryGetValue(fullPath, out var known) && known.Length == length && known.Ticks == ticks)
                return known.Hash;
            string hash;
            using (var md5 = MD5.Create())
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                hash = Hex(md5.ComputeHash(stream));
            s_fileHashes[fullPath] = (length, ticks, hash);
            return hash;
        }

        private static string Hash(string text)
        {
            using (var md5 = MD5.Create())
                return Hex(md5.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        private static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static void DeleteOldVersions(string currentPath)
        {
            string name = Path.GetFileName(currentPath);
            string guidPrefix = name.Substring(0, name.IndexOf('_') + 1);
            string variantSuffix = name.Substring(name.LastIndexOf('_', name.LastIndexOf('_') - 1));

            foreach (string file in Directory.GetFiles(CacheFolder, guidPrefix + "*.png"))
            {
                // Other variants (the same normal map on the other platform family) are kept
                string other = Path.GetFileName(file);
                bool olderFormat = !other.EndsWith($"_v{CacheVersion}.png", StringComparison.OrdinalIgnoreCase);
                bool sameVariant = other.EndsWith(variantSuffix, StringComparison.OrdinalIgnoreCase);
                if ((olderFormat || sameVariant) && !string.Equals(file, currentPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                        // Stale entry stays until the next successful write.
                    }
                }
            }
        }

        private static string ToFullPath(string assetPath)
        {
            return Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
                return;

            string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(parent))
                EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }

    /// <summary>
    /// Applies source-import settings to the temporary copies made by
    /// <see cref="TextureSourceCache"/>, before Unity imports them.
    /// </summary>
    internal sealed class SourceImportPostprocessor : AssetPostprocessor
    {
        // Stateless (only the file name decides) so it works in import worker processes too
        private void OnPreprocessTexture()
        {
            string name = Path.GetFileNameWithoutExtension(assetPath);
            bool rawNormal = name.EndsWith(TextureSourceCache.RawNormalCopyMarker, StringComparison.Ordinal);
            if (!rawNormal && !name.EndsWith(TextureSourceCache.CopyMarker, StringComparison.Ordinal))
                return;

            var importer = (TextureImporter)assetImporter;
            if (rawNormal)
            {
                importer.textureType = TextureImporterType.Default;
                importer.sRGBTexture = false;
            }

            importer.isReadable = true;
            importer.mipmapEnabled = false;
            importer.streamingMipmaps = false;
            importer.maxTextureSize = TextureSourceCache.MaxSourceSize;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.crunchedCompression = false;

            // As a new importer would have it (platform overrides are dropped from the copied .meta)
            var defaults = importer.GetDefaultPlatformTextureSettings();
            defaults.resizeAlgorithm = TextureResizeAlgorithm.Mitchell;
            defaults.format = TextureImporterFormat.Automatic;
            importer.SetPlatformTextureSettings(defaults);
        }
    }
}
