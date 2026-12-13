using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;
using NanoSvgSharp;

namespace Alco.GUI;

/// <summary>
/// UI node that renders an <see cref="SvgIcon"/> (or raw SVG XML) through the owning
/// <see cref="Canvas.SvgAtlasCache"/> with quantized size caching and 0-frame synchronous scheduling.
/// </summary>
public class UIGeometryIcon : UINode
{
    /// <summary>The quantization step, in pixels, of rasterization target sizes.</summary>
    public const uint RasterSizeStep = 32;

    /// <summary>Ratio beyond which a stale SVG texture refreshes immediately without waiting for resize settle.</summary>
    public const float MaxStaleRatio = 1.5f;

    private SvgIcon? _icon;
    private SvgAtlasEntry _entry;
    private Canvas? _attachedCanvas;
    private uint _rasterWidth;
    private uint _rasterHeight;
    private bool _iconChanged;
    private bool _invalidSvgLogged;

    private uint _settleWidth;
    private uint _settleHeight;
    private float _settleElapsed;

    /// <summary>
    /// Strongly typed SVG icon handle rendered from the shared <see cref="SvgAtlasCache"/>.
    /// Assigning null clears the icon.
    /// </summary>
    public SvgIcon? Icon
    {
        get => _icon;
        set
        {
            if (Equals(_icon, value))
                return;

            _icon = value;
            _iconChanged = true;
            _invalidSvgLogged = false;
            _settleElapsed = 0f;
            if (value == null)
            {
                _entry = default;
                _rasterWidth = 0;
                _rasterHeight = 0;
            }
        }
    }

    /// <summary>
    /// Raw SVG document text convenience wrapper over <see cref="Icon"/>.
    /// Assigning null or whitespace clears the icon.
    /// </summary>
    public string? Svg
    {
        get => _icon?.Svg;
        set
        {
            if (value is not null && string.Equals(_icon?.Svg, value, StringComparison.Ordinal))
                return;

            Icon = string.IsNullOrWhiteSpace(value) ? null : new SvgIcon(value);
        }
    }

    /// <summary>Current rasterized GPU atlas or standalone texture, or null until resolved.</summary>
    public Texture? Texture => _entry.IsValid ? _entry.Texture : null;

    /// <summary>Normalized UV rectangle within <see cref="Texture"/> for the cached atlas tile.</summary>
    public Rect UvRect => _entry.IsValid ? _entry.UvRect : Rect.One;

    /// <summary>Retained for backwards compatibility; atlas resolution runs synchronously without background tasks.</summary>
    public Task? PendingParseTask => null;

    /// <summary>Seconds the node size must remain stable in a new quantized bucket before re-rasterizing.</summary>
    public float ResizeSettleSeconds { get; set; } = 0.1f;

    /// <summary>Optional custom <c>AlcoGUI_Pass</c> surface material shading the rasterized SVG texture.</summary>
    public Material? Material { get; set; }

    /// <summary>Sets <see cref="UINode.Size"/> to the SVG document's intrinsic size.</summary>
    public void SetNativeSize()
    {
        if (_icon == null)
            return;

        if (_attachedCanvas != null)
        {
            if (_attachedCanvas.SvgAtlasCache.TryGetNativeSize(_icon, out Vector2 size))
                Size = size;
            return;
        }

        if (NanoSvg.TryParse(_icon.Svg, "px", 96f, out NanoSvgImage? image) &&
            image is { Width: > 0f, Height: > 0f })
        {
            Size = new Vector2(image.Width, image.Height);
        }
    }

    protected override void OnAttachToTree(Canvas canvas)
    {
        _attachedCanvas = canvas;
        base.OnAttachToTree(canvas);
    }

    protected override void OnDetachFromTree(Canvas canvas)
    {
        _entry = default;
        _rasterWidth = 0;
        _rasterHeight = 0;
        _attachedCanvas = null;
        base.OnDetachFromTree(canvas);
    }

    protected override void OnUpdate(Canvas canvas, float delta)
    {
        base.OnUpdate(canvas, delta);
        _attachedCanvas = canvas;

        if (_icon != null)
            UpdateAtlasEntry(canvas, delta);

        if (_entry.IsValid)
        {
            canvas.DrawSprite(_entry.Texture, RenderTransform.Matrix, _entry.UvRect, RenderColor,
                premultiplied: true, nearestFilter: false, material: Material);
        }
    }

    private void UpdateAtlasEntry(Canvas canvas, float delta)
    {
        (uint width, uint height) = ComputeRasterSize();
        if (width == 0 || height == 0)
            return;

        bool immediate = _iconChanged || !_entry.IsValid;
        _iconChanged = false;

        if (!immediate && width == _rasterWidth && height == _rasterHeight)
        {
            _settleElapsed = 0f;
            return;
        }

        if (!immediate && !IsBeyondStale(width, height))
        {
            if (width != _settleWidth || height != _settleHeight)
            {
                _settleWidth = width;
                _settleHeight = height;
                _settleElapsed = 0f;
            }
            _settleElapsed += delta;
            if (_settleElapsed < MathF.Max(0f, ResizeSettleSeconds))
                return;
        }

        _settleElapsed = 0f;
        if (canvas.SvgAtlasCache.TryGetOrEnqueue(_icon, width, height, out SvgAtlasEntry resolved))
        {
            _entry = resolved;
            _rasterWidth = width;
            _rasterHeight = height;
            return;
        }

        _entry = default;
        _rasterWidth = 0;
        _rasterHeight = 0;
        if (!_invalidSvgLogged)
        {
            _invalidSvgLogged = true;
            Log.Warning($"UIGeometryIcon '{Name}': Icon is not a valid SVG document.");
        }
    }

    private bool IsBeyondStale(uint width, uint height)
    {
        float ratio = MaxStaleRatio;
        return width > _rasterWidth * ratio
            || height > _rasterHeight * ratio
            || width * ratio < _rasterWidth
            || height * ratio < _rasterHeight;
    }

    private (uint Width, uint Height) ComputeRasterSize()
    {
        Vector2 renderSize = RenderSize;
        return (
            SvgAtlasCache.QuantizeSize(renderSize.X, RasterSizeStep),
            SvgAtlasCache.QuantizeSize(renderSize.Y, RasterSizeStep));
    }
}
