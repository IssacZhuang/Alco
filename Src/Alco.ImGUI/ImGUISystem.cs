using System.Numerics;
using System.Runtime.InteropServices;
using Alco.Engine;
using Alco.Graphics;

namespace Alco.ImGUI;

/// <summary>
/// ImGui engine system. Registered via <see cref="GameEngine.AddSystem"/>; the engine
/// drives <see cref="OnUpdate"/> (frame begin + input) and <see cref="OnEndFrame"/>
/// (render + draw) automatically.
/// </summary>
public sealed class ImGUISystem : BaseEngineSystem
{
    private const ulong OverlayFrameDataByteCount = 256 * 1024;

    private readonly GameEngine _engine;
    private readonly Material _material;
    private readonly RenderContext _renderContext;
    private readonly ImGUIRenderer _imGUIRenderer;
    private readonly ImGUIInputHandler _imGUIInputHandler;
    private Texture? _offscreenTarget;
    private uint2 _offscreenTargetSize;

    /// <summary>Gets the ImGui renderer owned by this system.</summary>
    public ImGUIRenderer Renderer => _imGUIRenderer;

    /// <summary>
    /// Gets or sets whether headless frames (when no swapchain is present) should render ImGui
    /// into <see cref="OffscreenTarget"/> so swapchain capture fallback can read back the UI.
    /// </summary>
    public bool EnableHeadlessOffscreenTarget { get; set; }

    /// <summary>Gets the offscreen RGBA8 target rendered in headless mode, or null when inactive.</summary>
    public Texture? OffscreenTarget => _offscreenTarget;

    /// <summary>
    /// Runs last among all systems so ImGui draws on top of everything,
    /// including the debug-stats overlay (<see cref="DebugStatsSystem"/>).
    /// </summary>
    public override int Order => int.MaxValue;

    /// <summary>
    /// Creates the ImGui system and its renderer and input handler for the given engine.
    /// </summary>
    /// <param name="engine">The engine that supplies the rendering system, input, and main view.</param>
    public ImGUISystem(GameEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;

        Shader shader = ImGUIResourceHelper.GetImGUIShader(engine.RenderingSystem.Shaders);
        _material = shader.CreateMaterial("ImGuiMaterial");
        _material.Blend = new BlendState
        {
            Enabled = true,
            Color = new BlendComponentState
            {
                Source = BlendFactor.SourceAlpha,
                Destination = BlendFactor.OneMinusSourceAlpha,
            },
            Alpha = new BlendComponentState
            {
                Source = BlendFactor.One,
                Destination = BlendFactor.OneMinusSourceAlpha,
            },
        };
        _material.Rasterization = new RasterizationState { Cull = CullMode.None };
        _material.DepthStencilState = default;

        if (engine.MainPresenter.SurfaceFormat != Format.Undefined)
        {
            _ = _material.WarmUpPipeline([engine.MainPresenter.SurfaceFormat]);
        }

        RenderContext? renderContext = null;
        ImGUIRenderer? renderer = null;
        ImGUIInputHandler? inputHandler = null;
        try
        {
            renderContext = new RenderContext(engine.RenderingSystem, frameDataByteCount: OverlayFrameDataByteCount);
            renderer = new ImGUIRenderer(engine.RenderingSystem, _material, "ImGUIRenderer");
            inputHandler = new ImGUIInputHandler(engine.Input, engine.MainView);

            _renderContext = renderContext;
            _imGUIRenderer = renderer;
            _imGUIInputHandler = inputHandler;
        }
        catch
        {
            inputHandler?.Dispose();
            renderer?.Dispose();
            renderContext?.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override void OnUpdate(float delta)
    {
        uint2 size = _engine.MainView.Size;
        Vector2 framebufferScale = Vector2.One;
        if (_engine.MainPresenter.CanPresent && size.X > 0 && size.Y > 0)
        {
            Extent2D extent = _engine.MainPresenter.SurfaceExtent;
            if (extent.X > 0 && extent.Y > 0)
            {
                framebufferScale = new Vector2(extent.X / (float)size.X, extent.Y / (float)size.Y);
            }
        }

        _imGUIRenderer.Begin(size.X, size.Y, delta, framebufferScale);
        _imGUIInputHandler.Update();
    }

    /// <summary>
    /// Finalizes the ImGui frame and records overlay draw commands for presentation.
    /// </summary>
    public override void OnEndFrame(float deltaTime)
    {
        if (!_imGUIRenderer.IsInFrame)
        {
            return;
        }

        _imGUIRenderer.Render();

        if (!_engine.MainPresenter.HasValidFrame)
        {
            if (EnableHeadlessOffscreenTarget && _engine.Setting.HasGPU)
            {
                RenderOffscreen();
            }
            return;
        }

        if (!_imGUIRenderer.HasDrawData)
        {
            return;
        }

        RenderTarget target = _engine.MainPresenter.CurrentRenderTarget;
        if (!target.IsValid)
        {
            return;
        }

        bool begun = false;
        try
        {
            _renderContext.BeginFrame();
            begun = true;
            _imGUIRenderer.Draw(_renderContext, target);
            _engine.MainPresenter.EnqueueFrameContext(_renderContext);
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

    private void RenderOffscreen()
    {
        uint2 viewSize = _engine.MainView.Size;
        uint width = Math.Max(1u, viewSize.X);
        uint height = Math.Max(1u, viewSize.Y);
        uint2 targetSize = new(width, height);

        if (_offscreenTarget == null || _offscreenTarget.IsDisposed || _offscreenTargetSize != targetSize)
        {
            DisposeOffscreenTarget();

            _offscreenTarget = _engine.RenderingSystem.CreateTexture(new TextureDesc
            {
                Extent = new Extent3D(width, height, 1u),
                Format = Format.Rgba8Unorm,
                Usage = TextureUsage.ColorAttachment | TextureUsage.Sampled | TextureUsage.TransferSource,
            });
            _offscreenTargetSize = targetSize;
        }

        RenderTarget target = _offscreenTarget.GetRenderTarget();
        bool begun = false;
        try
        {
            _renderContext.BeginFrame();
            begun = true;

            ColorAttachment colorAttachment = new()
            {
                Target = target,
                Load = LoadOp.Clear,
                Store = StoreOp.Store,
                Clear = new Vector4(0f, 0f, 0f, 1f),
            };
            RenderingDesc pass = new()
            {
                Colors = MemoryMarshal.CreateReadOnlySpan(ref colorAttachment, 1),
            };

            using (RenderContext.RenderScope render = _renderContext.BeginRenderPass(pass))
            {
                if (_imGUIRenderer.HasDrawData)
                {
                    _imGUIRenderer.Draw(in render, _renderContext, new Extent2D(width, height));
                }
            }

            _renderContext.Submit();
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

    private void DisposeOffscreenTarget()
    {
        if (_offscreenTarget == null || _offscreenTarget.IsDisposed)
        {
            _offscreenTarget = null;
            return;
        }

        if (_engine.Setting.HasGPU)
        {
            _engine.GraphicsDevice.WaitIdle();
        }
        _offscreenTarget.Dispose();
        _offscreenTarget = null;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        DisposeOffscreenTarget();

        _imGUIInputHandler.Dispose();
        _imGUIRenderer.Dispose();
        _renderContext.Dispose();
    }
}
