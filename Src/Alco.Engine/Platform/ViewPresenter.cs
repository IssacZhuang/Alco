using System.Runtime.InteropServices;
using Alco.Graphics;
using Alco.Graphics.LowLevel;

namespace Alco.Engine;

/// <summary>
/// Owns the presentation lifecycle of a <see cref="View"/>: swapchain acquisition,
/// ordered context submission, presentation, and resize coordination.
/// </summary>
public sealed class ViewPresenter : AutoDisposable
{
    private const ulong AcquireFrameDataByteCount = 4 * 1024;

    private readonly View _view;
    private readonly GPUSwapchain? _swapchain;
    private readonly RenderingSystem _renderingSystem;
    private readonly RenderContext? _acquireContext;
    private readonly List<RenderContext> _frameContexts = new(4);

    private SwapchainFrame _currentFrame;
    private bool _canAcquire;
    private bool _acquireAttempted;
    private bool _shouldNotifyResize;
    private bool _pendingResize;
    private uint _width;
    private uint _height;

    /// <summary>
    /// Raised in <see cref="EndFrame"/> right before recorded contexts are submitted and presented.
    /// </summary>
    public event Action? OnBeforePresent;

    /// <summary>
    /// Raised in <see cref="EndFrame"/> after submission when the view was resized during the frame.
    /// It is safe to recreate GPU resources sized to the view inside the handler.
    /// </summary>
    public event Action<uint2>? OnResize;

    /// <summary>
    /// Gets the view being presented.
    /// </summary>
    public View View => _view;

    /// <summary>
    /// Gets the swapchain surface format, or <see cref="Format.Undefined"/> when headless.
    /// </summary>
    public Format SurfaceFormat => _swapchain?.Format ?? Format.Undefined;

    /// <summary>
    /// Gets whether the presenter has a presentable swapchain surface for the active update
    /// without acquiring the drawable early.
    /// </summary>
    public bool CanPresent => _canAcquire && (!_acquireAttempted || HasAcquiredFrame);

    /// <summary>
    /// Gets the physical pixel extent of the presentation surface without acquiring a drawable.
    /// </summary>
    public Extent2D SurfaceExtent => _acquireAttempted
        ? _currentFrame.Extent
        : (_canAcquire && _swapchain != null ? _swapchain.DrawableExtent : default);

    /// <summary>
    /// Gets the frame acquired for the current update, acquiring lazily on first access; invalid when <see cref="HasValidFrame"/> is false.
    /// </summary>
    public SwapchainFrame CurrentFrame
    {
        get
        {
            EnsureAcquired();
            return _currentFrame;
        }
    }

    /// <summary>
    /// Gets whether the presenter holds a drawable swapchain frame for the active update, acquiring lazily on first access.
    /// </summary>
    public bool HasValidFrame
    {
        get
        {
            EnsureAcquired();
            return HasAcquiredFrame;
        }
    }

    /// <summary>
    /// Gets the physical pixel extent of the active acquired frame, or zero when unavailable.
    /// </summary>
    public Extent2D CurrentExtent
    {
        get
        {
            EnsureAcquired();
            return _currentFrame.Extent;
        }
    }

    /// <summary>
    /// Gets a high-level <see cref="RenderTarget"/> wrapping the active swapchain frame, or default when unavailable.
    /// </summary>
    public RenderTarget CurrentRenderTarget
    {
        get
        {
            EnsureAcquired();
            return _currentFrame.RenderView != null
                ? LowLevelGraphicsExtensions.FromRenderView(_currentFrame.RenderView, _currentFrame.Extent)
                : default;
        }
    }

    /// <summary>
    /// Gets a <see cref="RenderGraphTarget"/> wrapping the active swapchain frame, or default when unavailable.
    /// </summary>
    public RenderGraphTarget CurrentRenderGraphTarget => HasValidFrame
        ? _currentFrame.ToRenderGraphTarget(SurfaceFormat)
        : default;

    private bool HasAcquiredFrame => _currentFrame.RenderView != null && _currentFrame.Extent.X > 0 && _currentFrame.Extent.Y > 0;

    /// <summary>
    /// Creates a presenter for the given view targeting <paramref name="renderingSystem"/>.
    /// </summary>
    /// <param name="view">The view whose swapchain is presented.</param>
    /// <param name="renderingSystem">The rendering system used to record and submit frame work.</param>
    public ViewPresenter(View view, RenderingSystem renderingSystem)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(renderingSystem);

