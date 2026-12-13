using Alco.Graphics.LowLevel;

namespace Alco.Engine;

/// <summary>
/// Hosts the engine main loop without a window or operating-system input source.
/// </summary>
public class ConsolePlatform : Platform
{
    private readonly NoInput _input = new();
    private EngineTimer _timer;
    private bool _isStopped;

    /// <inheritdoc/>
    public override int TargetFrameRate
    {
        get => base.TargetFrameRate;
        set
        {
            base.TargetFrameRate = value;
            _timer.SetTargetFrameRate(value);
        }
    }

    /// <inheritdoc/>
    public override Input Input => _input;

    /// <summary>
    /// Initializes a new console platform.
    /// </summary>
    public ConsolePlatform()
    {
        _timer = new EngineTimer();
    }

    /// <inheritdoc/>
    public override void CloseView(View window)
    {
    }

    /// <inheritdoc/>
    public override View CreateView(GPUDevice device, ViewSetting setting)
    {
        return new NoView(setting);
    }

    /// <inheritdoc/>
    public override void RunMainLoop(bool runOnce)
    {
        if (runOnce)
        {
            _timer.Start();
            _timer.BeginFrame(out float updateDeltaTime);
            DoTick(_timer.PhysicsDeltaTime);
            DoUpdate(updateDeltaTime);
            return;
        }

        _timer.Start(TargetFrameRate);
        while (!_isStopped)
        {
            _timer.BeginFrame(out float updateDeltaTime);

            while (_timer.TryConsumePhysicsTick(out float physicsDeltaTime))
            {
                DoTick(physicsDeltaTime);
            }

            DoUpdate(updateDeltaTime);
            _timer.WaitForNextFrame();
        }
    }

    /// <inheritdoc/>
    public override void StopMainLoop()
    {
        _isStopped = true;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
    }
}
