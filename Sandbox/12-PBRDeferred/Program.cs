using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using Alco;
using Alco.Engine;
using Alco.Graphics;
using Alco.World3D;

if (args.Length == 0)
{
    string? envArgs = Environment.GetEnvironmentVariable("WORLD3D_SANDBOX_ARGS")
        ?? Environment.GetEnvironmentVariable("ALCO_PBR_ARGS");
    if (!string.IsNullOrWhiteSpace(envArgs))
        args = envArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

if (!SandboxOptions.TryParse(args, out SandboxOptions options, out string? error))
{
    Log.Error(error);
    Console.WriteLine(SandboxOptions.Usage);
    return 2;
}
if (options.Help)
{
    Console.WriteLine(SandboxOptions.Usage);
    return 0;
}

if (!options.TryResolveBistro(out string? bistroDirectory, out error) || !options.TryGetCamera(out World3DCamera camera, out error))
{
    Log.Error(error);
    return 2;
}

var setting = new GameEngineSetting
{
    StopWhenError = true,
    View = new ViewSetting((int)options.Width, (int)options.Height, "World3D | PBR Deferred"),
    Platform = options.Headless || options.Backend == GraphicsBackend.NoGPU ? new ConsolePlatform() : null,
    Audio = AudioSetting.NoAudio,
    Graphics = GraphicsSetting.Default with
    {
        Backend = options.Backend,
        BufferHeapByteCount = 192ul * 1024 * 1024,
        TextureHeapByteCount = 256ul * 1024 * 1024,
    },
};
try
{
    int exitCode;
    var game = new Game(setting, options, bistroDirectory, camera);
    try
    {
        game.Run();
    }
    finally
    {
        game.Dispose();
    }
    exitCode = game.ExitCode;
    AllocationTracker.CheckAllocated();
    return exitCode;
}
catch (Exception ex)
{
    Log.Error("[World3D sandbox] ", ex);
    return 1;
}

/// <summary>Point-light modes for the large-world night comparison.</summary>
internal enum LocalLightMode
{
    Off,
    Direct,
    DirectWithShadows,
}

/// <summary>Selects the diffuse GI sources used by the sandbox.</summary>
internal enum SsrtgiMode { Off, Hybrid, Only }

/// <summary>Deterministic startup and capture options for the World3D sandbox.</summary>
internal sealed record SandboxOptions
{
    private const string ProjectFolder = "12-PBRDeferred";
    private const int DefaultFrames = 3;

    /// <summary>Shortest screen ray accepted by the renderer, in meters.</summary>
    public const float MinSsrtgiDistance = 0.05f;
    /// <summary>Longest screen ray accepted by the renderer, in meters.</summary>
    public const float MaxSsrtgiDistance = 32f;

    /// <summary>Gets the supported command-line switches.</summary>
    public const string Usage = "12-PBRDeferred [--backend=Auto] [--pipeline=raster|tracer|auto] [--interior | --procedural | --motion-demo | --large-world] " +
        "[--large-world-offset=X,Y,Z] [--streaming-radius=N] " +
        "[--asset-root=<parent of Bistro>] [--require-bistro] [--bistro-legacy-metallic] [--software-bc] " +
        "[--no-gi] [--gi-trace=full|half] [--ssrtgi=off|hybrid|only] [--restir-gi=on|off] [--ssrtgi-reference] [--ssrtgi-range=M] [--ssrtgi-work] " +
        "[--no-clouds] [--no-vollight] [--no-ssr] [--no-forward] [--no-auto-exposure] [--rsm=on|off] " +
        "[--gi-debug=<view|0..15>] [--bootstrap-gi] [--fly-stress] [--point-lights | --no-point-lights] [--gpu-timings | --no-gpu-timings] " +
        "[--pos=x,y,z] [--look=x,y,z] [--size=1280x720] [--headless] [--frames=N] [--warmup-frames=N] [--capture=<path.png>]\n" +
        "Bistro loads the exterior and interior together. --interior starts the camera indoors. --large-world launches the 8 km streaming stress city.\n" +
        "--motion-demo animates a box in the procedural scene and displays signed motion vectors.\n" +
        "Hybrid traces voxels for unresolved directions. Only shows screen-space bounce and occluded environment light without voxels or RSM.\n" +
        "--ssrtgi-reference traces 8 directions instead of 4; --ssrtgi-range=M sets ray length (0.05..32 m, default 32). --gi-debug=SsrtgiCoverage or 15 shows screen weight.\n" +
        "--ssrtgi-work reports actual trace and voxel-cone counts for the final submitted frame, independently of the debug view. Leave it off for normal GPU timings.\n" +
        "For A/B use the same --pos, --look, --gi-trace, --frames and --warmup-frames. Headless uses a fixed 1/60 s step.\n" +
        "--gpu-timings reports headless whole-graph GPU p95 separately from the timed-pass sum, DeferredDirect, DeferredLighting, RasterGi.Trace, Demosaic and half-rate Upsample.\n" +
        "Bistro enables its hand-placed fixture lights by default. --point-lights enables demo lights in the procedural scene.\n" +
        "Night comparison (requires --large-world): --local-lights=off|direct|direct+shadow\n" +
        "  Use the same --fly-stress --frames=N, --warmup-frames=N (default 1), and settings in all three runs.\n" +
        "  Night modes request GPU timings by default. Population options apply to the lit modes.\n" +
        "  --lights-per-sector=N (default 96, 0..256)  --offscreen-lights=N (default 65536, 0..131072)\n" +
        "  --light-view-limit=N (0..4096)  --wide-light-limit=N (0..4096)  --light-view-depth=M (1..4096 meters)\n" +
        "  --point-shadow-faces=N (0..432)  --point-shadow-texels=N (0..524288)";

    /// <summary>Gets the requested graphics backend, Auto by default.</summary>
    public GraphicsBackend Backend { get; private init; } = GraphicsBackend.Auto;
    /// <summary>Gets the initial World3D lighting pipeline, Raster by default.</summary>
    public World3DLightingPipelineKind LightingPipeline { get; private init; } = World3DLightingPipelineKind.Raster;
    /// <summary>Gets whether the default camera starts inside the Bistro.</summary>
    public bool Interior { get; private init; }
    /// <summary>Gets whether to use the explicit synthetic scene.</summary>
    public bool Procedural { get; private init; }
    /// <summary>Gets whether to animate a procedural box and display motion vectors by default.</summary>
    public bool MotionDemo { get; private init; }
    /// <summary>Gets whether to launch the 8 km streamed open-world stress scene.</summary>
    public bool LargeWorld { get; private init; }
    /// <summary>Gets the double-precision center coordinate of the large-world stress grid.</summary>
    public World3DPosition LargeWorldOffset { get; private init; } = new(120_000.0, -80_000.0, 0.0);
    /// <summary>Gets the active sector ring radius around the camera in <see cref="LargeWorld"/> mode.</summary>
    public int StreamingRadius { get; private init; } = 3;
    /// <summary>Gets whether the real Bistro import and its first deferred draw are required.</summary>
    public bool RequireBistro { get; private init; }
    /// <summary>Gets whether to compare Bistro's legacy implicit dielectric factor.</summary>
    public bool LegacyMetallic { get; private init; }
    /// <summary>Gets whether to force bounded software BC decoding even on capable devices.</summary>
    public bool SoftwareBc { get; private init; }
    /// <summary>Gets whether RasterGI is enabled.</summary>
    public bool GiEnabled { get; private init; } = true;
    /// <summary>Gets the half-resolution RasterGI trace override, or null to use the engine default.</summary>
    public bool? HalfResolutionTrace { get; private init; }
    /// <summary>Gets the screen-space GI mode override, or null to use the engine default.</summary>
    public SsrtgiMode? Ssrtgi { get; private init; }
    /// <summary>Gets an explicit Screen-Space ReSTIR GI override for Tracer direct mode, or null for the default.</summary>
    public bool? RestirGiEnabled { get; private init; }
    /// <summary>Gets whether to request the eight-direction screen trace.</summary>
    public bool SsrtgiReference { get; private init; }
    /// <summary>Gets whether to collect and report final-frame RasterGI trace work.</summary>
    public bool SsrtgiWork { get; private init; }
    /// <summary>Gets the optional maximum screen-ray distance in meters.</summary>
    public float? SsrtgiRange { get; private init; }
    /// <summary>Gets whether volumetric clouds are enabled.</summary>
    public bool CloudsEnabled { get; private init; } = true;
    /// <summary>Gets whether shadowed volumetric light is enabled.</summary>
    public bool VolLightEnabled { get; private init; } = true;
    /// <summary>Gets whether Hi-Z screen-space reflections are enabled.</summary>
    public bool SsrEnabled { get; private init; } = true;
    /// <summary>Gets whether GPU-driven transparent and glass forward rendering is enabled.</summary>
    public bool ForwardEnabled { get; private init; } = true;
    /// <summary>Gets whether histogram automatic exposure is enabled.</summary>
    public bool AutoExposureEnabled { get; private init; } = true;
    /// <summary>Gets an explicit RSM override when specified.</summary>
    public bool? RsmEnabled { get; private init; }
    /// <summary>Gets the requested deferred lighting debug visualization.</summary>
    public World3DLightingDebugView GiDebugView { get; private init; }
    /// <summary>Gets whether cascade resets bootstrap the full static brick budget in one frame.</summary>
    public bool BootstrapGi { get; private init; }
    /// <summary>Gets whether to execute the automated high-speed camera fly stress test.</summary>
    public bool FlyStress { get; private init; }
    /// <summary>Gets an optional constant camera translation velocity (m/s) applied per fixed frame.</summary>
    public Vector3? PanVelocity { get; private init; }
    /// <summary>Gets an optional constant camera yaw velocity (degrees/s) around world +Z per fixed frame.</summary>
    public float? YawVelocityDegrees { get; private init; }
    /// <summary>Gets whether to enable Bistro fixture lights or the procedural demo lights.</summary>
    public bool PointLightsEnabled => !LargeWorld && (PointLightsOverride ?? !Procedural);
    /// <summary>Gets the requested night comparison mode, or null for the standard scene.</summary>
    public LocalLightMode? LocalLightsMode { get; private init; }
    /// <summary>Gets the number of point lights created per streamed sector when enabled.</summary>
    public int LightsPerSector { get; private init; } = 96;
    /// <summary>Gets the number of point lights kept resident outside the city when enabled.</summary>
    public int OffscreenLights { get; private init; } = 65_536;
    /// <summary>Gets an optional override for the per-view local light budget.</summary>
    public int? LightViewLimit { get; private init; }
    /// <summary>Gets an optional override for the wide local light budget.</summary>
    public int? WideLightLimit { get; private init; }
    /// <summary>Gets an optional maximum view-space depth for local lights, in meters.</summary>
    public float? LightViewDepth { get; private init; }
    /// <summary>Gets an optional override for the point-shadow face update budget.</summary>
    public int? PointShadowFaces { get; private init; }
    /// <summary>Gets an optional override for the point-shadow texel update budget.</summary>
    public int? PointShadowTexels { get; private init; }
    /// <summary>Gets whether to request render-graph profiling.</summary>
    public bool ProfileGpu => GpuTimings ?? LocalLightsMode.HasValue;
    /// <summary>Gets the number of ready frames excluded from timing summaries.</summary>
    public int WarmupFrames { get; private init; } = 1;
    /// <summary>Gets whether to render into an offscreen GPU target.</summary>
    public bool Headless { get; private init; }
    /// <summary>Gets whether to print usage and exit without initializing the engine.</summary>
    public bool Help { get; private init; }
    /// <summary>Gets the requested initial viewport width.</summary>
    public uint Width { get; private init; } = 1280;
    /// <summary>Gets the requested initial viewport height.</summary>
    public uint Height { get; private init; } = 720;
    /// <summary>Gets the number of ready frames to submit before stopping, if finite.</summary>
    public int? Frames { get; private init; }
    /// <summary>Gets the path for a PNG of the final submitted offscreen frame.</summary>
    public string? CapturePath { get; private init; }

    private string? AssetRoot { get; init; }
    private bool? PointLightsOverride { get; init; }
    private bool? GpuTimings { get; init; }
    private Vector3? Position { get; init; }
    private Vector3? Look { get; init; }

    /// <summary>Parses and validates sandbox options without opening any assets or GPU resources.</summary>
    public static bool TryParse(string[] args, out SandboxOptions options, [NotNullWhen(false)] out string? error)
    {
        options = new SandboxOptions();
        error = null;
        bool hasLocalLightOverride = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            int equals = arg.IndexOf('=');
            string key = (equals < 0 ? arg : arg[..equals]).ToLowerInvariant();
            string value = equals < 0 ? "" : arg[(equals + 1)..];
            if (equals < 0 && key == "--asset-root" && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                value = args[++i];

            switch (key)
            {
                case "--help" or "-h" when equals < 0: options = options with { Help = true }; break;
                case "--interior" when equals < 0: options = options with { Interior = true }; break;
                case "--procedural" when equals < 0: options = options with { Procedural = true }; break;
                case "--motion-demo" when equals < 0: options = options with { Procedural = true, MotionDemo = true }; break;
                case "--large-world" when equals < 0: options = options with { LargeWorld = true }; break;
                case "--large-world-offset" when TryParseDoubleVector(value, out World3DPosition worldOffset):
                    options = options with { LargeWorldOffset = worldOffset };
                    break;
                case "--streaming-radius" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int rad) && rad is >= 1 and <= 8:
                    options = options with { StreamingRadius = rad };
                    break;
                case "--require-bistro" when equals < 0: options = options with { RequireBistro = true }; break;
                case "--bistro-legacy-metallic" when equals < 0: options = options with { LegacyMetallic = true }; break;
                case "--software-bc" when equals < 0: options = options with { SoftwareBc = true }; break;
                case "--headless" when equals < 0: options = options with { Headless = true }; break;
                case "--no-gi" when equals < 0: options = options with { GiEnabled = false }; break;
                case "--gi-trace" when value.Equals("full", StringComparison.OrdinalIgnoreCase):
                    options = options with { HalfResolutionTrace = false };
                    break;
                case "--gi-trace" when value.Equals("half", StringComparison.OrdinalIgnoreCase):
                    options = options with { HalfResolutionTrace = true };
                    break;
                case "--ssrtgi" when value.Equals("off", StringComparison.OrdinalIgnoreCase): options = options with { Ssrtgi = SsrtgiMode.Off }; break;
                case "--ssrtgi" when value.Equals("hybrid", StringComparison.OrdinalIgnoreCase): options = options with { Ssrtgi = SsrtgiMode.Hybrid }; break;
                case "--ssrtgi" when value.Equals("only", StringComparison.OrdinalIgnoreCase): options = options with { Ssrtgi = SsrtgiMode.Only }; break;
                case "--restir-gi" when value.Equals("on", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase):
                    options = options with { RestirGiEnabled = true };
                    break;
                case "--restir-gi" when value.Equals("off", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase):
                    options = options with { RestirGiEnabled = false };
                    break;
                case "--ssrtgi-reference" when equals < 0: options = options with { SsrtgiReference = true }; break;
                case "--ssrtgi-work" when equals < 0: options = options with { SsrtgiWork = true }; break;
                case "--ssrtgi-range" when float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float range) &&
                    range is >= MinSsrtgiDistance and <= MaxSsrtgiDistance:
                    options = options with { SsrtgiRange = range };
                    break;
                case "--no-clouds" when equals < 0: options = options with { CloudsEnabled = false }; break;
                case "--no-vollight" when equals < 0: options = options with { VolLightEnabled = false }; break;
                case "--no-ssr" when equals < 0: options = options with { SsrEnabled = false }; break;
                case "--no-forward" when equals < 0: options = options with { ForwardEnabled = false }; break;
                case "--no-auto-exposure" when equals < 0: options = options with { AutoExposureEnabled = false }; break;
                case "--bootstrap-gi" when equals < 0: options = options with { BootstrapGi = true }; break;
                case "--fly-stress" when equals < 0: options = options with { FlyStress = true, Headless = true }; break;
                case "--point-lights" when equals < 0: options = options with { PointLightsOverride = true }; break;
                case "--no-point-lights" when equals < 0: options = options with { PointLightsOverride = false }; break;
                case "--gpu-timings" when equals < 0: options = options with { GpuTimings = true }; break;
                case "--no-gpu-timings" when equals < 0: options = options with { GpuTimings = false }; break;
                case "--local-lights" when TryParseLocalLightMode(value, out LocalLightMode mode):
                    options = options with { LocalLightsMode = mode };
                    break;
                case "--lights-per-sector" when TryParseInt(value, 256, out int lightsPerSector):
                    options = options with { LightsPerSector = lightsPerSector };
                    hasLocalLightOverride = true;
                    break;
                case "--offscreen-lights" when TryParseInt(value, 131_072, out int offscreenLights):
                    options = options with { OffscreenLights = offscreenLights };
                    hasLocalLightOverride = true;
                    break;
                case "--light-view-limit" when TryParseInt(value, 4096, out int viewLimit):
                    options = options with { LightViewLimit = viewLimit };
                    hasLocalLightOverride = true;
                    break;
                case "--wide-light-limit" when TryParseInt(value, 4096, out int wideLimit):
                    options = options with { WideLightLimit = wideLimit };
                    hasLocalLightOverride = true;
                    break;
                case "--light-view-depth" when float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float viewDepth) &&
                    viewDepth is >= 1f and <= 4096f:
                    options = options with { LightViewDepth = viewDepth };
                    hasLocalLightOverride = true;
                    break;
                case "--point-shadow-faces" when TryParseInt(value, 432, out int shadowFaces):
                    options = options with { PointShadowFaces = shadowFaces };
                    hasLocalLightOverride = true;
                    break;
                case "--point-shadow-texels" when TryParseInt(value, 524_288, out int shadowTexels):
                    options = options with { PointShadowTexels = shadowTexels };
                    hasLocalLightOverride = true;
                    break;
                case "--warmup-frames" when TryParseInt(value, int.MaxValue, out int warmupFrames):
                    options = options with { WarmupFrames = warmupFrames };
                    break;
                case "--rsm" when value.Equals("on", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase):
                    options = options with { RsmEnabled = true };
                    break;
                case "--rsm" when value.Equals("off", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase):
                    options = options with { RsmEnabled = false };
                    break;
                case "--gi-debug" when TryParseDebugView(value, out World3DLightingDebugView dbg):
                    options = options with { GiDebugView = dbg };
                    break;
                case "--backend" when Enum.TryParse(value, true, out GraphicsBackend backend) && Enum.IsDefined(backend):
                    options = options with { Backend = backend };
                    break;
                case "--pipeline" when Enum.TryParse(value, true, out World3DLightingPipelineKind pipelineKind) && Enum.IsDefined(pipelineKind):
                    options = options with { LightingPipeline = pipelineKind };
                    break;
                case "--asset-root" when TryGetFullPath(value, out string? assetRoot):
                    options = options with { AssetRoot = assetRoot };
                    break;
                case "--capture" or "--screenshot" when TryGetFullPath(value, out string? capture) &&
                    Path.GetExtension(capture).Equals(".png", StringComparison.OrdinalIgnoreCase):
                    options = options with { CapturePath = capture, Headless = true };
                    break;
                case "--frames" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int frames) && frames > 0:
                    options = options with { Frames = frames };
                    break;
                case "--size" when TryParseSize(value, out uint width, out uint height):
                    options = options with { Width = width, Height = height };
                    break;
                case "--pos" when TryParseVector(value, out Vector3 position): options = options with { Position = position }; break;
                case "--look" when TryParseVector(value, out Vector3 look): options = options with { Look = look }; break;
                case "--pan-vel" when TryParseVector(value, out Vector3 panVel): options = options with { PanVelocity = panVel }; break;
                case "--yaw-vel" when float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float yawVel) && float.IsFinite(yawVel):
                    options = options with { YawVelocityDegrees = yawVel };
                    break;
                default:
                    error = $"Unknown or invalid option '{arg}'.";
                    return false;
            }
        }

        if (options.Procedural && (options.LargeWorld || options.RequireBistro || options.Interior || options.LegacyMetallic || options.AssetRoot != null))
        {
            error = "--procedural cannot be combined with --large-world or Bistro options.";
            return false;
        }
        if (options.LargeWorld && (options.RequireBistro || options.Interior || options.LegacyMetallic || options.AssetRoot != null))
        {
            error = "--large-world cannot be combined with Bistro scene or validation options.";
            return false;
        }
        if (options.LocalLightsMode.HasValue && (!options.LargeWorld || options.PointLightsOverride.HasValue))
        {
            error = "--local-lights requires --large-world and cannot be combined with --point-lights or --no-point-lights.";
            return false;
        }
        if (hasLocalLightOverride && !options.LocalLightsMode.HasValue)
        {
            error = "Local-light budgets and population options require --local-lights=off|direct|direct+shadow.";
            return false;
        }
        if (options.Backend == GraphicsBackend.NoGPU && (options.RequireBistro || options.CapturePath != null))
        {
            error = "--require-bistro and --capture require a real graphics backend.";
            return false;
        }
        if (options.LightingPipeline == World3DLightingPipelineKind.Tracer &&
            options.Backend is GraphicsBackend.NoGPU or GraphicsBackend.VulkanCompact)
        {
            error = "--pipeline=tracer requires a backend supporting InlineRayQuery (--backend=Auto, Dx12, Vulkan, or Metal).";
            return false;
        }
        if (options.FlyStress && options.Frames == null)
            options = options with { Frames = 180 };
        if ((options.Headless || options.Backend == GraphicsBackend.NoGPU) && options.Frames == null)
            options = options with { Frames = DefaultFrames };
        if (options.Frames is int frameCount && options.WarmupFrames >= frameCount)
            options = options with { WarmupFrames = frameCount - 1 };
        return true;
    }

    private static bool TryParseLocalLightMode(string value, out LocalLightMode mode)
    {
        switch (value.ToLowerInvariant())
        {
            case "off": mode = LocalLightMode.Off; return true;
            case "direct": mode = LocalLightMode.Direct; return true;
            case "direct+shadow": mode = LocalLightMode.DirectWithShadows; return true;
            default: mode = default; return false;
        }
    }

    private static bool TryParseInt(string value, int max, out int result) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) && result >= 0 && result <= max;

    private static bool TryParseDebugView(string value, out World3DLightingDebugView view)
    {
        view = World3DLightingDebugView.None;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
            Enum.IsDefined((World3DLightingDebugView)num))
        {
            view = (World3DLightingDebugView)num;
            return true;
        }
        return Enum.TryParse(value, ignoreCase: true, out view) && Enum.IsDefined(view);
    }

    /// <summary>Resolves the directory containing both Bistro glTF files, unless procedural or large-world was requested.</summary>
    public bool TryResolveBistro(out string? directory, [NotNullWhen(false)] out string? error)
    {
        directory = null;
        error = null;
        if (Procedural || LargeWorld)
            return true;
        string packaged = Path.Combine(AppContext.BaseDirectory, "Assets");
        string root = AssetRoot ?? FindSourceAssets(AppContext.BaseDirectory) ??
            (Directory.Exists(Path.Combine(packaged, "Bistro")) ? packaged : FindSourceAssets(Environment.CurrentDirectory) ?? packaged);
        string bistro = Path.Combine(root, "Bistro");
        foreach (string filename in BistroImporter.SceneFiles)
        {
            string path = Path.Combine(bistro, filename);
            if (!File.Exists(path))
            {
                error = $"Bistro scene not found at '{path}'. Use --asset-root=<parent of Bistro> or explicitly select --procedural.";
                return false;
            }
        }
        directory = bistro;
        return true;
    }

    /// <summary>Creates the startup World3D camera from the default pose and any command-line overrides.</summary>
    public bool TryGetCamera(out World3DCamera camera, [NotNullWhen(false)] out string? error)
    {
        World3DPosition eyePos;
        World3DPosition lookPos;
        if (LargeWorld)
        {
            eyePos = new World3DPosition(LargeWorldOffset.X - 65.0, LargeWorldOffset.Y - 45.0, LargeWorldOffset.Z + 48.0);
            lookPos = new World3DPosition(LargeWorldOffset.X + 45.0, LargeWorldOffset.Y + 35.0, LargeWorldOffset.Z + 18.0);
        }
        else
        {
            (Vector3 eye, Vector3 target) = Procedural ? (new Vector3(8, 10, 6), new Vector3(0, 0, 0.7f)) : Interior
                ? (new Vector3(7.8f, 5.4f, 2.1f), new Vector3(0.3f, 6.2f, 1.85f))
                : (new Vector3(-9, -4, 3.5f), new Vector3(-0.3f, 4.3f, 3));
            eyePos = new World3DPosition(eye.X, eye.Y, eye.Z);
            lookPos = new World3DPosition(target.X, target.Y, target.Z);
        }

        if (Position is Vector3 posOverride)
            eyePos = LargeWorld ? new World3DPosition(LargeWorldOffset.X + posOverride.X, LargeWorldOffset.Y + posOverride.Y, LargeWorldOffset.Z + posOverride.Z) : new World3DPosition(posOverride.X, posOverride.Y, posOverride.Z);
        if (Look is Vector3 lookOverride)
            lookPos = LargeWorld ? new World3DPosition(LargeWorldOffset.X + lookOverride.X, LargeWorldOffset.Y + lookOverride.Y, LargeWorldOffset.Z + lookOverride.Z) : new World3DPosition(lookOverride.X, lookOverride.Y, lookOverride.Z);

        Vector3 direction = new((float)(lookPos.X - eyePos.X), (float)(lookPos.Y - eyePos.Y), (float)(lookPos.Z - eyePos.Z));
        float length = direction.LengthSquared();
        camera = default;
        error = null;
        if (!float.IsFinite(length) || length <= 1e-12f)
        {
            error = "The camera position and look target must be finite and distinct.";
            return false;
        }
        Vector3 forward = direction / MathF.Sqrt(length);
        Vector3 worldUp = MathF.Abs(forward.Z) < 0.9999f ? Vector3.UnitZ : Vector3.UnitY;
        Vector3 right = Vector3.Normalize(Vector3.Cross(worldUp, forward));
        Vector3 up = Vector3.Cross(forward, right);
        Quaternion rotation = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            forward.X, forward.Y, forward.Z, 0, right.X, right.Y, right.Z, 0, up.X, up.Y, up.Z, 0, 0, 0, 0, 1));
        camera = new World3DCamera(eyePos, rotation, 0.83f, LargeWorld ? 0.2f : 0.1f);
        if (!World3DView.TryCreate(camera, new Extent2D(Width, Height), null, out _))
        {
            error = "The camera lies outside the supported World3D coordinate range.";
            return false;
        }
        return true;
    }

    private static string? FindSourceAssets(string start)
    {
        for (DirectoryInfo? directory = new(start); directory != null; directory = directory.Parent)
        {
            string direct = directory.FullName;
            if (IsSourceProject(direct))
                return Path.Combine(direct, "Assets");
            string sandbox = Path.Combine(direct, "Sandbox", ProjectFolder);
            if (IsSourceProject(sandbox))
                return Path.Combine(sandbox, "Assets");
            string engine = Path.Combine(direct, "Alco", "Sandbox", ProjectFolder);
            if (IsSourceProject(engine))
                return Path.Combine(engine, "Assets");
        }
        return null;
    }

    private static bool IsSourceProject(string path) => File.Exists(Path.Combine(path, ProjectFolder + ".csproj"));

    private static bool TryGetFullPath(string value, [NotNullWhen(true)] out string? path)
    {
        path = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            path = Path.GetFullPath(value);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryParseSize(string value, out uint width, out uint height)
    {
        width = height = 0;
        int separator = value.IndexOf('x', StringComparison.OrdinalIgnoreCase);
        return separator > 0 && uint.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out width) &&
            uint.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out height) &&
            width is >= 64 and <= 3840 && height is >= 64 and <= 2160;
    }

    private static bool TryParseVector(string value, out Vector3 result)
    {
        result = default;
        string[] parts = value.Split(',');
        if (parts.Length != 3 || !Parse(parts[0], out float x) || !Parse(parts[1], out float y) || !Parse(parts[2], out float z))
            return false;
        result = new Vector3(x, y, z);
        return true;

        static bool Parse(string part, out float component) =>
            float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out component) && float.IsFinite(component);
    }

    private static bool TryParseDoubleVector(string value, out World3DPosition result)
    {
        result = default;
        string[] parts = value.Split(',');
        if (parts.Length != 3 || !Parse(parts[0], out double x) || !Parse(parts[1], out double y) || !Parse(parts[2], out double z))
            return false;
        result = new World3DPosition(x, y, z);
        return World3DSceneCoordinates.TrySplitPosition(result, out _, out _);

        static bool Parse(string part, out double component) =>
            double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out component) && double.IsFinite(component);
    }
}
