using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Alco;
using Alco.Engine;
using Alco.Graphics;
using Alco.Rendering;

/// <summary>Sandbox demonstrating SVG rasterization and rendering at multiple sizes.</summary>
public class Game : GameEngine
{
    private const float ViewWidth = 1280;
    private const float ViewHeight = 720;
    private static readonly uint[] RasterSizes = { 48, 128, 384 };

    private readonly string? _screenshotPath;
    private readonly int _screenshotFrames;

    private readonly Camera2D _camera;
    private readonly Font _font;
    private readonly RenderContext _renderContext;
    private readonly SpriteBatch2D _spriteBatch;
    private readonly SvgRenderer _svgRenderer;

    private readonly SvgRasterizeData _gradientCardData;
    private readonly SvgRasterizeData _strokeShowcaseData;
    private readonly SvgRasterizeData _donutData;
    private readonly SvgRasterizeData _overlapData;
    private readonly SvgRasterizeData _spinnerData;
    private readonly SvgRasterizeData _clockSmallData;
    private readonly SvgRasterizeData _clockLargeData;

    private Texture? _gradientCard;
    private Texture? _strokeShowcase;
    private Texture? _donut;
    private Texture? _overlap;
    private Texture? _spinner;
    private Texture? _clockSmall;
    private Texture? _clockLarge;
    private bool _demoNeedsRasterize = true;

    private readonly List<(string Name, string Svg)> _artwork = [];
    private Texture?[] _artworkTextures = [];
    private bool _artworkNeedsRasterize = true;
    private int _rasterSizeIndex = 1;
    private double _lastRasterizeMs;
    private float _time;
    private int _frameCount;
    private Task<RenderCaptureResult>? _screenshotRequest;
    private bool _screenshotSaved;
    private readonly SwapchainCaptureSystem? _swapchainCapture;

    /// <summary>Initializes the SVG artwork, renderers, and optional screenshot mode.</summary>
    /// <param name="setting">Engine settings for the game instance.</param>
    /// <param name="args">Command-line arguments, including optional screenshot options.</param>
    public Game(GameEngineSetting setting, string[] args) : base(setting)
    {
        _screenshotPath = GetArgValue(args, "--screenshot=");
        _screenshotFrames = int.TryParse(GetArgValue(args, "--frames="), out int frames) ? frames : 60;
        if (_screenshotPath != null)
        {
            _swapchainCapture = SwapchainCapture;
        }

        _camera = new Camera2D
        {
            Size = new Vector2(ViewWidth, ViewHeight),
            Near = -100f,
            Far = 100f,
        };

        _font = BuiltInAssets.Font_Default;
        _renderContext = new RenderContext(RenderingSystem, frameDataByteCount: 512 * 1024);
        _spriteBatch = new SpriteBatch2D(RenderingSystem, GlyphCache);
        _svgRenderer = new SvgRenderer(RenderingSystem);

        _gradientCardData = BuildSvgData(GradientCardSvg, 128, 128);
        _strokeShowcaseData = BuildSvgData(StrokeShowcaseSvg, 128, 128);
        _donutData = BuildSvgData(DonutSvg, 128, 128);
        _overlapData = BuildSvgData(OverlapSvg, 128, 128);
        _spinnerData = BuildSvgData(SpinnerSvg, 128, 128);
        _clockSmallData = BuildSvgData(File.ReadAllText(AssetPath("Clock.svg")), 48, 48);
        _clockLargeData = BuildSvgData(File.ReadAllText(AssetPath("Clock.svg")), 384, 384);

        string svgDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Svg");
        foreach (string file in Directory.GetFiles(svgDir, "*.svg").Order())
        {
            _artwork.Add((Path.GetFileNameWithoutExtension(file), File.ReadAllText(file)));
        }
        _artworkTextures = new Texture?[_artwork.Count];
    }

    private string AssetPath(string file) => Path.Combine(AppContext.BaseDirectory, "Assets", "Svg", file);

    private static SvgRasterizeData BuildSvgData(string svg, uint width, uint height)
    {
        if (!SvgRenderer.TryParseAndBuild(svg, width, height, out SvgRasterizeData data))
        {
            throw new InvalidOperationException($"Failed to parse SVG payload ({width}x{height}).");
        }
        return data;
    }

