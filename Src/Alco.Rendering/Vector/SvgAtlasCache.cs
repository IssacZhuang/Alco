using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Graphics;
using NanoSvgSharp;

namespace Alco.Rendering;

/// <summary>Configuration governing dynamic shelf-packed <see cref="SvgAtlasCache"/> pages.</summary>
public readonly record struct SvgAtlasCacheOptions
{
    /// <summary>Gets or initializes the edge length in pixels of each square atlas page texture.</summary>
    public int PageSize { get; init; } = 1024;

    /// <summary>Gets or initializes the maximum number of atlas pages allocated before falling back to standalone textures.</summary>
    public int MaxPages { get; init; } = 8;

    /// <summary>Gets or initializes the transparent border width in pixels around each packed icon tile.</summary>
    public int Gutter { get; init; } = 1;

    /// <summary>Initializes options with default values (1024x1024 pages, up to 8 pages, 1px gutter).</summary>
    public SvgAtlasCacheOptions() { }

    /// <summary>Initializes options with explicit sizing values.</summary>
    /// <param name="pageSize">Edge length in pixels of each square atlas page texture.</param>
    /// <param name="maxPages">Maximum number of atlas pages allocated before falling back to standalone textures.</param>
    /// <param name="gutter">Transparent border width in pixels around each packed icon tile.</param>
    public SvgAtlasCacheOptions(int pageSize, int maxPages = 8, int gutter = 1)
    {
        PageSize = pageSize;
        MaxPages = maxPages;
        Gutter = gutter;
    }

    /// <summary>Default atlas sizing options (1024x1024 pages, up to 8 pages, 1px gutter).</summary>
    public static SvgAtlasCacheOptions Default => new();
}

/// <summary>Cached GPU texture region occupied by a rasterized <see cref="SvgIcon"/>.</summary>
/// <param name="Texture">Owning atlas page or standalone GPU texture.</param>
/// <param name="UvRect">Normalized UV rectangle within <paramref name="Texture"/>.</param>
/// <param name="Width">Rasterized icon width in pixels.</param>
/// <param name="Height">Rasterized icon height in pixels.</param>
public readonly record struct SvgAtlasEntry(Texture Texture, Rect UvRect, uint Width, uint Height)
{
    /// <summary>Gets whether the entry holds a live, non-disposed GPU texture.</summary>
    public bool IsValid => Texture != null && !Texture.IsDisposed;
}

/// <summary>
/// Dynamic shelf-packed GPU atlas cache for <see cref="SvgIcon"/> rasterization, parsing each SVG once
/// and batching newly queued tiles into a single compute dispatch pass per frame.
/// </summary>
public sealed class SvgAtlasCache : AutoDisposable
{
    private sealed class AtlasPage(Texture texture)
    {
        public readonly Texture Texture = texture;
        public int CursorX;
        public int CursorY;
        public int ShelfHeight;
    }

    private readonly record struct CacheKey(SvgIcon Icon, uint Width, uint Height);

    private readonly RenderingSystem _system;
    private readonly ShaderSystem? _shaders;
    private readonly SvgAtlasCacheOptions _options;
    private readonly Dictionary<SvgIcon, NanoSvgImage?> _parsedImages = new();
    private readonly Dictionary<CacheKey, SvgAtlasEntry> _entries = new();
    private readonly List<AtlasPage> _pages = new(2);
    private readonly List<Texture> _standaloneTextures = new();
    private readonly List<SvgRasterizeJob> _pendingJobs = new(16);
    private SvgRenderer? _renderer;

    /// <summary>Creates a dynamic SVG icon atlas cache backed by <paramref name="renderingSystem"/>.</summary>
    /// <param name="renderingSystem">Rendering system owning textures and compute pipelines.</param>
    /// <param name="shaders">Optional shader system override forwarded to the owned <see cref="SvgRenderer"/>.</param>
    /// <param name="options">Optional atlas page sizing and gutter configuration.</param>
    public SvgAtlasCache(RenderingSystem renderingSystem, ShaderSystem? shaders = null, SvgAtlasCacheOptions? options = null)
    {
        _system = renderingSystem ?? throw new ArgumentNullException(nameof(renderingSystem));
        _shaders = shaders;
        SvgAtlasCacheOptions resolved = options ?? SvgAtlasCacheOptions.Default;
        ValidateOptions(in resolved);
        _options = resolved;
    }

