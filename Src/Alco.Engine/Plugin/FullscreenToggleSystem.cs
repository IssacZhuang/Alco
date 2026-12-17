namespace Alco.Engine;

/// <summary>
/// Engine system that toggles the main view between windowed and fullscreen on Alt+Enter.
/// </summary>
public class FullscreenToggleSystem : BaseEngineSystem
{
    private readonly GameEngine _engine;
    private readonly bool _isBorderlessFullscreen;

    /// <summary>
    /// Initializes a new instance of <see cref="FullscreenToggleSystem"/>.
    /// </summary>
    /// <param name="engine">The engine whose main view is toggled.</param>
    /// <param name="isBorderlessFullscreen">Whether to use borderless instead of exclusive fullscreen.</param>
    public FullscreenToggleSystem(GameEngine engine, bool isBorderlessFullscreen)
    {
        _engine = engine;
        _isBorderlessFullscreen = isBorderlessFullscreen;
    }

    /// <inheritdoc/>
    public override void OnUpdate(float delta)
    {
        bool altHeld = _engine.Input.IsKeyPressing(KeyCode.AltLeft)
                    || _engine.Input.IsKeyPressing(KeyCode.AltRight);
        if (!altHeld || !_engine.Input.IsKeyDown(KeyCode.Enter))
        {
            return;
        }

        View view = _engine.MainView;
        bool isFullscreen = view.WindowMode == WindowMode.BorderlessFullscreen
            || view.WindowMode == WindowMode.ExclusiveFullscreen;
        if (isFullscreen)
        {
            view.WindowMode = WindowMode.Normal;
            return;
        }

        view.WindowMode = _isBorderlessFullscreen
            ? WindowMode.BorderlessFullscreen
            : WindowMode.ExclusiveFullscreen;
    }
}
