using System.Numerics;
using Alco.Graphics;
using Alco.Rendering;
using BenchmarkDotNet.Attributes;
using BenchmarkFramework;

namespace Alco.Engine.Benchmark;

/// <summary>
/// Benchmarks immediate-mode <see cref="SpriteBatch2D"/> against GPU-driven <see cref="SpriteScene2D"/>.
/// </summary>
[CustomConfigParam(8, 50, 128)]
public class BenchmarkRenderer
{
    private const int SpriteCount = 10000;
    private const uint TargetWidth = 1920;
    private const uint TargetHeight = 1080;

    private readonly GameEngine _engine;
    private readonly Texture _texture;
    private readonly Texture _target;
    private readonly Camera2D _camera;
    private readonly RenderPassSignature _passSignature;
    private readonly List<GpuInstancePool<SpriteSceneInstance>.Registration> _sceneHandles = new(SpriteCount);

    private RenderContext _context = null!;
    private SpriteBatch2D _spriteBatch = null!;
    private SpriteScene2D _spriteScene = null!;

    /// <summary>
    /// Creates the engine, texture, camera, and render target used by the benchmarks.
    /// </summary>
    public BenchmarkRenderer()
    {
        _engine = new GameEngine(GameEngineSetting.CreateGPUWithoutView());
        RenderingSystem renderingSystem = _engine.RenderingSystem;
        _texture = renderingSystem.TextureWhite;
        _target = renderingSystem.CreateTexture(new TextureDesc
        {
            Extent = new Extent3D(TargetWidth, TargetHeight, 1u),
            Format = Format.Rgba16Float,
            Usage = TextureUsage.ColorAttachment | TextureUsage.Sampled,
        });
        _camera = new Camera2D { Size = Vector2.One, Near = -100f, Far = 100f };
        _passSignature = new RenderPassSignature([Format.Rgba16Float]);
    }

    /// <summary>
    /// Initializes the render context, immediate sprite batcher, and persistent GPU-driven sprite scene.
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        RenderingSystem renderingSystem = _engine.RenderingSystem;
        _context = new RenderContext(renderingSystem, frameDataByteCount: 512 * 1024);
        _spriteBatch = new SpriteBatch2D(renderingSystem);
        _spriteScene = new SpriteScene2D(renderingSystem);

        Shader sceneShader = AlcoSprite2DShaders.ComposeSpriteSceneSurface(
            renderingSystem.Shaders,
            AlcoSprite2DShaders.SpriteSceneSurfaceStandardModule,
            "BenchmarkSpriteScene");
        Material sceneMaterial = sceneShader.CreateMaterial("BenchmarkSpriteSceneMat", false);
        uint bucketId = _spriteScene.RegisterBucket(new SpriteSceneBucketDesc(0, sceneMaterial, DepthStencilState.None));

        SpriteSceneInstance instance = new()
        {
            Position = Vector2.Zero,
            Rotation = Rotation2D.Identity,
            Scale = Vector2.One,
            Depth = 0f,
            Color = Vector4.One,
            UvRect = Rect.One,
            TextureId = _texture.SampledIndex,
            Flags = SpriteSceneInstance.PackFlags(SpriteSceneSamplerMode.LinearClamp),
        };
        for (int i = 0; i < SpriteCount; i++)
        {
            _sceneHandles.Add(_spriteScene.RegisterDeferred(bucketId, in instance, _texture));
        }
        _spriteScene.Flush();
    }

    /// <summary>
    /// Releases GPU resources allocated for the benchmark run.
    /// </summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _engine.GraphicsDevice.WaitIdle();
        for (int i = 0; i < _sceneHandles.Count; i++)
        {
            _sceneHandles[i].Dispose();
        }
        _sceneHandles.Clear();
        _spriteScene.Dispose();
        _spriteBatch.Dispose();
        _context.Dispose();
        _target.Dispose();
        _engine.Dispose();
    }

    /// <summary>
    /// Benchmarks immediate-mode submission of 10,000 sprites via <see cref="SpriteBatch2D"/>.
    /// </summary>
    [Benchmark]
    public void ImmediateSpriteBatch2D()
    {
        _engine.RenderingSystem.Tick();
        _spriteBatch.Begin();
        for (int i = 0; i < SpriteCount; i++)
        {
            _spriteBatch.DrawSprite(_texture, Vector2.Zero, Rotation2D.Identity, Vector2.One, Rect.One, ColorFloat.White);
        }

        _context.BeginFrame();
        _spriteBatch.Upload(_context);
        RenderingDesc passDesc = new()
        {
            Colors = [new ColorAttachment { Target = _target, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = new Vector4(0f, 0f, 0f, 1f) }],
        };
        using (RenderContext.RenderScope render = _context.BeginRenderPass(passDesc, _passSignature))
        {
            render.SetViewport(new Viewport { Width = TargetWidth, Height = TargetHeight });
            render.SetScissor(new Scissor { Width = TargetWidth, Height = TargetHeight });
            _spriteBatch.Record(_context, in render, _camera);
        }
        _context.Submit();
    }

    /// <summary>
    /// Benchmarks GPU-culled indirect drawing of 10,000 persistent sprites via <see cref="SpriteScene2D"/>.
    /// </summary>
    [Benchmark]
    public void GpuDrivenSpriteScene2D()
    {
        _engine.RenderingSystem.Tick();
        _context.BeginFrame();
        _spriteScene.PrepareAndCull(_context, _camera.GetViewport(), cullMargin: 0f);
        RenderingDesc passDesc = new()
        {
            Colors = [new ColorAttachment { Target = _target, Load = LoadOp.Clear, Store = StoreOp.Store, Clear = new Vector4(0f, 0f, 0f, 1f) }],
        };
        using (RenderContext.RenderScope render = _context.BeginRenderPass(passDesc, _passSignature))
        {
            render.SetViewport(new Viewport { Width = TargetWidth, Height = TargetHeight });
            render.SetScissor(new Scissor { Width = TargetWidth, Height = TargetHeight });
            _spriteScene.RenderTier(_context, in render, tier: 0, _camera);
        }
        _context.Submit();
    }
}