    /// <summary>Gets the lazily created compute SVG rasterizer owned by this cache.</summary>
    public SvgRenderer Renderer => _renderer ??= new SvgRenderer(_system, _shaders);

    /// <summary>Gets the atlas sizing options for this cache.</summary>
    public SvgAtlasCacheOptions Options => _options;

    /// <summary>Gets the number of GPU atlas pages currently allocated.</summary>
    public int PageCount => _pages.Count;

    /// <summary>Gets the number of cached (icon, size) entries currently stored.</summary>
    public int CachedEntryCount => _entries.Count;

    /// <summary>Gets the total GPU memory occupied by allocated atlas pages in bytes.</summary>
    public long AtlasBytes => (long)_pages.Count * _options.PageSize * _options.PageSize * 4L;

    /// <summary>Gets whether one or more newly rasterized SVG tiles are waiting for <see cref="FlushPending"/>.</summary>
    public bool HasPending => _pendingJobs.Count > 0;

    /// <summary>Rounds <paramref name="pixels"/> up to the nearest quantized bucket step within GPU texture limits.</summary>
    /// <param name="pixels">Requested pixel dimension.</param>
    /// <param name="step">Quantization step in pixels.</param>
    /// <returns>The quantized pixel edge length, or zero when <paramref name="pixels"/> is zero.</returns>
    public static uint QuantizeSize(float pixels, uint step = 32)
    {
        ArgumentOutOfRangeException.ThrowIfZero(step);
        float magnitude = MathF.Min(MathF.Abs(pixels), SvgRenderer.MaxTextureSize);
        if (magnitude <= 0f)
            return 0;

        uint stepped = (uint)MathF.Ceiling(magnitude / step) * step;
        return Math.Clamp(stepped, step, SvgRenderer.MaxTextureSize);
    }

    /// <summary>Resolves the intrinsic SVG document size from the cached parse tree.</summary>
    /// <param name="icon">Target SVG icon.</param>
    /// <param name="size">Receives the positive intrinsic dimensions when available.</param>
    /// <returns><see langword="true"/> when <paramref name="icon"/> parsed and specifies positive dimensions.</returns>
    public bool TryGetNativeSize(SvgIcon? icon, out Vector2 size)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (icon == null)
        {
            size = default;
            return false;
        }

        NanoSvgImage? image = ResolveParsedImage(icon);
        if (image is { Width: > 0f, Height: > 0f })
        {
            size = new Vector2(image.Width, image.Height);
            return true;
        }