    private void RasterizeDemoTextures(RenderContext context)
    {
        _gradientCard = _svgRenderer.Rasterize(context, in _gradientCardData);
        _strokeShowcase = _svgRenderer.Rasterize(context, in _strokeShowcaseData);
        _donut = _svgRenderer.Rasterize(context, in _donutData);
        _overlap = _svgRenderer.Rasterize(context, in _overlapData);
        _spinner = _svgRenderer.Rasterize(context, in _spinnerData);
        _clockSmall = _svgRenderer.Rasterize(context, in _clockSmallData);
        _clockLarge = _svgRenderer.Rasterize(context, in _clockLargeData);
        _demoNeedsRasterize = false;
    }

    private void RasterizeArtwork(RenderContext context)
    {
        foreach (Texture? texture in _artworkTextures)
        {
            texture?.Dispose();
        }

        uint size = RasterSizes[_rasterSizeIndex];
        Stopwatch stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < _artwork.Count; i++)
        {
            SvgRasterizeData data = BuildSvgData(_artwork[i].Svg, size, size);
            _artworkTextures[i] = _svgRenderer.Rasterize(context, in data);
        }
        stopwatch.Stop();
        _lastRasterizeMs = stopwatch.Elapsed.TotalMilliseconds / Math.Max(1, _artwork.Count);
        _artworkNeedsRasterize = false;
        Console.WriteLine($"Rasterized {_artwork.Count} icons at {size}px in {stopwatch.Elapsed.TotalMilliseconds:F1} ms total");
    }

    /// <inheritdoc />
    protected override void OnUpdate(float delta)
    {
        if (Input.IsKeyDown(KeyCode.Escape))
        {
            Stop();
            return;
        }

        if (Input.IsKeyDown(KeyCode.Space))
        {
            _rasterSizeIndex = (_rasterSizeIndex + 1) % RasterSizes.Length;
            _artworkNeedsRasterize = true;
        }

        _time += delta;

        if (MainPresenter.HasValidFrame)
        {
            RenderTarget target = MainPresenter.CurrentRenderTarget;
            bool begun = false;
            try
            {
                _renderContext.BeginFrame();
                begun = true;

                if (_demoNeedsRasterize)
                {
                    RasterizeDemoTextures(_renderContext);
                }
                if (_artworkNeedsRasterize)
                {
                    RasterizeArtwork(_renderContext);
                }

                _spriteBatch.Begin();
                _spriteBatch.DrawText(
                    _font,
                    "SvgRenderer - GPU vector rasterization",
                    new Vector2(-ViewWidth / 2 + 16, ViewHeight / 2 - 12),
                    24f,
                    ColorFloat.White,
                    Pivot.LeftTop);

                DrawFeatureRow();
                DrawArtworkRows();
                DrawSpinner();
                DrawZoomCompare();
                DrawStats();
                _spriteBatch.Upload(_renderContext);

                ColorAttachment color = new()
                {
                    Target = target,
                    Load = LoadOp.Clear,
                    Store = StoreOp.Store,
                    Clear = new Vector4(0.07f, 0.08f, 0.11f, 1.0f),
                };
                RenderingDesc pass = new()
                {
                    Colors = MemoryMarshal.CreateReadOnlySpan(ref color, 1),
                };
                using (RenderContext.RenderScope render = _renderContext.BeginRenderPass(pass, [MainPresenter.SurfaceFormat]))
                {
                    render.SetViewport(new Viewport { Width = target.Extent.X, Height = target.Extent.Y });
                    render.SetScissor(new Scissor { Width = target.Extent.X, Height = target.Extent.Y });
                    _spriteBatch.Record(_renderContext, in render, _camera);
                }

                MainPresenter.EnqueueFrameContext(_renderContext);
            }
            catch
            {
                if (begun)
                {
                    _renderContext.DiscardFrame();
                }
                throw;
            }
        }

        _frameCount++;
        if (_screenshotPath != null && _screenshotRequest == null && !_screenshotSaved && _frameCount >= _screenshotFrames)
        {
            _screenshotRequest = _swapchainCapture!.RequestCaptureAsync();
        }

        if (_screenshotRequest is { IsCompletedSuccessfully: true })
        {
            RenderCaptureResult result = _screenshotRequest.Result;
            if (result.Success && result.PngBytes != null)
            {
                string? dir = Path.GetDirectoryName(_screenshotPath!);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllBytes(_screenshotPath!, result.PngBytes);
                Console.WriteLine($"Screenshot saved to {_screenshotPath}");
            }
            else
            {
                Console.WriteLine($"Screenshot failed: {result.Error}");
            }

            _screenshotSaved = true;
            Stop();
        }
        else if (_screenshotRequest is { IsFaulted: true })
        {
            Console.WriteLine($"Screenshot failed: {_screenshotRequest.Exception?.GetBaseException().Message}");
            Stop();
        }
    }

    private void DrawFeatureRow()
    {
        float y = 240;
        ColorFloat labelColor = new(0.7f, 0.75f, 0.8f, 1f);
        Span<(Texture? Texture, string Label)> tiles =
        [
            (_gradientCard, "linear + radial gradient"),
            (_strokeShowcase, "strokes: caps / joins / dash"),
            (_donut, "fill-rule evenodd"),
            (_overlap, "translucent overlap"),
        ];

        for (int i = 0; i < tiles.Length; i++)
        {
            float x = -480 + i * 320;
            _spriteBatch.DrawSprite(
                tiles[i].Texture,
                new Vector2(x, y),
                Rotation2D.Identity,
                Vector2.One * 120,
                Rect.One,
                ColorFloat.White,
                shading: Sprite2DShadingKind.Premultiplied);
            _spriteBatch.DrawText(_font, tiles[i].Label, new Vector2(x, y - 78), 12f, labelColor, Pivot.CenterTop);
        }
    }

    private void DrawArtworkRows()
    {
        const float displaySize = 110;
        const float rowTop = 60;
        const float rowBottom = -110;
        ColorFloat labelColor = new(0.7f, 0.75f, 0.8f, 1f);

        int topCount = Math.Min(8, _artworkTextures.Length);
        for (int i = 0; i < topCount; i++)
        {
            float x = -490 + i * 140;
            _spriteBatch.DrawSprite(
                _artworkTextures[i],
                new Vector2(x, rowTop),
                Rotation2D.Identity,
                Vector2.One * displaySize,
                Rect.One,
                ColorFloat.White,
                shading: Sprite2DShadingKind.Premultiplied);
            _spriteBatch.DrawText(_font, _artwork[i].Name, new Vector2(x, rowTop - 72), 12f, labelColor, Pivot.CenterTop);
        }

        for (int i = topCount; i < _artworkTextures.Length; i++)
        {
            float x = -490 + (i - topCount) * 140;
            _spriteBatch.DrawSprite(
                _artworkTextures[i],
                new Vector2(x, rowBottom),
                Rotation2D.Identity,
                Vector2.One * displaySize,
                Rect.One,
                ColorFloat.White,
                shading: Sprite2DShadingKind.Premultiplied);
            _spriteBatch.DrawText(_font, _artwork[i].Name, new Vector2(x, rowBottom - 72), 12f, labelColor, Pivot.CenterTop);
        }
    }

    private void DrawSpinner()
    {
        // A rasterized arc rotating every frame shows animated vector content.
        Vector2 position = new(230, -110);
        _spriteBatch.DrawSprite(
            _spinner,
            position,
            Rotation2D.FromRadians(_time * 2.5f),
            Vector2.One * 130,
            Rect.One,
            ColorFloat.White,
            shading: Sprite2DShadingKind.Premultiplied);
        _spriteBatch.DrawText(_font, "animated (rotation)", new Vector2(position.X, position.Y - 86), 12f, new ColorFloat(0.7f, 0.75f, 0.8f, 1f), Pivot.CenterTop);
    }

    private void DrawZoomCompare()
    {
        // Same clock rasterized at 48px and 384px, both displayed at 140px:
        // the crispness gap is the resolution-independence payoff.
        ColorFloat labelColor = new(0.7f, 0.75f, 0.8f, 1f);
        _spriteBatch.DrawSprite(_clockSmall, new Vector2(400, -110), Rotation2D.Identity, Vector2.One * 140, Rect.One, ColorFloat.White, shading: Sprite2DShadingKind.Premultiplied);
        _spriteBatch.DrawSprite(_clockLarge, new Vector2(545, -110), Rotation2D.Identity, Vector2.One * 140, Rect.One, ColorFloat.White, shading: Sprite2DShadingKind.Premultiplied);
        _spriteBatch.DrawText(_font, "raster 48px", new Vector2(400, -110 - 88), 12f, labelColor, Pivot.CenterTop);
        _spriteBatch.DrawText(_font, "raster 384px", new Vector2(545, -110 - 88), 12f, labelColor, Pivot.CenterTop);
    }

    private void DrawStats()
    {
        string stats = $"FPS {FrameRate}   |   {_artwork.Count} icons rasterized at {RasterSizes[_rasterSizeIndex]}px in {_lastRasterizeMs:F2} ms each   |   SPACE: cycle raster size   ESC: quit";
        _spriteBatch.DrawText(_font, stats, new Vector2(-ViewWidth / 2 + 16, -ViewHeight / 2 + 8), 14f, new ColorFloat(0.8f, 0.85f, 0.9f, 1f), Pivot.LeftBottom);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        GraphicsDevice.WaitIdle();
        foreach (Texture? texture in _artworkTextures)
        {
            texture?.Dispose();
        }
        _gradientCard?.Dispose();
        _strokeShowcase?.Dispose();
        _donut?.Dispose();
        _overlap?.Dispose();
        _spinner?.Dispose();
        _clockSmall?.Dispose();
        _clockLarge?.Dispose();
        _svgRenderer.Dispose();
        _spriteBatch.Dispose();
        _renderContext.Dispose();
        base.Dispose();
    }

    private static string? GetArgValue(string[] args, string prefix)
    {
        foreach (string arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return arg[prefix.Length..];
            }
        }
        return null;
    }

    // ── demo SVG strings (GetTexture takes the SVG text directly) ─────────────

    private const string GradientCardSvg =
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128">
          <defs>
            <linearGradient id="lin" x1="0%" y1="0%" x2="100%" y2="100%">
              <stop offset="0%" stop-color="#FFD54F"/>
              <stop offset="100%" stop-color="#FF5252"/>
            </linearGradient>
            <radialGradient id="rad" cx="50%" cy="42%" r="60%">
              <stop offset="0%" stop-color="#FFFFFF"/>
              <stop offset="100%" stop-color="#26C6DA"/>
            </radialGradient>
          </defs>
          <rect x="8" y="8" width="112" height="112" rx="18" fill="url(#lin)"/>
          <circle cx="64" cy="58" r="34" fill="url(#rad)"/>
          <rect x="30" y="100" width="68" height="8" rx="4" fill="#FFFFFF" fill-opacity="0.85"/>
        </svg>
        """;

    private const string StrokeShowcaseSvg =
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128">
          <path d="M 16 100 C 30 40, 55 40, 64 72 S 100 105, 112 40"
                fill="none" stroke="#FFB74D" stroke-width="9"
                stroke-linecap="round" stroke-linejoin="round"/>
          <path d="M 16 116 L 112 116" fill="none" stroke="#81C784"
                stroke-width="7" stroke-linecap="butt" stroke-dasharray="14 9"/>
          <path d="M 20 20 L 45 14 L 70 20 L 95 14" fill="none"
                stroke="#64B5F6" stroke-width="6" stroke-linejoin="miter"/>
        </svg>
        """;

    private const string DonutSvg =
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128">
          <path d="M 64 14 A 50 50 0 1 1 63.9 14 Z M 64 38 A 26 26 0 1 0 64.1 38 Z"
                fill="#BA68C8" fill-rule="evenodd"/>
        </svg>
        """;

    private const string OverlapSvg =
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128">
          <circle cx="48" cy="56" r="34" fill="#FF0000" fill-opacity="0.5"/>
          <circle cx="80" cy="56" r="34" fill="#00FF00" fill-opacity="0.5"/>
          <circle cx="64" cy="84" r="34" fill="#0000FF" fill-opacity="0.5"/>
        </svg>
        """;

    private const string SpinnerSvg =
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 128 128">
          <path d="M 64 16 A 48 48 0 1 1 30.06 30.06"
                fill="none" stroke="#FFFFFF" stroke-width="11" stroke-linecap="round"/>
        </svg>
        """;
}
