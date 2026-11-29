using System;
using System.Collections.Generic;
using System.IO;
using Robust.Client.Graphics;
using Robust.Shared.ContentPack;
using Robust.Shared.Graphics;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Maths;
using Robust.Shared.Resources;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Robust.Client.ResourceManagement
{
    /// <summary>
    ///     Handles the loading code for RSI files.
    ///     See <see cref="RSI"/> for the RSI API itself.
    /// </summary>
    public sealed class RSIResource : BaseResource
    {
        public override ResPath? Fallback => new("/Textures/error.rsi");

        public RSI RSI { get; private set; } = default!;

        /// <summary>
        ///     The minimum version of RSI we can load.
        /// </summary>
        public const uint MINIMUM_RSI_VERSION = RsiLoading.MINIMUM_RSI_VERSION;

        /// <summary>
        ///     The maximum version of RSI we can load.
        /// </summary>
        public const uint MAXIMUM_RSI_VERSION = RsiLoading.MAXIMUM_RSI_VERSION;

        public override void Load(IDependencyCollection dependencies, ResPath path)
        {
            var manager = dependencies.Resolve<IResourceManager>();
            var clyde = dependencies.Resolve<IClyde>();
            var cache = dependencies.Resolve<IResourceCacheInternal>();

            // Browser/WASM robustness: the wasm-AOT runtime intermittently reads `RsiMetadata.States`
            // as null (a manifest that parsed with a valid `states` array, of a DIFFERENT RSI every
            // boot) which made LoadPreTextureCommon bail and LoadPostTexture NRE — that RSI's sprites
            // then never rendered. The corruption is per-parse/instance, so re-running the whole load
            // once reliably succeeds. The normal case proceeds with no retry / no extra cost.
            for (var attempt = 0; ; attempt++)
            {
                var loadStepData = new LoadStepData {Path = path};
                LoadPreTexture(manager, ref loadStepData);

                if (loadStepData.Rsi == null && attempt < 3)
                {
                    System.Console.WriteLine("[res] " +
                        $"RSI {path} produced no states (browser/WASM AOT quirk); retrying load (attempt {attempt + 1}).");
                    continue;
                }

                if (loadStepData.Rsi == null)
                    return;

                LoadTexture(clyde, ref loadStepData);
                LoadPostTexture(ref loadStepData);
                LoadFinish(cache, ref loadStepData);

                loadStepData.AtlasSheet.Dispose();
                return;
            }
        }

        internal static void LoadTexture(IClyde clyde, ref LoadStepData loadStepData)
        {
            loadStepData.AtlasTexture = clyde.LoadTextureFromImage(
                loadStepData.AtlasSheet,
                loadStepData.Path.ToString(),
                loadStepData.LoadParameters);
        }

        internal static void LoadPreTexture(IResourceManager manager, ref LoadStepData data)
        {
            var manifestPath = data.Path / "meta.json";
            if (manager.TryContentFileRead(manifestPath, out var manifestFile))
            {
                LoadPreTextureFolder(manager, ref data, manifestFile);
            }
            else
            {
                var rsicPath = data.Path.WithExtension("rsic");
                if (manager.TryContentFileRead(rsicPath, out var rsicFile))
                {
                    LoadPreTextureRsic(ref data, rsicFile);
                }
                else
                {
                    throw new FileNotFoundException($"Unable to find .rsi file: {data.Path}");
                }
            }
        }

        private static void LoadPreTextureFolder(IResourceManager manager, ref LoadStepData data, Stream manifestFile)
        {
            RsiLoading.RsiMetadata metadata;
            using (manifestFile)
            {
                metadata = RsiLoading.LoadRsiMetadata(manifestFile);
            }

            // Browser/WASM robustness: the wasm-AOT runtime intermittently reads an RsiMetadata's
            // `States` member as null (a DIFFERENT RSI fails to load every boot). The transient read
            // is per-parse: re-reading the manifest and re-parsing reliably yields a valid array.
            // This guard lives here (not just at the caller `Load`) because the RSI-preload path
            // calls LoadPreTexture directly and never goes through the Load-level retry.
            if (metadata.States is not { Length: > 0 } &&
                manager.TryContentFileRead(data.Path / "meta.json", out var retryManifest))
            {
                var retryMetadata = RsiLoading.LoadRsiMetadata(retryManifest);
                if (retryMetadata.States is { Length: > 0 })
                {
                    System.Console.WriteLine($"[res] RSI {data.Path} States read null on first parse; retried successfully.");
                    metadata = retryMetadata;
                    retryManifest.Dispose();
                }
            }

            Image<Rgba32>[]? images = null;
            Image<Rgba32> sheet;

            try
            {
                var path = data.Path;
                images = RsiLoading.LoadImages(
                    metadata,
                    SixLabors.ImageSharp.Configuration.Default,
                    name =>
                    {
                        var texPath = path / (name + ".png");
                        return manager.ContentFileRead(texPath);
                    });

                // The state images are ground truth: their dimensions define exactly how many frames
                // the loader blits per state and where LoadPostTexture assigns regions. The parsed
                // delay/direction metadata is what the browser-WASM runtime intermittently corrupts
                // (a different RSI every boot) — using it to lay out the atlas shifts every later
                // state's region onto another state's pixels (Hawaiian pizza rendered as box3/slice).
                // Deriving the per-state frame count from the actual PNG (which cannot be corrupted)
                // keeps GenerateAtlas and LoadPostTexture consistent for ANY parse.
                data.FrameCounts = new int[images.Length];
                for (var i = 0; i < images.Length; i++)
                {
                    var fsx = metadata.Size.X;
                    var fsy = metadata.Size.Y;
                    var frames = (images[i].Width / Math.Max(1, fsx)) * (images[i].Height / Math.Max(1, fsy));
                    data.FrameCounts[i] = frames <= 0 ? 1 : frames;
                }

                sheet = RsiLoading.GenerateAtlas(
                    metadata,
                    data.FrameCounts,
                    images,
                    SixLabors.ImageSharp.Configuration.Default,
                    out var dimensionX);

                data.AtlasSheet = sheet;
                data.DimX = dimensionX;
            }
            finally
            {
                if (images != null)
                {
                    foreach (var image in images)
                    {
                        image.Dispose();
                    }
                }
            }

            // Build the per-state region lists (must run; LoadPostTexture assigns regions from these).
            LoadPreTextureCommon(metadata, ref data);

            data.LoadParameters = metadata.LoadParameters;
            data.MetaAtlas = metadata.MetaAtlas;
        }

        private static void LoadPreTextureRsic(ref LoadStepData data, Stream rsicFile)
        {
            Image<Rgba32> image;
            using (rsicFile)
            {
                image = Image.Load<Rgba32>(rsicFile);
            }

            data.AtlasSheet = image;

            var textDataList = image.Metadata.GetPngMetadata().TextData;
            if (!textDataList.TryFirstOrNull(
                    static data => data.Keyword == RsiLoading.RsicPngField,
                    out var pngMetadata))
                throw new InvalidDataException(".rsic does not have metadata field");

            var metadata = RsiLoading.LoadRsiMetadata(pngMetadata.Value.Value);

            data.FrameCounts = RsiLoading.CalculateFrameCounts(metadata);

            LoadPreTextureCommon(metadata, ref data);

            data.DimX = image.Width / metadata.Size.X;
            data.LoadParameters = metadata.LoadParameters;
            data.MetaAtlas = metadata.MetaAtlas;
        }

        private static void LoadPreTextureCommon(
            RsiLoading.RsiMetadata metadata,
            ref LoadStepData data)
        {
            // Browser/WASM robustness: the wasm-AOT runtime intermittently reads the `States` member
            // of an RsiMetadata as NULL on a LATER access even though an EARLIER access returned the
            // array (a different RSI fails to load every boot). Capture the array into a local ONCE —
            // every subsequent use is the same stable reference, so no later field re-read can NRE.
            var states = metadata.States;

            if (states == null || states.Length == 0)
            {
                // If the metadata has no states (transient corrupted field read, or genuinely empty),
                // don't brick the whole resource load — return and let RSIResource.Load retry once
                // (a fresh parse reliably yields the array).
                System.Console.WriteLine("[res] " + $"RSI {data.Path} has no states ({(states?.Length ?? -1)}); skipping.");
                return;
            }

            var stateCount = states.Length;
            var toAtlas = new StateReg[stateCount];

            var frameSize = metadata.Size;
            var rsi = new RSI(frameSize, data.Path, stateCount);

            var callbackOffsets = new Dictionary<RSI.StateId, Vector2i[][]>(stateCount);

            // Do every state.
            for (var stateI = 0; stateI < stateCount; stateI++)
            {
                var index = stateI;
                ref var reg = ref toAtlas[index];

                // Non-null here: the early-return above guarantees the captured array is populated.
                var stateObject = states[index];

                // Browser/WASM robustness: a single malformed state (null reference or null delays,
                // which previously NRE'd LoadPreTextureCommon and took down the whole RSI) should be
                // skipped, not fatal. Replace it with an empty-but-valid placeholder so downstream
                // passes (LoadPostTexture) never dereference a null slot.
                if (stateObject == null || stateObject.Delays == null)
                {
                    System.Console.WriteLine("[res] " +
                        $"RSI {data.Path} state #{index} is malformed ({(stateObject == null ? "null state" : "null delays")}); skipping.");
                    reg.Output = Array.Empty<AtlasTexture[]>();
                    reg.Indices = Array.Empty<int[]>();
                    reg.Offsets = Array.Empty<Vector2i[]>();
                    continue;
                }

                var (foldedDelays, foldedIndices) = FoldDelays(stateObject.Delays);

                if (foldedIndices.Length == 0 || stateObject.DirCount == 0)
                {
                    System.Console.WriteLine("[res] " + $"RSI {data.Path} state #{index} ('{stateObject.StateId}') folded to zero frames; skipping.");
                    reg.Output = Array.Empty<AtlasTexture[]>();
                    reg.Indices = Array.Empty<int[]>();
                    reg.Offsets = Array.Empty<Vector2i[]>();
                    continue;
                }

                var textures = new AtlasTexture[foldedIndices.Length][];
                var callbackOffset = new Vector2i[foldedIndices.Length][];

                for (var i = 0; i < textures.Length; i++)
                {
                    textures[i] = new AtlasTexture[foldedIndices[0].Length];
                    callbackOffset[i] = new Vector2i[foldedIndices[0].Length];
                }

                reg.Output = textures;
                reg.Indices = foldedIndices;
                reg.Offsets = callbackOffset;

                var dirType = stateObject.DirCount switch
                {
                    1 => RsiDirectionType.Dir1,
                    4 => RsiDirectionType.Dir4,
                    8 => RsiDirectionType.Dir8,
                    _ => throw new InvalidOperationException()
                };

                var state = new RSI.State(
                    frameSize,
                    rsi,
                    stateObject.StateId,
                    dirType,
                    foldedDelays,
                    textures);

                rsi.AddState(state);

                callbackOffsets[stateObject.StateId] = callbackOffset;
            }

            data.Rsi = rsi;
            data.CallbackOffsets = callbackOffsets;
            data.AtlasList = toAtlas;
            data.FrameSize = frameSize;
        }

        internal static void LoadPostTexture(ref LoadStepData data)
        {
            var dimX = data.DimX;
            var toAtlas = data.AtlasList;
            var frameSize = data.FrameSize;
            var texture = data.AtlasTexture;

            var sheetOffset = 0;
            for (var toAtlasIndex = 0; toAtlasIndex < toAtlas.Length; toAtlasIndex++)
            {
                ref var reg = ref toAtlas[toAtlasIndex];
                var frameCap = data.FrameCounts[toAtlasIndex];
                var assigned = 0;
                for (var i = 0; i < reg.Indices.Length; i++)
                {
                    var dirIndices = reg.Indices[i];
                    var dirOutput = reg.Output[i];
                    var dirOffsets = reg.Offsets[i];

                    for (var j = 0; j < dirIndices.Length; j++)
                    {
                        // Clamp: never assign a region past this state's own (image-derived) frame
                        // count — a corrupted parse that over-counts FoldDelays must not point the
                        // sprite into the NEXT state's pixels.
                        if (dirIndices[j] >= frameCap)
                            continue;

                        var index = sheetOffset + dirIndices[j];

                        var sheetColumn = index % dimX;
                        var sheetRow = index / dimX;
                        var sheetPos = (sheetColumn * frameSize.X, sheetRow * frameSize.Y);

                        dirOffsets[j] = sheetPos;
                        dirOutput[j] = new AtlasTexture(texture, UIBox2.FromDimensions(data.AtlasOffset + sheetPos, frameSize));
                        assigned++;
                    }
                }

                // Keep the layout advance aligned with GenerateAtlas (which blits FrameCounts[i] frames).
                sheetOffset += frameCap;
            }
        }

        internal void LoadFinish(IResourceCacheInternal cache, ref LoadStepData data)
        {
            RSI = data.Rsi;
            cache.RsiLoaded(new RsiLoadedEventArgs(data.Path, this, data.AtlasSheet, data.CallbackOffsets));
        }

        /// <summary>
        ///     Folds a per-directional sets of animation delays
        ///     into an equivalent set of animation delays and indices that works for every direction.
        /// </summary>
        internal static (float[] delays, int[][] indices) FoldDelays(float[][] delays)
        {
            if (delays.Length == 1)
            {
                // Short circuit handle single directional sprites.
                var delayList = delays[0];
                var output = new float[delayList.Length];
                var indices = new int[delayList.Length];

                for (var i = 0; i < delayList.Length; i++)
                {
                    output[i] = delayList[i];
                    indices[i] = i;
                }

                return (output, new[] {indices});
            }

            // Multiply by 1000 so we have millisecond precision in our fixed point.
            const float fixedPointResolution = 1000;

            var dirCount = delays.Length;

            // Convert to int[][] to use our fixed point and avoid floating point pains.
            // Also we mutate these arrays to make the calculations easier.
            // We also calculate the lengths for later.
            var iDelays = new int[dirCount][];
            Span<int> dirLengths = stackalloc int[dirCount];
            var maxLength = 0;

            for (var d = 0; d < dirCount; d++)
            {
                var length = 0;
                var fDelayList = delays[d];
                var delayList = new int[fDelayList.Length];
                iDelays[d] = delayList;

                for (var i = 0; i < delayList.Length; i++)
                {
                    var delay = (int) (fDelayList[i] * fixedPointResolution);
                    delayList[i] = delay;
                    length += delay;
                }

                maxLength = Math.Max(length, maxLength);
                dirLengths[d] = length;
            }

            // Extend final delay so that all sets have the same total length.
            // Strictly speaking this shouldn't be necessary, since the RSI spec mandates equal lengths.
            // But better safe than sorry, especially if there's some funky floating point conversions.
            for (var d = 0; d < dirCount; d++)
            {
                var length = dirLengths[d];
                var diff = maxLength - length;

                iDelays[d][^1] += diff;
            }

            // Calculate base texture indices for the directions.
            Span<int> dirIndexOffsets = stackalloc int[dirCount];
            dirIndexOffsets.Fill(0);

            for (var i = 0; i < dirCount - 1; i++)
            {
                dirIndexOffsets[i + 1] = dirIndexOffsets[i] + delays[i].Length;
            }

            // Offsets in each directions array, since we don't go through each with the same index.
            Span<int> dirDelayOffsets = stackalloc int[dirCount];
            dirDelayOffsets.Fill(0);

            // Output delays list.
            var newDelays = new List<int>();

            // Output indices list.
            var newIndices = new List<int>[dirCount];
            for (var d = 0; d < dirCount; d++)
            {
                newIndices[d] = new List<int>();
            }

            // Actually get churning through these delays.
            while (true)
            {
                var minDelay = int.MaxValue;

                // Calculate the minimum delay for each direction we're currently at.
                for (var d = 0; d < dirCount; d++)
                {
                    var o = dirDelayOffsets[d];
                    var delay = iDelays[d][o];

                    minDelay = Math.Min(delay, minDelay);

                    // This will obviously be a frame, so write the index for the texture into output indices.
                    newIndices[d].Add(dirIndexOffsets[d] + o);
                }

                // Add said minimum delay to the output delays.
                newDelays.Add(minDelay);

                for (var d = 0; d < dirCount; d++)
                {
                    ref var o = ref dirDelayOffsets[d];
                    ref var delay = ref iDelays[d][o];

                    // Subtract working delays.
                    delay -= minDelay;

                    if (delay == 0)
                    {
                        // Increment offset in array for the direction(s) that fully completed a frame this iteration.
                        o += 1;
                    }

                    // We've reached the end of one direction.
                    // Since every direction has the same length, this *must* mean we're done.
                    if (o == iDelays[d].Length)
                    {
                        goto done;
                    }
                }
            }

            done:

            // Turn output data into a format suitable for returning and we're done.
            var floatDelays = new float[newDelays.Count];

            for (var i = 0; i < newDelays.Count; i++)
            {
                floatDelays[i] = newDelays[i] / fixedPointResolution;
            }

            var arrayIndices = new int[dirCount][];
            for (var d = 0; d < dirCount; d++)
            {
                arrayIndices[d] = newIndices[d].ToArray();
            }

            return (floatDelays, arrayIndices);
        }

        internal struct LoadStepData()
        {
            public bool Bad = false;
            public ResPath Path = default!;
            public Image<Rgba32> AtlasSheet = null!;
            public int DimX = 0;
            public StateReg[] AtlasList = null!;
            public int[] FrameCounts = null!;
            public Vector2i FrameSize = default;
            public Dictionary<RSI.StateId, Vector2i[][]> CallbackOffsets = null!;
            public Texture AtlasTexture = null!;
            public Vector2i AtlasOffset = default;
            public RSI Rsi = null!;
            public TextureLoadParameters LoadParameters = default;
            public bool MetaAtlas = false;
        }

        internal struct StateReg
        {
            public AtlasTexture[][] Output;
            public int[][] Indices;
            public Vector2i[][] Offsets;
        }
    }
}