        _view = view;
        _swapchain = view.Swapchain;
        _renderingSystem = renderingSystem;
        _acquireContext = _swapchain != null
            ? new RenderContext(renderingSystem, frameDataByteCount: AcquireFrameDataByteCount)
            : null;

        _width = math.max(1u, view.Size.X);
        _height = math.max(1u, view.Size.Y);
        _view.OnResize += OnWindowResize;
        _view.OnRestore += OnWindowRestore;
    }

    /// <summary>
    /// Prepares the presenter for a new frame; swapchain image acquisition is deferred until a frame target is requested.
    /// </summary>
    public void BeginFrame()
    {
        _currentFrame = default;
        _canAcquire = false;
        _acquireAttempted = false;
        _frameContexts.Clear();

        if (_pendingResize && _swapchain != null)
        {
            if (_swapchain.TryResize(new Extent2D(_width, _height), out _))
            {
                _pendingResize = false;
            }
        }

        if (_swapchain == null || _acquireContext == null || _view.WindowMode == WindowMode.Minimized)
        {
            _renderingSystem.Tick();
            return;
        }

        Extent2D drawableExtent = _swapchain.DrawableExtent;
        if (drawableExtent.X == 0 || drawableExtent.Y == 0)
        {
            _renderingSystem.Tick();
            return;
        }

        _canAcquire = true;
    }

    private void EnsureAcquired()
    {
        if (!_canAcquire || _acquireAttempted)
        {
            return;
        }

        _acquireAttempted = true;
        _acquireContext!.BeginFrame();
        try
        {
            SwapchainFrame acquired = _acquireContext.Acquire(_swapchain!);
            if (acquired.RenderView == null)
            {
                _acquireContext.DiscardFrame();
                return;
            }

            _frameContexts.Insert(0, _acquireContext);
            _currentFrame = acquired;
        }
        catch
        {
            _acquireContext.DiscardFrame();
            throw;
        }
    }

    /// <summary>
    /// Appends a <see cref="RenderContext"/> with an active frame recording to be submitted with this frame before presentation.
    /// </summary>
    /// <param name="context">A context from the same rendering system with a begun frame and no open scope.</param>
    public void EnqueueFrameContext(RenderContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _frameContexts.Add(context);
    }

    /// <summary>
    /// Submits all frame contexts, presents the acquired swapchain image, and emits deferred resize events.
    /// </summary>
    public void EndFrame()
    {
        bool submitted = false;
        _canAcquire = false;
        try
        {
            OnBeforePresent?.Invoke();

            bool canPresent = _swapchain != null && HasAcquiredFrame;
            _currentFrame = default;
            _acquireAttempted = false;

            ReadOnlySpan<RenderContext> contexts = CollectionsMarshal.AsSpan(_frameContexts);
            if (canPresent)
            {
                _renderingSystem.SubmitAndPresent(contexts, _swapchain!);
                submitted = true;
            }
            else if (!contexts.IsEmpty)
            {
                _renderingSystem.Submit(contexts);
                submitted = true;
            }
            else
            {
                submitted = true;
            }
        }
        finally
        {
            if (!submitted)
            {
                for (int i = 0; i < _frameContexts.Count; i++)
                {
                    _frameContexts[i].DiscardFrame();
                }
            }

            _currentFrame = default;
            _canAcquire = false;
            _acquireAttempted = false;
            _frameContexts.Clear();
        }

        if (_shouldNotifyResize)
        {
            _shouldNotifyResize = false;
            OnResize?.Invoke(new uint2(_width, _height));
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _view.OnResize -= OnWindowResize;
            _view.OnRestore -= OnWindowRestore;
            _frameContexts.Clear();
            _currentFrame = default;
            _canAcquire = false;
            _acquireAttempted = false;
            _acquireContext?.Dispose();
        }
    }

    private void OnWindowResize(uint2 size)
    {
        if (size.X == 0 || size.Y == 0)
        {
            _ = _swapchain?.TryResize(default, out _);
            return;
        }

        _shouldNotifyResize = true;
        _width = size.X;
        _height = size.Y;

        if (_swapchain == null)
        {
            return;
        }

        _pendingResize = !_swapchain.TryResize(new Extent2D(_width, _height), out _);
    }

    private void OnWindowRestore()
    {
        if (_swapchain == null)
        {
            return;
        }

        uint2 size = _view.Size;
        if (size.X == 0 || size.Y == 0)
        {
            return;
        }

        _width = size.X;
        _height = size.Y;
        _pendingResize = !_swapchain.TryResize(new Extent2D(_width, _height), out _);
    }
}
