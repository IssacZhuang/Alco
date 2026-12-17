using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;

namespace Alco.Engine.Test;

/// <summary>
/// Verifies <see cref="FullscreenToggleSystem"/> toggles between windowed and fullscreen modes without clobbering windowed geometry.
/// </summary>
[TestFixture]
public sealed class TestFullscreenToggleSystem
{
    /// <summary>
    /// Verifies that Alt+Enter toggles into borderless fullscreen and returns to normal mode without overwriting window size or position.
    /// </summary>
    [Test]
    public void AltEnterTogglesBorderlessFullscreenWithoutOverwritingWindowedGeometry()
    {
        StubInput input = new();
        using StubPlatform platform = new(input);
        using GameEngine engine = CreateEngine(platform);
        engine.MainView.Size = new uint2(1280, 720);
        engine.MainView.Position = new int2(120, 80);

        FullscreenToggleSystem system = new(engine, isBorderlessFullscreen: true);

        input.SetAltEnter(true);
        system.OnUpdate(0.016f);
        Assert.That(engine.MainView.WindowMode, Is.EqualTo(WindowMode.BorderlessFullscreen));

        system.OnUpdate(0.016f);
        Assert.That(engine.MainView.WindowMode, Is.EqualTo(WindowMode.Normal));
        Assert.That(engine.MainView.Size, Is.EqualTo(new uint2(1280, 720)));
        Assert.That(engine.MainView.Position, Is.EqualTo(new int2(120, 80)));
    }

    /// <summary>
    /// Verifies that Alt+Enter uses exclusive fullscreen when borderless fullscreen is disabled.
    /// </summary>
    [Test]
    public void AltEnterTogglesExclusiveFullscreenWhenConfigured()
    {
        StubInput input = new();
        using StubPlatform platform = new(input);
        using GameEngine engine = CreateEngine(platform);
        FullscreenToggleSystem system = new(engine, isBorderlessFullscreen: false);

        input.SetAltEnter(true);
        system.OnUpdate(0.016f);
        Assert.That(engine.MainView.WindowMode, Is.EqualTo(WindowMode.ExclusiveFullscreen));

        system.OnUpdate(0.016f);
        Assert.That(engine.MainView.WindowMode, Is.EqualTo(WindowMode.Normal));
    }

    /// <summary>
    /// Verifies that pressing Enter without Alt does not alter the window mode.
    /// </summary>
    [Test]
    public void EnterWithoutAltDoesNotToggleWindowMode()
    {
        StubInput input = new();
        using StubPlatform platform = new(input);
        using GameEngine engine = CreateEngine(platform);
        FullscreenToggleSystem system = new(engine, isBorderlessFullscreen: true);

        input.EnterDown = true;
        system.OnUpdate(0.016f);
        Assert.That(engine.MainView.WindowMode, Is.EqualTo(WindowMode.Normal));
    }

    private static GameEngine CreateEngine(Platform platform)
    {
        GameEngineSetting setting = TestEngineSettings.CreateNoGPUWithShaderCache();
        setting.Platform = platform;
        setting.View = new ViewSetting(1280, 720, "Fullscreen Test");
        return new GameEngine(setting);
    }

    private sealed class StubPlatform : ConsolePlatform
    {
        private readonly Input _input;

        public StubPlatform(Input input)
        {
            _input = input;
        }

        public override Input Input => _input;

        public override View CreateView(GPUDevice device, ViewSetting setting)
        {
            return new NoView(setting);
        }
    }

    private sealed class StubInput : NoInput
    {
        public bool AltLeftPressing { get; set; }
        public bool EnterDown { get; set; }

        public void SetAltEnter(bool active)
        {
            AltLeftPressing = active;
            EnterDown = active;
        }

        public override bool IsKeyPressing(KeyCode key) => key == KeyCode.AltLeft && AltLeftPressing;

        public override bool IsKeyDown(KeyCode key) => key == KeyCode.Enter && EnterDown;
    }
}
