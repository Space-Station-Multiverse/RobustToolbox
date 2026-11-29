using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using JetBrains.Annotations;
using Robust.Shared.Graphics;
using Robust.Shared.Log;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.PixelFormats;
using ImageConfiguration = SixLabors.ImageSharp.Configuration;

namespace Robust.Shared.Resources;

/// <summary>
/// RSI manipulation and loading behavior. Server (Packaging/ACZ) and client (loading).
/// </summary>
internal static class RsiLoading
{
    private static readonly float[] OneArray = {1};

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    ///     The minimum version of RSI we can load.
    /// </summary>
    public const uint MINIMUM_RSI_VERSION = 1;

    /// <summary>
    ///     The maximum version of RSI we can load.
    /// </summary>
    public const uint MAXIMUM_RSI_VERSION = 1;

    internal const string RsicPngField = "robusttoolbox_rsic_meta";

    internal static RsiMetadata LoadRsiMetadata(string metadata)
    {
        var manifestJson = JsonSerializer.Deserialize<RsiJsonMetadata>(metadata, SerializerOptions);

        if (manifestJson == null)
            throw new RSILoadException("Manifest JSON failed to deserialize!");

        return LoadRsiMetadataCore(manifestJson);
    }

    internal static RsiMetadata LoadRsiMetadata(Stream manifestFile)
    {
        // Browser/WASM robustness: read the manifest fully into a string first (the engine mounts
        // content from an in-memory zip whose stream position/ownership has been observed to cause
        // truncated STJ reads on wasm), then deserialize from the string.
        // leaveOpen=true: callers (e.g. Robust.Packaging AssetPassPackRsis) reuse / re-seek the stream
        // after this call; a disposing StreamReader closed it -> ObjectDisposedException on desktop
        // client connect.
        using var reader = new StreamReader(manifestFile, EncodingHelpers.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        var manifest = reader.ReadToEnd();
        var manifestJson = JsonSerializer.Deserialize<RsiJsonMetadata>(manifest, SerializerOptions);

        if (manifestJson == null)
            throw new RSILoadException($"Manifest JSON failed to deserialize!");

        // Diagnostic (browser/WASM): intermittently a manifest deserializes to a DTO with null States
        // even though the input JSON contains a `states` array. Log what we actually read so this can
        // be pinned; harmless on desktop.
        if (manifestJson.States == null)
        {
            System.Console.WriteLine("[res] " +
                $"RSI manifest read {manifest.Length} chars but deserialized with null States; " +
                $"preview={manifest[..Math.Min(140, manifest.Length)].Replace('\n', ' ')}");
        }

        return LoadRsiMetadataCore(manifestJson);
    }

    private static RsiMetadata LoadRsiMetadataCore(RsiJsonMetadata manifestJson)
    {
        var size = manifestJson.Size;

        // Null-tolerance for a deserialized-but-unpopulated manifest (see the browser note above):
        // an absent/mid-flight `states` member becomes an empty set, never a null deref.
        if (manifestJson.States is not { } statesArray || statesArray.Length == 0)
            return new RsiMetadata(size, Array.Empty<StateMetadata>(), TextureLoadParameters.Default, manifestJson.MetaAtlas, manifestJson.Rsic);

        var states = new StateMetadata[statesArray.Length];

        for (var stateI = 0; stateI < statesArray.Length; stateI++)
        {
            var stateObject = statesArray[stateI];
            var stateName = stateObject.Name ?? $"state-{stateI}";
            int dirValue;

            if (stateObject.Directions is { } dirVal)
            {
                dirValue = dirVal;
                if (dirVal is not (1 or 4 or 8))
                {
                    throw new RSILoadException(
                        $"Invalid direction for state '{stateName}': {dirValue}. Expected 1, 4 or 8");
                }
            }
            else
            {
                dirValue = 1;
            }

            // We can ignore selectors and flags for now,
            // because they're not used yet!

            // Get the lists of delays.
            float[][] delays;
            if (stateObject.Delays != null)
            {
                delays = stateObject.Delays;

                if (delays.Length != dirValue)
                {
                    throw new RSILoadException(
                        $"Direction frames list count ({dirValue}) does not match amount of delays specified ({delays.Length}) for state '{stateName}'.");
                }

                for (var i = 0; i < delays.Length; i++)
                {
                    var delayList = delays[i];
                    if (delayList.Length == 0)
                    {
                        delays[i] = OneArray;
                    }
                }
            }
            else
            {
                delays = new float[dirValue][];
                // No delays specified, default to 1 frame per dir.
                for (var i = 0; i < dirValue; i++)
                {
                    delays[i] = OneArray;
                }
            }

            states[stateI] = new StateMetadata(stateName, dirValue, delays);
        }

        var textureParams = TextureLoadParameters.Default;
        if (manifestJson.Load is { } load)
        {
            textureParams = new TextureLoadParameters
            {
                SampleParameters = TextureSampleParameters.Default,
                Srgb = load.Srgb
            };
        }

        // Check for duplicate states
        for (var i = 0; i < states.Length; i++)
        {
            var stateId = states[i].StateId;

            for (int j = i + 1; j < states.Length; j++)
            {
                if (stateId == states[j].StateId)
                    throw new RSILoadException($"RSI has a duplicate stateId '{stateId}'.");
            }
        }

        return new RsiMetadata(size, states, textureParams, manifestJson.MetaAtlas, manifestJson.Rsic);
    }

    internal static int[] CalculateFrameCounts(RsiMetadata metadata)
    {
        var counts = new int[metadata.States.Length];

        for (var i = 0; i < metadata.States.Length; i++)
        {
            var state = metadata.States[i];
            counts[i] = state.Delays.Sum(delayList => delayList.Length);
        }

        return counts;
    }

    internal static Image<Rgba32>[] LoadImages(
        RsiMetadata metadata,
        ImageConfiguration configuration,
        Func<string, Stream> openStream)
    {
        var images = new Image<Rgba32>[metadata.States.Length];

        var decoderOptions = new DecoderOptions
        {
            Configuration = configuration,
        };

        var frameSize = metadata.Size;

        try
        {
            for (var i = 0; i < metadata.States.Length; i++)
            {
                var state = metadata.States[i];
                using var stream = openStream(state.StateId);

                var image = Image.Load<Rgba32>(decoderOptions, stream);
                images[i] = image;

                if (image.Width % frameSize.X != 0 || image.Height % frameSize.Y != 0)
                {
                    var regDims = $"{image.Width}x{image.Height}";
                    var iconDims = $"{frameSize.X}x{frameSize.Y}";
                    throw new RSILoadException($"State '{state.StateId}' image size ({regDims}) is not a multiple of the icon size ({iconDims}).");
                }
            }

            return images;
        }
        catch
        {
            foreach (var image in images)
            {
                // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
                image?.Dispose();
            }

            throw;
        }
    }

    internal static Image<Rgba32> GenerateAtlas(
        RsiMetadata metadata,
        int[] frameCounts,
        Image<Rgba32>[] images,
        ImageConfiguration configuration,
        out int dimX)
    {
        var frameSize = metadata.Size;

        // Poorly hacked in texture atlas support here.
        var totalFrameCount = frameCounts.Sum();

        // Generate atlas.
        var dimensionX = (int) MathF.Ceiling(MathF.Sqrt(totalFrameCount));
        var dimensionY = (int) MathF.Ceiling((float) totalFrameCount / dimensionX);

        dimX = dimensionX;

        var sheet = new Image<Rgba32>(configuration, dimensionX * frameSize.X, dimensionY * frameSize.Y);

        try
        {
            var sheetIndex = 0;
            for (var index = 0; index < frameCounts.Length; index++)
            {
                var frameCount = frameCounts[index];
                var image = images[index];

                // Blit all the frames over.
                for (var i = 0; i < frameCount; i++)
                {
                    var srcWidth = (image.Width / frameSize.X);
                    var srcColumn = i % srcWidth;
                    var srcRow = i / srcWidth;
                    var srcPos = (srcColumn * frameSize.X, srcRow * frameSize.Y);

                    var sheetColumn = (sheetIndex + i) % dimensionX;
                    var sheetRow = (sheetIndex + i) / dimensionX;
                    var sheetPos = (sheetColumn * frameSize.X, sheetRow * frameSize.Y);

                    var srcBox = UIBox2i.FromDimensions(srcPos, frameSize);

                    ImageOps.Blit(image, srcBox, sheet, sheetPos);
                }

                sheetIndex += frameCount;
            }
        }
        catch
        {
            sheet.Dispose();
            throw;
        }

        return sheet;
    }

    public static void Warmup()
    {
        // Just a random RSI I pulled from SS14.
        const string warmupJson = @"{""version"":1,""license"":""CC-BY-SA-3.0"",""copyright"":""Space Wizards Federation"",""size"":{""x"":32,""y"":32},""states"":[{""name"":""mono""}]}";
        JsonSerializer.Deserialize<RsiJsonMetadata>(warmupJson, SerializerOptions);
    }

    // NOTE (browser/WASM): this is a normal class with an explicit constructor, not a C# 12
    // primary-constructor class. The AOT (pre-IL) wasm compiler intermittently mis-links the
    // compiler-generated backing fields of primary-constructor classes: an instance constructed with
    // a valid `states` array would later read `States` as null (observed as an RSI failing to load
    // with "RSI ... has no states (-1)" and an NRE in LoadPostTexture, on a different RSI every
    // boot). An explicit constructor assigns the same fields through a normal ctor, avoiding that
    // codegen path entirely.
    internal sealed class RsiMetadata
    {
        public readonly Vector2i Size;
        public readonly StateMetadata[] States;
        public readonly TextureLoadParameters LoadParameters;
        public readonly bool MetaAtlas;
        public readonly bool Rsic;

        public RsiMetadata(Vector2i size, StateMetadata[] states, TextureLoadParameters loadParameters, bool metaAtlas, bool rsic)
        {
            Size = size;
            States = states;
            LoadParameters = loadParameters;
            MetaAtlas = metaAtlas;
            Rsic = rsic;
        }
    }

    internal sealed class StateMetadata
    {
        public readonly string StateId;
        public readonly int DirCount;
        public readonly float[][] Delays;

        public StateMetadata(string stateId, int dirCount, float[][] delays)
        {
            StateId = stateId;
            DirCount = dirCount;

            Delays = delays;

            DebugTools.Assert(delays.Length == DirCount);
        }
    }

    // To be directly deserialized.
    // NOTE (browser/WASM): these are plain classes with public setters + parameterless ctors, not
    // positional records. System.Text.Json's parameterized-constructor binding for positional records
    // (reflection over the canonical ctor) has been observed to intermittently produce null
    // `States` on the mono-wasm runtime (a manifest with a valid `states` array deserialized to a
    // DTO whose States member was null, bricking that RSI's load). Setter-based deserialization is
    // the robust, trimming/AOT-friendly path.
    [UsedImplicitly]
    private sealed class RsiJsonMetadata
    {
        public Vector2i Size { get; set; }
        public StateJsonMetadata[]? States { get; set; }
        public RsiJsonLoad? Load { get; set; }
        public bool MetaAtlas { get; set; } = true;
        public bool Rsic { get; set; } = true;
    }

    [UsedImplicitly]
    private sealed class StateJsonMetadata
    {
        public string? Name { get; set; }
        public int? Directions { get; set; }
        public float[][]? Delays { get; set; }
    }

    [UsedImplicitly]
    private sealed class RsiJsonLoad
    {
        public bool Srgb { get; set; } = true;
    }
}

[Serializable]
[Virtual]
public class RSILoadException : Exception
{
    public RSILoadException()
    {
    }

    public RSILoadException(string message) : base(message)
    {
    }

    public RSILoadException(string message, Exception inner) : base(message, inner)
    {
    }
}
