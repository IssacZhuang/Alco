using System.Numerics;
using System.Runtime.InteropServices;
using Alco;
using Alco.Engine;
using Alco.Graphics;
using Alco.Rendering;

/// <summary>Sandbox demonstrating rendering two windows with independent RenderGraphs, Bloom, and Tonemap.</summary>
public class Game : GameEngine
{
    private readonly View _window2;
    private readonly ViewPresenter _presenter2;
    private readonly WindowPipeline _pipeline1;
    private readonly WindowPipeline _pipeline2;

    /// <summary>Initializes the main window pipeline and the secondary window.</summary>
    /// <param name="setting">Engine settings for the game instance.</param>
    public Game(GameEngineSetting setting) : base(setting)
    {
        _pipeline1 = new WindowPipeline(RenderingSystem, MainView.Size.X, MainView.Size.Y, "MainWindow");

        _window2 = CreateView(new ViewSetting
        {
            Title = "window_2",
            Width = 720,
            Height = 405,
            VSync = false,
        });
        _presenter2 = CreateViewPresenter(_window2);
        _pipeline2 = new WindowPipeline(RenderingSystem, _window2.Size.X, _window2.Size.Y, "Window2");

        MainView.Position = new Vector2(276, 258);
        _window2.Position = new Vector2(889, 410);
    }

    /// <inheritdoc />
    protected override void OnUpdate(float delta)
    {
        if (Input.IsKeyDown(KeyCode.Escape))
        {
            Stop();
            return;
        }

        _presenter2.BeginFrame();
        _pipeline2.Render(_presenter2, _window2, RenderingSystem.TextureWhite, delta);
        _presenter2.EndFrame();

        _pipeline1.Render(MainPresenter, MainView, RenderingSystem.TextureWhite, delta);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        GraphicsDevice.WaitIdle();
        _pipeline2.Dispose();
        _pipeline1.Dispose();
        _presenter2.Dispose();
        _window2.Close();
        base.Dispose();
    }

    private static Vector2 ScreenToWorld(Vector2 monitorSize, Vector2 windowPos, Vector2 windowSize)
    {
        float x = windowPos.X + windowSize.X * 0.5f - monitorSize.X * 0.5f;
        float y = monitorSize.Y * 0.5f - windowPos.Y - windowSize.Y * 0.5f;
        return new Vector2(x, y);
    }

    private sealed class WindowPipeline : IDisposable
    {
        private readonly RenderGraph _renderGraph;
        private readonly RenderContext _renderContext;
        private readonly RenderChain _chain = new();
        private readonly Camera2D _camera = new() { Near = -100f, Far = 100f };
        private readonly SpriteBatch2D _batch;
        private readonly SceneNode _sceneNode;
        private readonly RGNode_Bloom _bloomNode;
        private readonly RGNode_Tonemap _tonemapNode;

        public WindowPipeline(RenderingSystem rendering, uint width, uint height, string name)
        {
            Extent2D initialExtent = new(Math.Max(1u, width), Math.Max(1u, height));
            _renderGraph = new RenderGraph(rendering, initialExtent, name);
            _renderContext = new RenderContext(rendering, frameDataByteCount: 512 * 1024);
            _batch = new SpriteBatch2D(rendering);
            _sceneNode = new SceneNode(this, rendering.TextureWhite);
            _bloomNode = new RGNode_Bloom(rendering, _chain, name: $"{name}_Bloom");
            _tonemapNode = new RGNode_Tonemap(rendering, _ => _chain.Current, b => b.Output, name: $"{name}_Tonemap");

            _renderGraph.Use(_sceneNode);
            _renderGraph.Use(_bloomNode);
            _renderGraph.Use(_tonemapNode);
        }

        public void Render(ViewPresenter presenter, View view, Texture spriteTexture, float delta)
        {
            _camera.Size = new Vector2(view.Size.X, view.Size.Y);
            _camera.Transform.Position = ScreenToWorld(new Vector2(1920f, 1080f), view.Position, new Vector2(view.Size.X, view.Size.Y));

            RenderGraphTarget target = presenter.CurrentRenderGraphTarget;
            if (!target.IsValid)
            {
                return;
            }

            _renderGraph.Resize(target.Extent);
            _sceneNode.SpriteTexture = spriteTexture;

            bool begun = false;
            try
            {
                _renderContext.BeginFrame();
                begun = true;
                _renderGraph.Execute(_renderContext, target, delta, outputFinalUsage: RGUsage.ColorAttachment);
                presenter.EnqueueFrameContext(_renderContext);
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

        public void Dispose()
        {
            _renderGraph.Dispose();
            _renderContext.Dispose();
            _batch.Dispose();
        }

        private sealed class SceneNode(WindowPipeline owner, Texture spriteTexture) : RenderGraphNode("HdrScene")
        {
            private RGTexture _hdrTarget;

            public Texture SpriteTexture { get; set; } = spriteTexture;

            protected override void SetupPass(RenderGraphBuilder builder, RenderGraphPassBuilder pass)
            {
                _hdrTarget = builder.CreateTexture(new RGTextureDesc
                {
                    Name = "HdrSceneColor",
                    Format = Format.Rgba16Float,
                });
                pass.Write(_hdrTarget, RGUsage.ColorAttachmentWrite);
                owner._chain.Reset(_hdrTarget);
            }

            protected override void ExecutePass(in RenderGraphContext context)
            {
                RenderContext rc = context.RenderContext;
                Extent2D vp = context.Viewport;

                owner._batch.Begin();
                owner._batch.DrawSprite(
                    SpriteTexture,
                    Vector2.Zero,
                    Rotation2D.Identity,
                    new Vector2(200f, 200f),
                    Rect.One,
                    new ColorFloat(2f, 1.2f, 1.2f, 1f));
                owner._batch.Upload(rc);

                ColorAttachment colorAttachment = new()
                {
                    Target = context.GetRenderTarget(_hdrTarget),
                    Load = LoadOp.Clear,
                    Store = StoreOp.Store,
                    Clear = new Vector4(0f, 0f, 0f, 1f),
                };
                RenderingDesc passDesc = new()
                {
                    Colors = MemoryMarshal.CreateReadOnlySpan(ref colorAttachment, 1),
                };

                using RenderContext.RenderScope render = rc.BeginRenderPass(passDesc);
                render.SetViewport(new Viewport { Width = vp.X, Height = vp.Y });
                render.SetScissor(new Scissor { Width = vp.X, Height = vp.Y });
                owner._batch.Record(rc, in render, owner._camera);
            }
        }
    }
}