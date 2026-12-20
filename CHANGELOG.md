# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- **Compressed textures are reused between builds** - Each texture's compressed result is kept in `Library/AvatarCompressorCache/Results` (up to 2 GB, the least recently used are deleted past that). A later build that would compress the same texture the same way (same file, import settings, compressor settings, output size and format, build target and Unity version) loads the result instead of resizing, checking and compressing it again. Updating the package keeps the cache; it starts over only when a release changes how textures are compressed. Most outfits of an avatar share their body, face and many clothing textures, so later builds skip most of the work: in a test of two outfits, the second build's compressor step went from 16.3 s to 7.6 s with 17 of 18 textures from the cache. The result is byte-for-byte the texture a fresh compression gives. Textures loaded from the cache are marked `[CACHED]` in the log. Delete the folder to clear it.
- **Timing per build** - With logging on, each build logs one `[Texture Compressor] Timing` line: the total and each step (source copies, analysis, resize, banding check, compression, saving…), largest first, with how many textures were compressed, kept or loaded from the cache.

### Changed

- **One file per build for compressed textures and materials** - Each was saved as a file of its own, written and imported on the spot (about 45 ms each, about 1.5 s per build for an avatar with 18 textures and 12 materials). They are now sub-assets of one file per build, written once by the build's final save. Animation clips and blend trees still get their own files.
- **Normal map conversion and the banding check's tile scan run as Burst jobs** - Both went over every pixel in plain C#. They now run on every CPU core, Burst-compiled (the Burst package comes with the VRChat SDK; without it they run as plain jobs): converting a 4096x4096 normal map went from about 1 s to under 20 ms, the tile scan from 280 ms to about 10 ms. The output is the same as before: the normal map conversion was checked on every RGB color for each layout.
- **Removing unused material properties is about 10x faster** - It read and rewrote each material's saved values one at a time through SerializedProperty, which took 130-370 ms per material on locked Poiyomi materials (about 2 s per build on a test avatar with 12). It now has Unity write the material as JSON, filters the values the shader doesn't declare out of the text, and reads it back: about 15 ms per material, with exactly the same result. If the JSON isn't laid out as expected it uses the old way.
- **Source copies are made in parallel** - The full-quality copies of the source files are imported in one batch, so Unity can import them in parallel where the project allows it, and written as PNG on worker threads. 18 copies took 6.7 s instead of 14.3 s, with byte-for-byte the same files.

### Fixed

- **Source copies were made again after every platform switch** - They were named after Unity's import hash, which differs per platform, and each platform deleted the others' copies, so switching between PC and mobile re-imported every source file (in one test 12 imports, 18.8 s of a 37.4 s compressor step). They are now named after the file's contents and import settings, and one copy serves every platform (normal maps Unity converts itself keep one per normal map encoding).

- **lilToon alpha-mask bake could make a mesh invisible** - The bake writes the alpha mask into the main texture and turns the mask off, after which lilToon multiplies the result by the main color's alpha. That only matches the original in Multiply mode or when the main color's alpha is 1: in Replace mode with a main color of (0,0,0,0), the mesh disappeared. Replace mode now sets the main color's alpha to 1 after baking (Replace never read it, so nothing changes), Add and Subtract are no longer baked when the main color's alpha isn't 1, and when the main color is animated only Multiply is baked. From upstream (Limitex/avatar-compressor#127).
- **DXT5/BC7 normal maps could come out flat** - A readable normal map imported as DXT5 or BC7 (or a copy of one a build tool swapped in) could be taken for an RGB normal map, because Unity's import copies G into B instead of padding B to 1 like the detector expected. The layout detection now recognizes that pattern too, also for normal maps with gentle surface detail. This also fixes the same detection in other tools that use the shared texture analysis package. From upstream (Limitex/avatar-compressor#128, #130).

## [1.4.2] - 2026-11-29

### Changed

- **Keep under the mobile size limit says it isn't compatible with Unity 6 yet** - The size calculation and its download calibration are only trained on Unity 2022.3 builds, so in Unity 6 (or any version other than 2022.3) the option was already skipped at build time, with only a console line saying so. The component now shows a warning under the option, and the option can't be turned on there (it can still be turned off). Textures are compressed with your settings as usual.

### Fixed