        size = default;
        return false;
    }

    /// <summary>
    /// Returns a cached GPU atlas entry for <paramref name="icon"/> at <paramref name="width"/>x<paramref name="height"/>,
    /// or allocates an atlas region and queues its compute rasterization for the next <see cref="FlushPending"/>.
    /// </summary>
    /// <param name="icon">Target SVG icon.</param>
    /// <param name="width">Desired rasterized width in pixels.</param>
    /// <param name="height">Desired rasterized height in pixels.</param>
    /// <param name="entry">Receives the atlas texture and UV coordinates when successful.</param>
    /// <returns><see langword="true"/> when the icon is cached or queued for rasterization; otherwise <see langword="false"/>.</returns>
    public bool TryGetOrEnqueue(SvgIcon? icon, uint width, uint height, out SvgAtlasEntry entry)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (icon == null || width == 0 || height == 0 ||
            width > SvgRenderer.MaxTextureSize || height > SvgRenderer.MaxTextureSize)
        {
            entry = default;
            return false;
        }

        CacheKey key = new(icon, width, height);
        if (_entries.TryGetValue(key, out entry) && entry.IsValid)
            return true;

        NanoSvgImage? image = ResolveParsedImage(icon);
        if (image == null)
        {
            entry = default;
            return false;
        }

        SvgRasterizeData data = SvgGeometryUtility.Build(image, width, height);
        if (TryAllocateAtlasRect(width, height, out Texture pageTexture, out uint2 atlasOffset, out Rect uvRect))
        {
            _pendingJobs.Add(new SvgRasterizeJob(data, pageTexture, atlasOffset, (uint)_options.Gutter));
            entry = new SvgAtlasEntry(pageTexture, uvRect, width, height);
        }
        else
        {
            Texture standalone = Renderer.AllocateTargetTexture(width, height);
            _standaloneTextures.Add(standalone);
            _pendingJobs.Add(new SvgRasterizeJob(data, standalone, default, 0u));
            entry = new SvgAtlasEntry(standalone, Rect.One, width, height);
        }

        _entries[key] = entry;
        return true;
    }

    /// <summary>Dispatches all queued SVG tile rasterizations into <paramref name="context"/> in one compute batch.</summary>
    /// <param name="context">Active recording frame context (between scopes).</param>
    public void FlushPending(RenderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_pendingJobs.Count == 0)
            return;

        Renderer.RecordRasterizeBatch(context, CollectionsMarshal.AsSpan(_pendingJobs));
        _pendingJobs.Clear();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!disposing)
            return;

        _pendingJobs.Clear();
        _entries.Clear();
        _parsedImages.Clear();

        for (int i = 0; i < _pages.Count; ++i)
        {
            Texture tex = _pages[i].Texture;
            if (!tex.IsDisposed)
                tex.Dispose();
        }
        _pages.Clear();

        for (int i = 0; i < _standaloneTextures.Count; ++i)
        {
            Texture tex = _standaloneTextures[i];
            if (!tex.IsDisposed)
                tex.Dispose();
        }
        _standaloneTextures.Clear();

        _renderer?.Dispose();
        _renderer = null;
    }

    private NanoSvgImage? ResolveParsedImage(SvgIcon icon)
    {
        if (_parsedImages.TryGetValue(icon, out NanoSvgImage? cached))
            return cached;

        NanoSvgImage? parsed = NanoSvg.TryParse(icon.Svg, "px", 96f, out NanoSvgImage? image) ? image : null;
        _parsedImages.Add(icon, parsed);
        return parsed;
    }

    private bool TryAllocateAtlasRect(uint width, uint height, out Texture pageTexture, out uint2 atlasOffset, out Rect uvRect)
    {
        int gutter = _options.Gutter;
        int pageSize = _options.PageSize;
        int cellWidth = checked((int)width + gutter * 2);
        int cellHeight = checked((int)height + gutter * 2);

        if (cellWidth > pageSize || cellHeight > pageSize)
        {
            pageTexture = null!;
            atlasOffset = default;
            uvRect = default;
            return false;
        }

        AtlasPage? targetPage = null;
        if (_pages.Count > 0)
        {
            AtlasPage last = _pages[^1];
            if (CanPlaceOnPage(last, cellWidth, cellHeight, pageSize))
                targetPage = last;
        }

        if (targetPage == null)
        {
            if (_pages.Count >= _options.MaxPages)
            {
                pageTexture = null!;
                atlasOffset = default;
                uvRect = default;
                return false;
            }
            targetPage = AllocatePage();
        }

        if (targetPage.CursorX + cellWidth > pageSize)
        {
            targetPage.CursorX = 0;
            targetPage.CursorY += targetPage.ShelfHeight;
            targetPage.ShelfHeight = 0;
        }

        int cellX = targetPage.CursorX;
        int cellY = targetPage.CursorY;
        targetPage.CursorX += cellWidth;
        targetPage.ShelfHeight = Math.Max(targetPage.ShelfHeight, cellHeight);

        uint innerX = (uint)(cellX + gutter);
        uint innerY = (uint)(cellY + gutter);
        float invPage = 1.0f / pageSize;

        pageTexture = targetPage.Texture;
        atlasOffset = new uint2(innerX, innerY);
        uvRect = new Rect(innerX * invPage, innerY * invPage, width * invPage, height * invPage);
        return true;
    }

    private static bool CanPlaceOnPage(AtlasPage page, int cellWidth, int cellHeight, int pageSize)
    {
        int x = page.CursorX;
        int y = page.CursorY;
        if (x + cellWidth > pageSize)
        {
            x = 0;
            y += page.ShelfHeight;
        }
        return x + cellWidth <= pageSize && y + cellHeight <= pageSize;
    }

    private AtlasPage AllocatePage()
    {
        uint size = (uint)_options.PageSize;
        Texture texture = _system.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D(size, size, 1),
            Format = Format.Rgba8Unorm,
            Usage = TextureUsage.Storage | TextureUsage.Sampled | TextureUsage.TransferSource,
        });
        AtlasPage page = new(texture);
        _pages.Add(page);
        return page;
    }

    private static void ValidateOptions(in SvgAtlasCacheOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.PageSize, 64, nameof(options.PageSize));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPages, 1, nameof(options.MaxPages));
        ArgumentOutOfRangeException.ThrowIfNegative(options.Gutter, nameof(options.Gutter));
    }
}
