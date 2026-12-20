using System;
#if SYNTHOS_BURST
using Unity.Burst;
#endif
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace Synthos.TextureAnalysis
{
    /// <summary>
    /// Preprocessor for normal map compression.
    /// Handles channel layout differences between BC5, DXTnm, and uncompressed formats.
    ///
    /// Unity Normal Map Channel Layouts (as observed via GetPixels):
    /// - BC5: XY stored in RG channels
    /// - DXT5/BC7 (DXTnm): XY stored in AG channels (sampled as wy in shaders)
    ///   (BC7 can optionally use RGB layout when preserving source alpha)
    /// - RGBA/RGB: XYZ stored in RGB channels
    ///
    /// Reference: UnityCG.cginc UnpackNormalDXT5nm uses packednormal.wy (AG)
    ///
    /// IMPORTANT: EditorUtility.CompressTexture does NOT perform DXTnm conversion.
    /// It compresses the texture as-is, preserving channel layout.
    /// Therefore, we must manually pack data into the correct channels before compression:
    /// - For BC5 target: Write XY to RG channels
    /// - For DXT5 target: Write XY to AG channels (DXTnm format)
    /// - For BC7 target:
    ///   - Default: Write XY to AG channels (DXTnm format)
    ///   - When preserving alpha: Write XYZ to RGB and keep original A channel
    /// </summary>
    internal sealed class NormalMapPreprocessor
    {
        /// <summary>
        /// Source channel layout override for cases where format alone is ambiguous (e.g. BC7).
        /// </summary>
        /// <summary>
        /// Below this squared length an RGB vector is treated as degenerate (e.g. a mid-grey
        /// 128,128,128 pixel) and Z is rebuilt from XY instead of normalizing noise.
        /// </summary>
        private const float MinRenormalizeLengthSqr = 0.25f;

        /// <summary>
        /// Above this squared length an RGB vector is unit length up to 8-bit quantization and
        /// takes the regular path. Only vectors clearly shortened by resize averaging are
        /// renormalized.
        /// </summary>
        private const float MaxRenormalizeLengthSqr = 0.97f;

        internal enum SourceLayout
        {
            Auto,
            RG,
            AG,
            RGB,
        }

        /// <summary>
        /// Determines whether semantic alpha should be preserved in BC7 normal-map output.
        /// </summary>
        /// <remarks>
        /// AG-layout sources store normal X in alpha, so their alpha is not semantic.
        /// RGB-layout sources have explicit signed Z, and their alpha may contain meaningful
        /// data (e.g., cutout masks) that should be preserved when targeting BC7.
        /// RG-layout sources with significant alpha also warrant preservation.
        /// </remarks>
        public static bool ShouldPreserveSemanticAlpha(
            TextureFormat targetFormat,
            SourceLayout sourceLayout,
            bool hasSignificantAlpha
        )
        {
            bool sourceStoresExplicitSignedZ = sourceLayout == SourceLayout.RGB;
            return targetFormat == TextureFormat.BC7
                && sourceLayout != SourceLayout.AG
                && (sourceStoresExplicitSignedZ || hasSignificantAlpha);
        }

        /// <summary>
        /// Prepares a normal map texture for compression.
        /// Reads XY from appropriate channels based on source format,
        /// normalizes vectors, and writes to the appropriate channels based on target format.
        /// </summary>
        /// <param name="texture">The texture to preprocess (must be readable)</param>
        /// <param name="sourceFormat">The original texture format (determines input channel layout)</param>
        /// <param name="targetFormat">The target compression format (determines output channel layout)</param>
        /// <param name="preserveAlpha">
        /// When true and target is BC7, preserves source alpha by writing normals to RGB instead of AG.
        /// DXT5/DXT5Crunched targets cannot preserve alpha because A is required for X in DXTnm layout.
        /// </param>
        /// <param name="sourceLayout">
        /// Optional source channel layout override. Use Auto for format-based detection.
        /// </param>
        public void PrepareForCompression(
            Texture2D texture,
            TextureFormat sourceFormat,
            TextureFormat targetFormat,
            bool preserveAlpha = false,
            SourceLayout sourceLayout = SourceLayout.Auto
        )
        {
            if (texture == null || !texture.isReadable)
            {
                return;
            }

            var sourceChannelLayout =
                sourceLayout == SourceLayout.Auto
                    ? GetChannelLayout(sourceFormat)
                    : ToChannelLayout(sourceLayout);
            var targetLayout = GetChannelLayout(targetFormat, preserveAlpha);
            // Rewritten in place through a view of the texture's own memory; a non-RGBA32
            // texture gets a copy that is written back below.
            bool direct = PixelView.IsDirect(texture);
            using var view = PixelView.Of(texture);
            var pixels = view.Pixels;

            bool isRgbSource = sourceChannelLayout == NormalChannelLayout.RGB;

            if (!BurstKernels.Run(() =>
                new ConvertJob
                {
                    Pixels = pixels,
                    SourceLayout = (int)sourceChannelLayout,
                    TargetLayout = (int)targetLayout,
                    IsRgbSource = isRgbSource,
                }.Schedule(pixels.Length, 16384).Complete()))
            {
                for (int i = 0; i < pixels.Length; i++)
                {
                    var pixel = pixels[i];
                    ConvertPixel(ref pixel, sourceChannelLayout, targetLayout, isRgbSource);
                    pixels[i] = pixel;
                }
            }

            if (!direct)
                texture.SetPixels32(pixels.ToArray());
            texture.Apply();
        }

        /// <summary>
        /// One pixel of <see cref="PrepareForCompression"/>. Shared by the Burst job and the
        /// plain loop, so both give the same bytes.
        /// </summary>
        /// <remarks>
        /// Each step is worked out in double and stored as float, spelled out: Mono does float
        /// math that way on its own and Burst does not, and a value landing right on a byte
        /// boundary (a few pixels per million) would otherwise round differently between them.
        /// Spelled out, both give the bytes this conversion always gave.
        /// </remarks>
        private static void ConvertPixel(
            ref Color32 pixel,
            NormalChannelLayout sourceChannelLayout,
            NormalChannelLayout targetLayout,
            bool isRgbSource
        )
        {
            byte sourceAlpha = pixel.a;

            float x,
                y,
                originalZ;
            ReadNormalChannels(pixel, sourceChannelLayout, out x, out y, out originalZ);

            float xySqr = (float)((double)x * x + (double)y * y);
            float z;
            float xyzSqr = (float)(xySqr + (double)originalZ * originalZ);

            if (
                isRgbSource
                && xyzSqr > MinRenormalizeLengthSqr
                && xyzSqr < MaxRenormalizeLengthSqr
            )
            {
                // RGB sources store all three components. Resizing averages neighbouring
                // vectors, which shortens them; normalizing keeps the averaged direction,
                // whereas rebuilding Z from the shortened XY would flatten the surface.
                float invLength = (float)(1.0 / Sqrt(xyzSqr));
                x = (float)((double)x * invLength);
                y = (float)((double)y * invLength);
                z = (float)((double)originalZ * invLength);
            }
            else if (xySqr < 1f)
            {
                // Normal case: reconstruct Z from unit sphere constraint.
                // The resulting vector (x, y, z) is unit-length by construction,
                // so the second Sqrt for normalization is unnecessary.
                z = Sqrt((float)(1.0 - xySqr));
                if (isRgbSource && originalZ < 0f)
                    z = -z;
            }
            else
            {
                // Degenerate case: XY exceeds unit circle due to quantization.
                // Reset to flat normal (standard convention for degenerate normals).
                x = 0f;
                y = 0f;
                z = 1f;
            }

            WriteNormalChannels(ref pixel, targetLayout, x, y, z, sourceAlpha);
        }

        // Mathf.Sqrt: the square root in double, stored as float
        private static float Sqrt(float value) => (float)Math.Sqrt(value);

        private static float Unpack(byte channel) => (float)(channel / 255.0 * 2.0 - 1.0);

        private static byte Pack(float value) =>
            (byte)Mathf.Clamp((float)((value * 0.5 + 0.5) * 255.0), 0f, 255f);

        // Burst-compiled where the Burst package is installed (every VRChat project); a plain
        // job otherwise. Strict float mode: no reordering, so the bytes match the plain loop.
#if SYNTHOS_BURST
        [BurstCompile(CompileSynchronously = true, FloatMode = FloatMode.Strict, FloatPrecision = FloatPrecision.Standard)]
#endif
        private struct ConvertJob : IJobParallelFor
        {
            public NativeArray<Color32> Pixels;
            public int SourceLayout;
            public int TargetLayout;
            public bool IsRgbSource;

            public void Execute(int i)
            {
                var pixel = Pixels[i];
                ConvertPixel(ref pixel, (NormalChannelLayout)SourceLayout, (NormalChannelLayout)TargetLayout, IsRgbSource);
                Pixels[i] = pixel;
            }
        }

        private enum NormalChannelLayout
        {
            /// <summary>XY in RG channels (BC5)</summary>
            RG,

            /// <summary>XY in AG channels (DXT5/BC7 DXTnm format)</summary>
            AG,

            /// <summary>XYZ in RGB channels (uncompressed)</summary>
            RGB,
        }

        /// <summary>
        /// Determines the channel layout based on texture format.
        /// </summary>
        private static NormalChannelLayout GetChannelLayout(
            TextureFormat format,
            bool preserveAlpha = false
        )
        {
            switch (format)
            {
                case TextureFormat.BC5:
                    return NormalChannelLayout.RG;

                case TextureFormat.DXT5:
                case TextureFormat.DXT5Crunched:
                    return NormalChannelLayout.AG;

                case TextureFormat.BC7:
                    return preserveAlpha ? NormalChannelLayout.RGB : NormalChannelLayout.AG;

                default:
                    return NormalChannelLayout.RGB;
            }
        }

        private static NormalChannelLayout ToChannelLayout(SourceLayout sourceLayout)
        {
            switch (sourceLayout)
            {
                case SourceLayout.RG:
                    return NormalChannelLayout.RG;
                case SourceLayout.AG:
                    return NormalChannelLayout.AG;
                case SourceLayout.RGB:
                default:
                    return NormalChannelLayout.RGB;
            }
        }

        /// <summary>
        /// Reads normal XY(Z) from appropriate channels based on layout.
        /// </summary>
        private static void ReadNormalChannels(
            Color32 pixel,
            NormalChannelLayout layout,
            out float x,
            out float y,
            out float originalZ
        )
        {
            switch (layout)
            {
                case NormalChannelLayout.RG:
                    x = Unpack(pixel.r);
                    y = Unpack(pixel.g);
                    originalZ = 0f;
                    break;

                case NormalChannelLayout.AG:
                    x = Unpack(pixel.a);
                    y = Unpack(pixel.g);
                    originalZ = 0f;
                    break;

                case NormalChannelLayout.RGB:
                default:
                    x = Unpack(pixel.r);
                    y = Unpack(pixel.g);
                    originalZ = Unpack(pixel.b);
                    break;
            }
        }

        /// <summary>
        /// Writes normal XYZ to appropriate channels based on target layout.
        /// </summary>
        /// <remarks>
        /// Channel packing for each format:
        /// - RG (BC5): X in R, Y in G, Z in B (B is ignored during BC5 compression)
        /// - AG (DXTnm for DXT5/BC7): X in A, Y in G, R/B are constants for better compression precision on Y
        /// - RGB: X in R, Y in G, Z in B, A copied from source
        /// </remarks>
        private static void WriteNormalChannels(
            ref Color32 pixel,
            NormalChannelLayout layout,
            float x,
            float y,
            float z,
            byte sourceAlpha
        )
        {
            byte encodedX = Pack(x);
            byte encodedY = Pack(y);
            byte encodedZ = Pack(z);

            switch (layout)
            {
                case NormalChannelLayout.RG:
                    pixel.r = encodedX;
                    pixel.g = encodedY;
                    pixel.b = encodedZ;
                    pixel.a = 255;
                    break;

                case NormalChannelLayout.AG:
                    // DXTnm: X in A, Y in G.
                    // Keep R/B at constants so compression precision focuses on G.
                    pixel.r = 255;
                    pixel.g = encodedY;
                    pixel.b = 255;
                    pixel.a = encodedX;
                    break;

                case NormalChannelLayout.RGB:
                default:
                    pixel.r = encodedX;
                    pixel.g = encodedY;
                    pixel.b = encodedZ;
                    pixel.a = sourceAlpha;
                    break;
            }
        }
    }
}