- **The editor's memory grew with every build** - During back-to-back builds (for example a batch upload of many outfits), Unity's memory grew by gigabytes, worse on Android and iOS, until the editor ran out of memory or crashed. Each build loads every texture's full-quality source file, and Unity decodes PNG files as ARGB32 while the copy step only handled RGBA32, so every texture went through a full-size managed pixel array (64 MB for a 4096x4096 texture), on every build. The arrays were freed, but the editor's script memory doesn't move or give back what it has once used, so it kept growing to fit the next ones. The pixels are now copied without that array. Other steps that made full-size managed copies (the alpha check, the banding check, normal map layout detection and conversion, same-size resizes and the normal map backup) now read the texture's own memory too, a same-size resize of a loaded source uses the source itself, and textures that are certain to be kept as imported (same size, and a format the check can't change) are skipped before anything is loaded. In a test of 10 Android builds in a row, the editor's script memory stopped growing after the first build, where it used to grow on every few builds. The compressed textures are byte-for-byte the same as before. The source files themselves (up to about 30 MB each) are also read into one reused buffer instead of a new array per file: on PC, where each outfit brought new file sizes, that alone grew the editor's script memory by about 770 MB over 24 builds of 12 outfits, and now by about 60 MB.
- **Keep under the mobile size limit predicted the download about 20% low** - On every mobile build the plan's download came out 1.2-1.8 MiB under the measured size (Android and iOS alike; a test avatar planned at 8.23 MiB measured 10.04 MiB and VRChat rejected it), while the uncompressed size was right. The texture data's download was predicted from how the textures compress as they are imported, also for textures the compressor writes in another format. That only holds when the output looks like the import: on that avatar ("Respect import format" off, "Avoid banding" on) most textures went from imported ASTC 6x6 to ASTC 4x4, which compresses to about 0.48 of its size where the 6x6 import compresses to about 0.27. Textures that keep their format are still predicted from their own bytes; for each texture that changes format, the plan now encodes a sample (16 tiles spread over the texture, at its output size, in its output format, at the build's quality) and measures how it compresses. This is done once per texture and size (27 textures took 0.7 s), and the per-texture log says how long. A sample reads a little high (it is a small part of the texture, so LZMA finds less to repeat), so the largest textures that keep their format are sampled too and compared with how their real bytes compress, and the samples are scaled by the difference.
- **The plan learns from each build, per avatar** - After the build, the size check measures the texture data's real download and compares it with the plan's. What's left of the difference after the calibration above (about 7% high on the test avatar, enough to cost a halving) is kept for that avatar (its VRChat ID, or its name before its first upload) in that project and build target, and its next plan scales the sampled textures by it. Avatars are off by different amounts (outfits of one avatar from 0.90 to 1.03), so one avatar's correction is never used for another: shared across a project, it was as likely to make the next outfit's plan worse as better. The correction is saved with a fingerprint of what it was learned on: the compressor settings and each texture's file and import settings. If the settings changed, or textures making up more than 20% of the texture memory are new, changed or gone, the plan ignores the correction (and says why in the log) and learns again from that build, so a big change never inherits an old correction. Otherwise each build's correction is taken in full, with no limit on how far it moves; only an impossible result from a failed measurement isn't kept. The plan's log says when a correction is used. An avatar's first build plans as before. `SizeLimitLearning.NeedsLearningBuild` tells an upload tool whether a build-only pass would teach the plan something. An upload tool that can build an avatar again sets `SizeLimitLearning.RetryReaderKey`: a build planned without the avatar's correction (first build, or changed) is then stopped right after it has been measured and learned from, before the upload, when the correction could change what is made smaller (textures were made smaller, or it came out over), and `RetryRequestedKey` asks the tool to build it again. The Synthos Batch Uploader (1.2.0) does this, so even an outfit's first or changed upload is planned exactly; uploads from the SDK panel are never stopped.
- **Keep under the mobile size limit made more textures smaller than needed** - The plan guessed what each halving saves in download with one average ratio for all textures, while they compress anywhere from about 0.1 to 0.7 of their size, so it could pick textures that save little download and then overshoot (an avatar aimed at 9.6 MiB landed at 8.2 MiB with 6 textures halved). It now uses each texture's own predicted download, picks by how much of what is over a halving removes, and after it fits, undoes halvings it didn't need, the most visible first, while the avatar still fits.
- **Safety net after the build** - If the check after the build still measures the avatar over the limit although the plan said it fits, it now makes more textures smaller right there, picked the same way as the plan, by dropping their largest mip level (they aren't compressed again), and measures again, up to three times. The textures it shrinks are listed with the others in the popup and the Batch Uploader summary.
- **Size plan log per texture** - The plan now logs each texture's imported and output format, size, memory and predicted download, and the plan and check lines show the textures' share of the download, so a wrong prediction shows where it comes from.

## [1.4.1] - 2026-11-07

### Fixed

- **Keep under the mobile size limit planned too small with the Synthos FX Optimizer** - The FX Optimizer saves its optimized controllers inside another asset, which the compressor couldn't copy ("Could not copy controller 'Base4_VRCFury FX'"), so the FX animations (material swaps and toggles) kept the original materials and their full-size textures were uploaded next to the compressed ones. The plan assumed they dropped out and came up about 1.5-2 MiB short (one Android upload planned ~8.7 MiB came out at 10.26 MiB). The FX Optimizer's TrashBin, which it rebuilds every build, is now edited in place like VRCFury's build folder, and controllers saved inside another asset can now be copied. If a controller still can't be updated, the size check says the plan was low and why.

## [1.4.0] - 2026-10-17

### Changed

- **Textures are compressed after Poiyomi locks materials on upload** - The compressor copies materials before compressing, and it ran before Poiyomi's lock on upload, so Poiyomi locked those copies instead of your materials (they stayed unlocked in the project), and textures the lock strips (features that are turned off, e.g. a Constellation mask with Constellation off) were analyzed and compressed for nothing. The settings are now read early (the SDK removes the component at -1024) and textures are compressed right after Poiyomi's lock (order 101). Your Poiyomi materials are locked on upload as they are without the compressor, and only textures the locked shaders use are compressed. Play mode and VRCFury test copies are unchanged (Poiyomi doesn't lock there).
- **Preview notes unlocked Poiyomi materials** - Their textures for turned-off features are listed although the upload drops them. **Lock Them Now** locks them with Poiyomi so the preview shows what the upload will contain.

### Added

- **Keep under the mobile size limit** (Upload Size, off by default) - For Android and iOS uploads, the compressor calculates the avatar's download and uncompressed size without building it (download within about 0.1% of the average upload, uncompressed within about 0.001%). If the avatar would go over VRChat's mobile limits (10 MiB download / 40 MiB uncompressed, aiming 1% / 0.1% under), it makes the textures that lose the least smaller, one halving at a time, using the preview's predicted texture sizes, until it fits, and then compresses once. Masks, AO and emission go before base colors, the head goes after the body, low-detail textures and textures that would still be sharp enough on the avatar go first, and each further halving of the same texture counts double, so the loss is spread out instead of lowering Max Resolution for every texture. Frozen textures and textures caught by the size filters are never shrunk, nor below Min Resolution. Avatars that already fit are compressed with your settings as usual. It never shrinks textures silently: the console lists every texture it made smaller, and after the build an upload from the SDK panel shows a popup with the list and the measured sizes (Continue upload / Cancel upload), also when the avatar is still over. When Batch Uploader runs the uploads, the list goes into its end-of-queue summary under "Adjusted to fit" instead, so the batch never stops on a popup. Adds 10-30 seconds to each upload (not in Play Mode); needs Unity 2022.3. When the build target is Android or iOS, the preview's "Estimate upload size" button shows the predicted upload sizes against the limits, and which textures this option would make smaller (it runs the avatar's build steps on a copy, so it takes about as long as they do).
- **Remove properties the shader doesn't use** (Material Cleanup, on by default) - Materials keep every property they ever had, so a material switched from Poiyomi or lilToon to a VRChat Mobile shader still uploads thousands of the old shader's float and color values: about 120 KB per material, nearly 2 MB on a 16-material avatar, all counting toward the uncompressed size limit. Unity drops unused texture slots on upload but not these. The build's material copies now keep only the properties their shader declares (plus `_Color`, `_Cutoff` and `_EmissionColor` for VRChat's shader fallback). The shader can't read the removed values, so the avatar looks the same, and your project's materials are not changed.
- **Frozen settings can follow a material slot** ("Apply to swaps in this slot" on each frozen texture) - Outfit swaps often replace a material with a copy that differs only in its textures, so the swapped-in textures were sized by the analysis instead of your frozen settings. With the option on, any texture that ends up in the same mesh, material slot and texture property during the build (a material swapped in by an outfit tool such as Batch Uploader, or by a toggle animation) gets the frozen texture's divisor, format or skip, unless it has frozen settings of its own. The mesh is matched by its asset, so moving or renaming objects doesn't matter; copies made during the build (e.g. VRCFury removing blendshapes) are matched by name. The slots are read from the avatar when the option is turned on (Find Slots reads them again; **Apply to Swaps for All** turns it on for every frozen texture at once), and the preview shows which textures follow which frozen texture. Existing frozen textures are unchanged until the option is turned on.

### Fixed

- **Preview with Target Platform set to the other platform** - Previewing for Mobile while the build target is Windows (or for PC on Android) used the textures' Windows (or Android) import: its formats, sizes and, with "Respect import format" on, its kept formats, so Original and After could be far off. The preview now reads each texture's import settings for the platform being compressed for (format override or Unity's automatic format, Max Size, mipmaps) and says so in a note; switch the build target in the VRChat SDK for exact numbers.
- **Preview picked different formats than the build** - With "Avoid compression artifacts" on, the build tests for banding on the full-quality source file, but the preview tested Unity's already-compressed import, whose blocks change what looks clean. The two could choose different ASTC/DXT formats for the same texture (on a test avatar the preview said 9.39 MB of textures where the upload had 11.41 MB, and the size limit plan predicted 35.2 MiB for a 37.3 MiB avatar). The preview now tests the source file like the build does. The size limit plan also keeps a 1% margin on the uncompressed size, as it already did for the download.
- **Preview reset while estimating the upload size** - "Estimate upload size" ran the avatar's build steps (VRCFury and others) while drawing the inspector, and a popup from one of them (such as VRCFury's parameter warnings) could make Unity rebuild the inspector, which threw the whole preview away. The preview is now kept per component across inspector rebuilds, the estimate runs after the inspector is drawn, the progress bar no longer covers the build steps' own windows and popups, and a failed build step gets its own message (a real upload would most likely stop at the same error).
- **Texture memory of block-compressed formats** - DXT/BC and ASTC sizes are now counted in whole blocks per mip level, as the GPU stores them, instead of bits per pixel; small mip levels and ASTC sizes that aren't a multiple of the block were slightly undercounted.

## [1.3.1] - 2026-10-13

### Changed

- **Keep detail where it is visible now covers low-detail textures** - It used to protect only textures scoring at or above the low-detail threshold, so a texture just under it lost all protection: a smooth 4096 body texture scoring 14% against a 15% threshold went to 1024 while also covering the face (2 px/cm where 95 are needed). Low-detail textures now keep visible detail in proportion to their score (all of it at the threshold, half at half of it), so only flat colors and similar textures shrink freely.

## [1.3.0] - 2026-10-13

### Changed

- **Texture analysis moved to a shared package** - Detail scoring, resizing, format choice and source file loading now live in **Synthos Texture Analysis** (`com.synthos.texture-analysis`), so Synthos Scene Optimizer can use the same code. VCC installs it automatically with the same version as this package. The move itself changes no results; the two fixes below do.

### Fixed

- **Normal maps scored almost no detail** - Imported normal maps are stored packed (X in alpha, Y in green, red always full), but the detail score decoded them as plain RGB: X was ignored and every normal leaned the same way, so normal maps scored near 0% and always got the largest divisor. They are now decoded the way Unity's shaders do (packed, BC5 and RGB layouts). Normal maps keep more of their size where they have real relief.
- **Detail under transparent pixels is no longer ignored when alpha is not transparency** - Pixels with alpha near 0 were left out of the detail score on every texture. Now that only happens for the main texture of a cutout or transparent material, where those pixels really are invisible. On other textures, alpha usually holds smoothness, a mask or other data while the color shows in full, so every pixel is scored. Such textures may now keep a larger size where detail used to be missed.

## [1.2.0] - 2026-10-11

### Added

- **Avoid banding and blocky edges** (on by default) - When the compressor picks DXT1/DXT5 (ASTC 6x6/8x8 on mobile), it first test-compresses the texture's clean, smooth areas. If that shows stair-stepping across gradients or blocky colors along clean edges over a meaningful part of the texture, it uses BC7 instead. On mobile it steps through finer ASTC block sizes (8x8 -> 6x6 -> 5x5 -> 4x4) and uses the first that stays clean. Noisy and detailed areas, which hide these artifacts, are not counted, and a small smooth patch does not upgrade a whole texture. Formats kept by "Respect import format" and frozen formats are never changed.

- **Limit by on-avatar size** (on by default) - Measures how large the surface each texture covers is on the avatar and shrinks textures that are sharper than anyone could see (a 2048 texture on an earring). The head is sized for a face view distance of 15 cm and the rest for a body view distance of 30 cm, both adjustable. Only ever makes textures smaller than the detail analysis would; frozen textures, matcaps, ramps, gradients, decals and animation-only textures are not limited. The preview shows pixels per cm.
- **Keep detail where it is visible** (on by default, under "Limit by on-avatar size") - A detailed texture whose surface is already less sharp than the view distance needs is not shrunk further by the detail analysis. Fixes body skin and clothing being halved because smooth surfaces score low on detail. Min Divisor still applies; low-detail textures (AO, flat colors) are still reduced.
- **Size filters check source size** (on by default, under "Respect import Max Size") - Turn off to have the size filters check the imported size again, so textures imported small from a large file are skipped and left exactly as imported.
- **Still optimize format of filtered textures** (off by default, below the size filters) - Textures caught by the size filters keep their imported size but still get their format chosen and the banding check, recompressed once from the source, even with "Respect import format" on.
- **Max Resolution warning** - When Max Resolution is what keeps a detailed texture below the sharpness its surface needs (and a larger image is available), the build log and the preview say so, with the size that would reach it and its memory cost.

### Changed

- With "Respect import Max Size" off, a texture only comes out larger than its imported size when it has real detail (complexity at or above the low threshold) and its on-avatar size shows the imported size is not sharp enough. Flat textures and textures on small surfaces stay at the creator's import size instead of doubling.
- The build log now shows each texture's on-avatar sharpness (px/cm and what it needs) and why a texture grew past or stayed at its imported size.

### Fixed

- The build log's "Complete" summary now uses the same size calculation as the preview (what the textures take once uploaded) instead of the editor's memory figure, which read about double. Textures kept as imported now count at their size instead of as zero, so the reduction is no longer overstated.
- The preview's size line compares sizes instead of the divisor: it no longer says "unchanged" when Max Resolution shrinks a texture at 1x, and shows textures resized from a larger source file as enlarged.
- With "Respect import Max Size" off, the size filters now check the source file's size, so a texture imported small from a large file is no longer skipped before the toggle applies.

## [1.1.0] - 2026-10-11 - Synthos Edition

### Changed

- **NDMF replaced by a VRChat SDK build hook** - Runs after VRCFury (VRCFury is now a required dependency) and before the SDK strips editor-only components. Works on uploads, Build & Test, VRCFury Play Mode and VRCFury's editor test copies. Avatars without VRCFury components are compressed when entering Play Mode as well.
- **Material and texture swap animations** are rewritten copy-on-write: VRCFury's build copies are edited in place, project clips, blend trees and controllers are copied first. Project assets are never modified.
- Generated textures, materials and animation copies are saved to `Assets/_AvatarCompressorTemp` (one folder per build) so they survive the SDK's prefab save, and are removed once no loaded avatar uses them.
- Localization uses Unity's `.po` importer directly instead of NDMF.

### Added

- **Compress from source files** - Textures are compressed once, from a full-quality copy of their image file (cached in `Library/AvatarCompressorCache`), instead of re-compressing Unity's already-compressed import. Works for every format Unity imports (PNG, PSD, TGA, ...), keeps the creator's normal-map, alpha and color-space settings, and never changes the original import settings. Can be turned off in Preferences.
- **Source Textures options** - "Respect import Max Size" and "Respect import format" toggles (both on by default). Turning them off lets the compressor size textures from the source file and choose the format itself, so results no longer depend on how the creator set up imports.
- Normal maps are also detected from their import settings, not only from shader property names.

### Fixed

- Textures that would keep the same size and format are left as imported instead of being decoded and recompressed (pure quality loss).
- Compressed textures are saved without Read/Write enabled, so uploads no longer keep a second CPU-side copy of every compressed texture in memory.
- Resized RGB normal maps are renormalized instead of having Z rebuilt from shortened X/Y, which flattened detail.
- Localization and GPU compute shaders were not found after the package rename to `com.synthos.avatar-compressor`.
- lilToon bakes are traced back to their source asset again, so they are compressed instead of skipped.

## [v0.9.0] - 2026-07-17

### Added

- **lilToon texture baking** - During the NDMF build, bakes lilToon's texture adjustments into the textures themselves so the adjusted texture ships instead of the adjustment inputs plus per-pixel shader work: main-color corrections (hue/saturation/value/gamma, gradation map, adjust mask) and active 2nd/3rd layers into the main texture, the alpha mask into the main texture's alpha channel, and outline tone correction into the outline texture
  - Uses lilToon's own baker shader (`Hidden/ltsother_baker`) through a standard `Graphics.Blit`, with no lilToon C# API calls; when lilToon is absent the feature passes through silently, and versions newer than the tested range disable baking with a warning instead of guessing
  - Animation-aware: a bake whose input property is driven by animation is skipped so the animation keeps working, and colors (`_Color`, `_OutlineColor`) are never baked so color-change animations stay intact
  - Layer baking is conservative about visual equivalence: layers are baked only while `_Color` is white and not animated (at runtime the tint applies before layer compositing) and while the main UV stays still, the 3rd layer is never baked under a live 2nd layer (compositing order), and layers with decal flipbooks, UV scroll-rotate, non-default UV modes, animated tiling/offset, or runtime features the baker shader cannot reproduce (dissolve, reduced lighting, distance fade, per-layer culling, AudioLink, non-default alpha modes) are excluded rather than mis-baked at an arbitrary build-time state
  - Honors the pipeline's own filters and pins: textures that are excluded, frozen or size/type-filtered are never used as bake targets (the uncompressed bake output would not be recompressed), and a bake never repaints or consumes a protected texture — one pinned by frozen settings or referenced by an animation curve; non-Texture2D inputs such as CustomRenderTextures are never consumed either
  - Consumed inputs (gradation map, layer textures, alpha mask) are cleared on the cloned material and drop out of the upload, independent of the unused-slot removal toggle; baked intermediates are destroyed after the build
  - The source texture's sampler settings (wrap/filter/anisotropy) and mip setting carry over to the baked replacement, and shared textures are baked once per distinct adjustment
  - Enabled by default, toggleable per avatar under the "lilToon Optimizations" foldout; runs only during the NDMF build and is not reflected in the inspector preview
- **Area Averaging resize** - Replaces the single-pass GPU bilinear blit with a separable 2-pass area averaging (box) filter that considers all source pixels overlapping each output pixel, eliminating aliasing and moiré artifacts on large downscale ratios (e.g. 4096→512). GPU compute shader implementation with CPU fallback, independently selectable via the Resize Backend preference
  - Averaging happens in linear color space keyed off each texture's own sRGB flag, and the output keeps the source's color space — so sRGB albedo, linear masks (metallic/roughness), and normal maps all round-trip correctly on both backends, readable or not
  - Targets larger than the source (per-axis Min Resolution clamp, multiple-of-4 rounding) are interpolated bilinearly per axis instead of degenerating to pixel replication
  - A per-texture GPU failure (e.g. VRAM pressure) falls back to the CPU area-average implementation rather than a lower-quality path, and the Inspector preview honors the Resize Backend preference
  - HDR sources (e.g. RGBAHalf/BC6H emission) are clamped to [0,1] per source texel before averaging so both backends filter identical values; texels above 1.0 next to dark texels average slightly darker than the old blit, which clamped once after filtering
  - The CPU backend streams the filter through a bounded ring buffer, keeping peak memory at a few tap-window rows instead of a full-image intermediate — 16K sources resize without gigabyte-scale allocations
- **Software rasterizer exclusion for GPU analysis** - The analysis backend's Auto selection now refuses known software rasterizers (llvmpipe, softpipe, SwiftShader) the same way the resize backend does, since they advertise compute support but produce unreliable results that the CPU fallback cannot detect
- **Unused texture slot detection** - During the NDMF build, clears texture slots whose lilToon feature toggle (e.g. `_UseEmission`, `_UseBumpMap`) is off on the cloned material, then drops any texture left unreferenced so it is excluded from the upload entirely — cutting download size and VRAM for hidden slots
  - Delegates the unused-slot decision to lilToon's own `lilMaterialUtils.RemoveUnusedTexture` via reflection, so the logic always matches lilToon's maintained behavior (covering every gated slot it knows) rather than a copy that can drift; the lilToon API also strips serialized properties not declared by the shader, on the build-time clone only
  - lilToon is treated as an optional external dependency: when it is not installed the feature passes through silently, and the project compiles either way (no hard reference); when lilToon is installed but older than 1.8.0 (no `RemoveUnusedTexture(Material, params string[])` overload), a warning explains that slot removal is skipped instead of failing silently. Behavior verified against lilToon source 1.8.0 through 2.3.2, and CI runs the integration tests against the real lilToon API
  - Animation-aware: any feature toggle driven by animation (e.g. a menu that turns emission on) is always treated as used, and a texture referenced by an animation curve keeps its slot so it is still compressed and the curve rewritten (it would ship with the avatar either way)
  - Guards against lilToon's `_AudioLinkMask` handling quirks: the mask is preserved while the AudioLink feature can be active and the UV mode can sample it — covering both an animated `_AudioLinkUVMode` (which lilToon treats as a reason to clear, inverted from its other slots) and static Spectrum Mask mode (4), which lilToon clears even though the shader samples the mask there
  - Frozen textures are an explicit user pin and are never removed by slot detection
  - Operates on the final post-build material state, so MA Material Setter swaps and merged animators are accounted for
  - Conservative by design: non-lilToon materials are left untouched; a texture is only dropped once every slot referencing it has been cleared
  - Acts at the material level: exclusion filters control compression only and do not keep an unused slot's texture in the upload
  - Not reflected in the inspector preview (it requires the NDMF build context); the preview shows a notice while the feature is enabled
  - Enabled by default, toggleable per avatar in the inspector

### Changed

- **The package no longer exposes a public C# API** - All runtime and editor types are now `internal` (the package's own editor and test assemblies keep access via `InternalsVisibleTo`), non-inherited classes are `sealed`, and members used only within their declaring class are `private`; components, presets, and the Inspector UI are unaffected (**Breaking**)

### Fixed

- **GPU analysis no longer breaks when other tools repaint the editor GUI during the build** - Coexisting build tools that synchronously repaint an editor window mid-build (e.g. VRCFury's progress window during play-mode builds) corrupted the editor graphics state so that compute shaders silently read all-zero pixels from RenderTextures, collapsing every sRGB texture's complexity to the sparse-texture penalty (10%) and over-compressing the whole avatar to minimum resolution
  - The GPU backend now binds sRGB textures directly to the compute shader instead of pre-blitting them into a linear RenderTexture; `*_SRGB` texture formats decode to linear in hardware even for `Load()`, and direct texture binds are unaffected by the corruption
  - Also removes the per-texture RenderTexture allocation, and sRGB pixel values are no longer quantized to 8-bit before analysis

## [v0.8.0] - 2026-05-01

### Added

- **Excluded Textures list** - Exclude specific textures from compression by adding them directly to the exclusion list in the inspector
- **Skip uncompressed textures on unknown properties** - Option to exclude uncompressed textures on unrecognized shader properties from compression
  - Prevents data corruption for non-visual textures (e.g., SPS bake data, masks, LUTs) that use pixel data for non-visual purposes
  - Already-compressed textures (DXT, BC, ASTC, etc.) on unknown properties are not affected
  - Configurable per avatar, enabled by default
  - Known properties from Unity Standard / URP / HDRP, lilToon, Poiyomi, and UTS shaders are always allowed

### Changed

- **Default excluded paths are now empty** - Excluded path presets (e.g., VRCFury temp) are no longer applied by default; they remain available via the UI "Add Path" menu
- **Texture filter flags no longer managed by presets** - `ProcessMainTextures`, `ProcessNormalMaps`, `ProcessEmissionMaps`, and `ProcessOtherTextures` are now per-component settings that persist across preset changes, consistent with other filter settings (Data Protection, Path Exclusions)
- **Separate search boxes for Frozen Textures and Preview sections** - Each section now owns its own search state, allowing independent filtering; search boxes use Unity's standard `SearchField` control
- **Texture type label relocated in preview entries** - Moved below the thumbnail for better visual grouping
- **Analysis backends return raw complexity scores** - `ITextureAnalysisBackend.AnalyzeBatch` now returns `Dictionary<Texture2D, float>` (0–1 scores) instead of fully built `TextureAnalysisResult`; score→divisor→resolution conversion moved to the service layer via `AnalysisResultHelper`
  - `CpuAnalysisBackend`, `GpuAnalysisBackend`, `AnalysisBackendFactory`, and `TextureAnalyzer` no longer depend on `ComplexityCalculator`
  - Backend contract documented: returned keys must be a subset of input keys; analysis failures on valid textures return a default score rather than dropping the entry
  - Behavior-preserving: final `TextureAnalysisResult` values are unchanged

### Fixed

- Resolve original asset path via ObjectRegistry for textures replaced by other NDMF plugins
- Collect all material references for shared textures regardless of per-property type filter
- Disable preview entry when frozen state changes in either direction (freeze or unfreeze) since the previous scan
- Frozen texture search matches the GUID fallback when the asset path cannot be resolved, consistent with the displayed text
- Invalidate the GUID-to-path cache on Unity project changes so renamed/moved assets resolve correctly
- Freeze/Unfreeze button in Preview and Frozen entries is no longer pushed off-screen by long texture names; entries are capped to the inspector view width and the texture name label clips when it would overlap the button

## [v0.7.0] - 2026-03-27

### Added

- **GPU analysis backend** - Compute shader-based texture complexity analysis
  - 15 GPU kernels mirroring all CPU analysis strategies (Fast, HighAccuracy, Perceptual, NormalMap, Combined)
  - Fixed-point atomic accumulation (scale 4000) for uint32-safe parallel reduction
  - sRGB-to-linear conversion unified via RenderTexture blit (matches CPU path)
  - AsyncGPUReadback for non-blocking result retrieval
  - Automatic GPU→CPU fallback when compute shaders are unavailable
- **Analysis backend abstraction** - `ITextureAnalysisBackend` interface with `AnalysisBackendFactory`
  - `CpuAnalysisBackend` extracted from `TextureAnalyzer` for clean separation
  - `GpuAnalysisBackend` dispatches compute shader kernels directly on source textures
  - `AnalysisResultHelper` centralizes score→divisor→resolution pipeline for both backends
  - `GpuBufferLayout` mirrors HLSL intermediate buffer layout in C#
- **Editor preferences** - Edit > Preferences > Avatar Compressor settings panel
  - Analysis backend selection (Auto / Software)
  - Debug logging toggle
  - Context-sensitive help text per backend option
- **GPU/CPU parity tests** - Comprehensive verification that GPU and CPU backends produce matching results
  - Constant sync tests validate HLSL `#define` values match `AnalysisConstants.cs`
  - Parity tests for transparent textures, varied normal maps, and all strategy types
- **Analysis backend tests** - Unit tests for `CpuAnalysisBackend`, `AnalysisBackendFactory`, `AnalysisResultHelper`, `GpuBufferLayout`
- **Editor preferences tests** - Unit tests for `AvatarCompressorPreferences`
- **Preview LRU analysis cache** - LRU cache (capacity 256) for analysis results in `PreviewGenerator` to avoid redundant recomputation

### Changed

- **Streaming texture pipeline** - Reduced peak memory from O(all textures) to O(parallelism) intermediate textures
  - Pixel reading streams one texture at a time, downsamples immediately, then releases full-resolution data
  - Build pipeline processes textures sequentially (resize→preprocess→compress→register) instead of batching all resizes upfront
  - `Parallel.ForEach` analysis releases pixel arrays per-item via `finally` block
- **RenderTexture lifecycle** - Replaced `GetTemporary`/`ReleaseTemporary` with explicit `new`/`DestroyImmediate`
  - Native GPU memory freed immediately instead of pooled across calls
- **sRGB-to-linear decode unified** - Both CPU and GPU backends blit sRGB textures to linear RenderTexture
  - Ensures identical hardware decode path regardless of backend
  - `GetReadablePixelsSingle` forces blit path for sRGB textures even when readable
- **CPU analysis optimization** - Texture-level parallelism via `CpuAnalysisBackend.Parallel.ForEach`
  - Welford's algorithm for single-pass block variance computation
  - Sobel gradient sqrt calls reduced from 2 to 1 per pixel in `NormalMapPreprocessor`
  - `HasSignificantAlpha` computed during analysis to eliminate redundant GPU readback
- **Magic numbers replaced with constants** - `AnalysisConstants` expanded with all shared thresholds
  - DCT high-frequency threshold, emission boost divisor, sparse texture penalty, alpha threshold, epsilon
  - Sub-sampling denominators for Sobel, edge density, and DCT blocks
  - Detail density block size, min threshold, and variance multiplier
- **Warning flags scoped to instance** - `_streamingMipmapsWarningShown` and `_buildContextWarningShown` changed from `static` to instance fields
- **Debug settings migrated** - Moved from `TextureCompressorEditor` inline UI to `AvatarCompressorPreferences` with DI injection
- **Dead code removed** - Unused `Summary` property from `IAnalysisResult`, `TexturePixelData`, `TextureComplexityResult` fields, frozen-skip dead code in preview

### Fixed

- **Negative float-to-uint UB** - `AtomicAddFixed` now clamps to zero before conversion to prevent undefined behavior from Welford's rounding errors
- **GPU uint32 overflow** - Fixed-point scale tuned to 4000 and DCT accumulation restructured to stay within uint32 range
- **Alpha detection on resized texture** - Alpha now detected after resize instead of on original, avoiding unnecessary BC7 selection when downscaling removes alpha regions
- **Frozen texture alpha parity** - Frozen preview alpha detection deferred to after resize to match build pipeline
- **Degenerate normal reset** - Zero-length normals reset to flat normal (0, 0, 1) instead of z=0
- **Compression failure resource leak** - Resized texture destroyed on compression failure to prevent native resource leak
- **SerializedObject native memory leak** - Preview `SerializedObject` wrapped in `using` to prevent native memory leak
- **Preview analysis cache key** - Added asset dependency hash to cache key to invalidate on texture changes
- **GPU normal map sampling offset** - Aligned GPU normal map sampling to start at 1 (not 0), matching CPU backend
- **Per-texture error handling** - Analysis and resize failures caught per-texture instead of aborting entire batch
- **Analysis normalization bounds** - Recalibrated percentile bounds for linear color space
  - Both CPU and GPU backends now process textures in linear space, shifting raw metric values from sRGB-calibrated bounds; bounds scaled to compensate
  - Fast ×1.18, HighAccuracy ×1.03, Perceptual ×1.05; Low and High bounds scaled uniformly to preserve score linearity
- **Preset compression ordering** - Aggressive/Maximum presets switched from Fast to Combined strategy
  - Fast strategy produced ~2× higher complexity scores than Combined, causing Aggressive to compress less than Balanced
  - All built-in presets now use Combined strategy with calibrated thresholds for monotonic compression progression
  - Maximum preset MinDivisor raised to 4 for guaranteed minimum 4× reduction
  - AggressivePlus/MaximumPlus custom presets updated to match (Combined strategy, recalibrated thresholds)

## [v0.6.0] - 2026-03-06

### Added

- **Normal map preprocessing pipeline** - Channel layout conversion for correct compression output
  - Reads XY from source channels (RG/AG/RGB) and reconstructs Z via unit sphere constraint
  - Writes to target layout per format: BC5→RG, DXTnm→AG, BC7 RGB→alpha preserved, Uncompressed→RGB
  - Normalizes degenerate vectors (length < 0.0001) to default flat normal (0, 0, 1)
  - Preserves Z sign for 3-channel formats (object-space normal maps)
- **Normal map source layout auto-detection** - Pixel heuristic analysis for ambiguous formats (DXT5/BC7)
  - Detects AG (DXTnm), RG, and RGB layouts using R/B constants, unit vector validity, Z sign consistency, and alpha patterns
  - Falls back to AG layout for non-readable DXT5/BC7 textures

### Changed

- **Texture compression flow restructured** - Extracted from TextureFormatSelector into TextureCompressorService
  - `ProcessSingleTexture()` handles individual texture processing with frozen settings, resizing, format selection, and logging
  - `ApplyCompression()` applies compression with normal map preprocessing and fallback handling
  - `ApplyFallbackCompression()` restores original pixels and re-preprocesses for fallback format
  - TextureFormatSelector now handles format selection only (no side effects)
- **Normal map resize quality improved** - TextureProcessor uses linear color space for normal maps
  - Prevents sRGB gamma correction from corrupting vector data
  - Uses higher precision RenderTextures (Float/Half) to reduce quantization error during resizing
- **ZSignThreshold split** - Replaced single threshold with `ZMagnitudeThreshold` and `MixedZRatioThreshold` for clearer semantics

### Fixed

- **Texture Format Selector** - Fixed the issue where uncompressed textures were compressed with PC format on iOS build target
- **Normal map sRGB corruption** - Fixed normal map vector data being corrupted by sRGB gamma correction during resize
- **Non-readable normal map handling** - Fixed layout detection failure for non-readable DXT5/BC7 textures by defaulting to AG layout

## [v0.5.0] - 2026-01-31

### Added

- **Custom Preset Asset** - ScriptableObject-based preset system for reusable custom settings
  - Create presets via Assets menu or "+" button in Inspector
  - Save current settings to linked preset with sync indicator (Modified/Synced)
  - Discard local changes and reload from preset
  - Unlink preset while keeping current settings
  - Auto-apply preset settings when switching to Custom mode with linked asset
  - Presets can be shared across multiple avatars and projects
  - Unit tests for preset operations (ApplyTo, CopyFrom, MatchesSettings)
- **Custom Preset Selection Menu** - Dropdown menu for selecting presets by `MenuPath`
  - Hierarchical menu structure (e.g., "PC/High Detail", "Quest/Optimized")
  - Checkmark indicator for currently selected preset
  - Presets without `MenuPath` are hidden from menu but can be assigned via object field
- **Use Only Mode** - Read-only preset viewing when a preset is selected
  - Settings summary shows current configuration at a glance
  - Description field displayed when set on preset
  - Edit button to switch to edit mode
- **Preset Editing Restrictions** - Protection for non-editable presets
  - `Lock` field to prevent accidental modifications to user presets
  - Built-in preset detection (presets bundled with this package)
  - External package preset detection (presets from other packages)
  - Lock icon indicates restricted presets with tooltip explaining reason
  - Unlink confirmation dialog when attempting to edit restricted presets
- **LRU Cache Utility** - Generic `LruCache<TKey, TValue>` class for editor state management
  - Configurable capacity with automatic eviction of oldest entries
  - Used for button rect caching and edit mode state tracking
  - Comprehensive unit tests for cache operations
- **Custom preset UI tests** - Unit tests for new custom preset components
  - `PresetEditorStateTests` - Edit mode state management
  - `PresetEditTransitionTests` - Mode transition logic
  - `PresetScannerTests` - Preset discovery and menu building
  - `PresetLocationResolverTests` - Preset location and restriction detection
- **Menu ordering for custom presets** - `MenuOrder` field to control display order
  - Lower values appear first in the menu
  - Default value is 1000, allowing built-in presets to appear before user presets
- **Built-in custom presets** - 5 presets to fill gaps between existing compression presets
  - `High Quality+` (MenuOrder: 100) - Between High Quality and Quality
  - `Quality+` (MenuOrder: 200) - Between Quality and Balanced
  - `Balanced+` (MenuOrder: 300) - Between Balanced and Aggressive
  - `Aggressive+` (MenuOrder: 400) - Between Aggressive and Maximum
  - `Maximum+` (MenuOrder: 500) - Slightly better than Maximum

### Changed

- **Settings UI simplified** - Removed section headers from custom settings for cleaner layout
- **Namespace restructured** - Reorganized namespaces for consistency (**Breaking**)
  - Editor: `common` → `editor`
  - Editor: `texture` → `editor.texture`
  - Editor: `texture.editor` → `editor.texture`
  - Editor: `texture.ui` → `editor.texture.ui`
  - Runtime: `texture` → (root namespace)
- **Editor UI refactored** - Modularized Inspector code for maintainability
- **Test structure reorganized** - Grouped tests by module (Analysis, Core, UI, etc.)
- **Custom preset class renamed** - `CustomCompressorPreset` → `CustomTextureCompressorPreset` (**Breaking**)
  - Clearer naming to indicate texture-specific functionality
  - Added `Lock` and `Description` fields for preset management
- **Custom preset UI restructured** - Extracted into dedicated `UI/Custom/` directory
  - `CustomSection` - Main entry point for custom preset UI
  - `PresetEditorState` - Manages edit mode vs use-only mode state
  - `PresetRestriction` - Enum for editing restriction levels
  - `PresetLocationResolver` - Determines preset editability based on location
  - `PresetEditTransition` - Handles mode transitions with confirmation dialogs
  - `PresetScanner` - Scans and caches presets with `MenuPath` for menu building

### Fixed

- **MinResolution default value alignment** - Fixed inconsistency between field default and Balanced preset
  - Changed default from 32 to 64 in both `TextureCompressor` and `CustomTextureCompressorPreset`
  - Ensures new components start with values matching the Balanced preset
- **Preset not applied on component add** - Added `Reset()` method to `TextureCompressor`
  - Preset settings are now automatically applied when the component is first added
  - Also applies when using "Reset" from the Inspector context menu
- **Preset button layout** - Fixed uneven spacing of preset selection buttons in Editor UI
  - Buttons now evenly distributed across available width
  - Consistent spacing between buttons using calculated widths
- **Emission map quality boost** - Fixed calculation that was incorrectly reducing quality instead of boosting it
- **Custom preset edit mode stability** - Fixed issues with edit mode state management
  - NullReferenceException no longer occurs after unlinking a preset
  - Edit mode now auto-exits when preset becomes locked externally
  - Locked presets can no longer be edited even when edit mode flag is set

## [v0.4.0] - 2026-01-16

### Added

- **Search functionality** - Filter frozen textures and preview list by texture name
  - Search box at the top of the frozen textures and preview sections
  - Supports both exact substring matching and fuzzy matching (Bitap algorithm)
  - Toggle button to switch between exact and fuzzy search modes
  - Shows filtered count in section headers (e.g., "Frozen Textures (2/5)")
  - Displays "X hidden by search" indicator when items are filtered out
- **Clickable texture thumbnails** - Click thumbnails to highlight assets in Project window
  - Applies to both frozen textures list and compression preview
  - Cursor changes to link pointer on hover for visual feedback
  - Works even when the row is disabled (e.g., skipped textures)
- **GitHub repository link** - Added repository link section at bottom of Inspector
  - Direct link to project homepage for easy access to documentation and issues
- **Runtime-generated texture skipping** - Textures without asset paths are now automatically skipped
  - Prevents corruption of data textures dynamically created during build
  - These textures may use RGB values for non-visual data (depth, deformation vectors)
  - New `SkipReason.RuntimeGenerated` enum value for UI display
- **Path-based texture exclusion** - Exclude textures by asset path prefix
  - `ExcludedPaths` list in TextureCompressor component for user-defined exclusions
  - Textures with paths starting with listed prefixes are skipped from compression
  - Built-in presets for common packages (e.g., VRCFury Temp)
  - Collapsible "Path Exclusions" section in Editor UI with preset buttons
  - New `SkipReason.ExcludedPath` enum value for UI display
- **Animation-referenced material support** - Materials referenced by animations are now included in compression
  - Uses NDMF's `AnimatorServicesContext` to detect materials in animation clips (MaterialSwap, etc.)
  - MaterialCloner can now clone additional materials beyond renderer-attached ones
  - TextureCollector collects textures from animation-referenced materials
  - Animation curves are automatically updated to reference compressed textures
- **Component-referenced material support** - Materials referenced by components (MA MaterialSetter, etc.) are now detected
  - Scans all components' serialized properties for Material references
  - Respects `EditorOnly` tag (excluded from collection as they are stripped from build)
- **Non-NDMF usage warning** - Added runtime warning when `ICompressor.Compress()` is called outside NDMF build context
  - Warns users that Renderer material references will be changed (though original .mat files are NOT modified)
  - Recommends using the NDMF plugin for non-destructive workflow

### Changed

- **NDMF plugin configuration** - Added `WithRequiredExtensions` for `AnimatorServicesContext`
  - Ensures animation reference updates work correctly by requiring the animator services context
- **Frozen texture identification** - Changed from asset path to GUID-based identification (**Breaking**)
  - `FrozenTextureSettings.TexturePath` renamed to `TextureGuid`
  - `TextureCompressor` API methods now accept GUID instead of asset path:
    - `IsFrozen(string guid)`
    - `GetFrozenSettings(string guid)`
    - `SetFrozenSettings(string guid, FrozenTextureSettings settings)`
    - `UnfreezeTexture(string guid)`
  - Prevents broken references when texture files are moved or renamed
  - Legacy path-based settings are automatically migrated via `[FormerlySerializedAs]`
  - Migration UI in Inspector to convert legacy path entries to GUID
- **TextureProcessor responsibility simplified** - Now handles resizing only, compression moved to TextureFormatSelector
  - Clearer separation of concerns between resizing and compression
  - TextureCompressorService now coordinates both operations
- **TextureCompressorPass refactored** - Extracted pass logic into dedicated class
  - Better separation of concerns between plugin registration and execution
  - Improved error handling with try-catch and warning messages
- **MaterialCloner moved** - Relocated from `Common/Services` to `TextureCompressor/Core/Services`
  - Now part of the TextureCompressor module for better cohesion
  - Enhanced to support cloning additional materials beyond renderer-attached ones
- **Streaming mipmaps warning** - Now only displays once per build instead of per texture
- **Unit tests expanded** - Added comprehensive tests for new features
  - MaterialCollector tests (animation/component material detection, EditorOnly filtering)
  - MaterialReference tests (equality, cloning, source tracking)
  - ComponentUtils tests (IsEditorOnly hierarchy traversal)
  - TextureCollector tests (EditorOnly tagged object skipping, RuntimeGenerated skip, ExcludedPath skip)
  - TextureProcessor tests for resize functionality and settings preservation

### Fixed

- **Normal map alpha channel preservation** - Normal maps with alpha now use BC7 instead of BC5
  - BC5 format only stores 2 channels (RG), losing alpha data
  - Ensures alpha information is preserved for special normal map workflows
- **Preview format consistency** - Preview now correctly shows preserved format for already-compressed textures
  - Matches the actual compression behavior where original compressed formats are maintained
  - Prevents misleading format predictions in the preview UI
- **DXT/BC texture dimension compatibility** - `EnsureMultipleOf4` now rounds up instead of down
  - Ensures textures meet the 4x4 block size requirement for DXT/BC compression formats
  - Prevents potential texture corruption from undersized dimensions
- **Frozen texture skip handling** - Skipped frozen textures now display correctly in preview
- **Modular Avatar compatibility** - Added `AfterPlugin("nadena.dev.modular-avatar")` to ensure proper execution order
  - Fixes potential issues with materials added/modified by Modular Avatar not being processed correctly
  - Ensures animation-referenced materials from MA are properly detected and compressed
- **Preview memory calculation accuracy** - Fixed memory estimation to account for mipmap levels ([@KosmicAnomaly](https://github.com/KosmicAnomaly))
  - Previously used `Profiler.GetRuntimeMemorySizeLong` which returns runtime overhead, not VRAM usage
  - Now calculates compressed memory based on format bits-per-pixel and all mipmap levels
  - Each mipmap level adds 1/4 of the previous level's memory (geometric series)
  - Provides more accurate before/after memory comparison in the preview UI

## [v0.3.4] - 2026-01-06

### Fixed

- **Mipmap streaming** - Fixed NDMF warning about mipmap streaming not being enabled on generated textures
  - Newly compressed textures now have `m_StreamingMipmaps` enabled via SerializedObject
  - Follows the same approach as TexTransTool for proper streaming mipmap support
  - Added comprehensive unit tests for mipmap streaming behavior

## [v0.3.3] - 2026-01-06

### Fixed

- **Mipmap preservation** - Fixed mipmap generation being lost during texture processing ([@dtupper](https://github.com/dtupper))
  - `ResizeTo` and `Copy` methods now preserve source texture's mipmap setting
  - Improves performance, visual quality, and VRAM optimization for processed textures
  - Added comprehensive unit tests for mipmap preservation behavior

## [v0.3.2] - 2026-01-06

### Added

- **Non-destructive tests** - Comprehensive test suite verifying compression process doesn't modify original assets
  - Material non-destructive tests (texture reference, shader, color, name, render queue)
  - Texture non-destructive tests (pixels, dimensions, name, format)
  - Multiple and shared texture tests across materials
  - Hierarchy tests including inactive GameObjects
  - Post-compression state verification tests
  - Frozen texture settings compatibility tests
  - Mixed renderer type tests (MeshRenderer, SkinnedMeshRenderer)
  - Preset variation tests for all compression presets
  - Edge case tests (null materials, empty arrays, size boundary conditions)

### Fixed

- **TexTransTool compatibility** - Fixed conflicts with TexTransTool's AtlasTexture feature
  - Added `ObjectRegistry.RegisterReplacedObject` for materials and textures to enable proper reference tracking across NDMF plugins
  - Plugin now runs before TexTransTool in the build pipeline

## [v0.3.1] 2026-01-05

### Fixed

- **CHANGELOG** - Fixed version header not updated for v0.3.0 release

## [v0.3.0] 2026-01-05

### Added

- **Frozen Textures** - Manual override for individual texture compression settings
  - Freeze specific textures to control their compression independently
  - Configurable divisor (1, 2, 4, 8, 16) per frozen texture
  - Format override (Auto, DXT1, DXT5, BC5, BC7, ASTC_4x4, ASTC_6x6, ASTC_8x8)
  - Skip compression option to exclude textures entirely
  - Validation for divisor values with automatic correction to nearest valid value
  - Warning display for missing texture assets in frozen list
  - Freeze/Unfreeze buttons in preview and dedicated Frozen Textures section
- **Unit tests** for FrozenTextureSettings, TextureCollector, and TextureCompressor config management

### Changed

- **Runtime directory restructured** - Organized into `Components/` and `Models/` subdirectories

## [v0.2.0] 2026-01-04

### Added

- **Component placement warning** - Displays warning when TextureCompressor is not on avatar root
  - Editor: HelpBox warning in Inspector
  - Build: Warning logged to Unity console (does not fail build)
- **Platform-specific compression formats** - Automatic format selection based on build target
  - Desktop (PC): DXT1, DXT5, BC5 (normal maps), BC7 (high complexity)
  - Mobile (Quest/Android): ASTC 4x4, 6x6, 8x8 based on complexity and alpha
- **High-quality format option** for high complexity textures (BC7/ASTC_4x4)
- **Memory estimation display** in compression preview showing estimated VRAM usage
- **Predicted compression format display** in texture list preview
- **Unit tests** for TextureProcessor and TextureFormatSelector

### Changed

- **Renamed** `TextureResizer` to `TextureProcessor` for better clarity
- **Renamed** `HighQualityComplexityThreshold` to `HighComplexityThreshold` for consistency
- **Refactored** texture format selection into dedicated `TextureFormatSelector` class

### Fixed

- **Texture settings preservation** during resizing - wrapMode, filterMode, and anisoLevel are now copied from source texture
- **Build phase** changed from Transforming to Optimizing for proper NDMF pipeline integration
- **Mobile format selection** now properly incorporates alpha channel support
- **ASTC format** alpha support clarified in mobile format selection
- **Unnecessary compression** now skipped for already formatted textures
- **Pixel reading failures** now logged for better debugging
- **ExecuteAlways attribute removed** from TextureCompressor to prevent unintended execution in edit mode
- **Auto-referencing disabled** in asmdef files to avoid unnecessary dependencies

## [0.1.0] - 2026-01-03

### Added

- Initial release of Avatar Compressor (LAC - Limitex Avatar Compressor)
- **Texture Compressor** with complexity-based compression
  - Multiple analysis strategies: Fast, HighAccuracy, Perceptual, and Combined
  - 5 built-in presets: HighQuality, Quality, Balanced, Aggressive, Maximum
  - Custom configuration mode for fine-tuned control
  - Texture type awareness with specialized handling for normal maps and emission maps
  - Shared texture optimization (textures used by multiple materials are processed once)
- Editor UI with real-time compression preview
- NDMF integration for non-destructive avatar builds
- Runs before Avatar Optimizer in the build pipeline for optimal results
