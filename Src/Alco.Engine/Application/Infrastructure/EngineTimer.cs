using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Alco.Engine;

/// <summary>
/// Provides monotonic frame timing, hybrid semi-fixed tick scheduling, and optional frame pacing.
/// </summary>
public struct EngineTimer
{
    /// <summary>
    /// Default fixed-tick frequency used by the engine.
    /// </summary>
    public const int DefaultPhysicalTickRate = 60;

    /// <summary>
    /// Default maximum simulation step duration (seconds) before a slow frame splits into substeps.
    /// </summary>
    public const float DefaultMaxPhysicsTickDelta = 1f / 40f;

    /// <summary>
    /// Default maximum elapsed frame duration (seconds) credited after a stall or hitch.
    /// </summary>
    public const float DefaultMaxFrameDelta = 0.1f;

    /// <summary>
    /// Default maximum number of simulation ticks executed within a single frame.
    /// </summary>
    public const int DefaultMaxPhysicsTicksPerFrame = 4;

    /// <summary>
    /// Default per-frame CPU time budget (seconds) for catch-up simulation ticks before circuit-breaking.
    /// </summary>
    public const float DefaultMaxPhysicsTickBudget = 1f / 60f;

    /// <summary>
    /// Frequency of the monotonic timestamp source.
    /// </summary>
    public static readonly long Frequency = Stopwatch.Frequency;

    /// <summary>
    /// Timestamp threshold used to reset the timer before its counters can overflow.
    /// </summary>
    public static readonly long MaxTimerTick = long.MaxValue / 2;

    private static readonly long SleepReserveTicks = Math.Max(1, Frequency / 1000);
    private static readonly long MaxSnapToleranceTicks = Math.Max(1, Frequency / 1000);

    private readonly Stopwatch _stopwatch;

    private long _physicsTickInterval;
    private long _maxPhysicsTickInterval;
    private long _maxFrameInterval;
    private long _maxPhysicsTickBudgetTicks;
    private long _snapToleranceTicks;
    private long _updateTickTimer;
    private long _physicsTickTimer;
    private long _frameIntervalTick;
    private long _nextFrameDeadlineTick;
    private long _tickBudgetStartTick;
    private float _physicsDeltaTime;
    private float _maxPhysicsTickDelta;
    private float _maxFrameDelta;
    private float _maxPhysicsTickBudget;
    private float _gameSpeed;
    private float _pendingStepDeltaTime;
    private int _physicsTickRate;
    private int _maxPhysicsTicksPerFrame;
    private int _pendingTicksThisFrame;
    private int _ticksExecutedThisFrame;

    /// <summary>
    /// Gets or sets the multiplier applied to update and fixed-tick delta times.
    /// </summary>
    public float GameSpeed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _gameSpeed;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => _gameSpeed = value;
    }

    /// <summary>
    /// Gets the nominal fixed-tick delta time in seconds, scaled by <see cref="GameSpeed"/>.
    /// </summary>
    public readonly float PhysicsDeltaTime
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _physicsDeltaTime * _gameSpeed;
    }

    /// <summary>
    /// Gets or sets the nominal simulation tick frequency ceiling in hertz.
    /// </summary>
    public int PhysicsTickRate
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _physicsTickRate;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Physics tick rate must be positive.");
            }
            _physicsTickRate = value;
            _physicsTickInterval = Math.Max(1, Frequency / _physicsTickRate);
            _physicsDeltaTime = 1f / _physicsTickRate;
            _snapToleranceTicks = Math.Min(MaxSnapToleranceTicks, _physicsTickInterval / 8);
        }
    }

    /// <summary>
    /// Gets or sets the maximum single-tick duration (seconds) before low-FPS frames subdivide into multiple substeps.
    /// </summary>
    public float MaxPhysicsTickDelta
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _maxPhysicsTickDelta;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (value <= 0f || !float.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Max physics tick delta must be a positive finite number.");
            }
            _maxPhysicsTickDelta = value;
            _maxPhysicsTickInterval = Math.Max(1, (long)Math.Round(Frequency * (double)value));
        }
    }

    /// <summary>
    /// Gets or sets the maximum wall-clock duration (seconds) credited to a single frame after a hitch or stall.
    /// </summary>
    public float MaxFrameDelta
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _maxFrameDelta;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (value <= 0f || !float.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Max frame delta must be a positive finite number.");
            }
            _maxFrameDelta = value;
            _maxFrameInterval = Math.Max(1, (long)Math.Round(Frequency * (double)value));
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of simulation ticks allowed within a single frame.
    /// </summary>
    public int MaxPhysicsTicksPerFrame
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _maxPhysicsTicksPerFrame;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Max physics ticks per frame must be positive.");
            }
            _maxPhysicsTicksPerFrame = value;
        }
    }

    /// <summary>
    /// Gets or sets the CPU time budget (seconds) for catch-up simulation ticks in a frame; values less than or equal to zero disable the circuit breaker.
    /// </summary>
    public float MaxPhysicsTickBudget
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _maxPhysicsTickBudget;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (!float.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Max physics tick budget must be finite.");
            }
            _maxPhysicsTickBudget = value;
            _maxPhysicsTickBudgetTicks = value > 0f
                ? Math.Max(1, (long)Math.Round(Frequency * (double)value))
                : 0;
        }
    }

    /// <summary>
    /// Initializes a new engine timer with a 60 hertz tick ceiling and 40 hertz substep threshold.
    /// </summary>
    public EngineTimer()
    {
        _stopwatch = new Stopwatch();
        _physicsTickRate = DefaultPhysicalTickRate;
        _physicsTickInterval = Math.Max(1, Frequency / DefaultPhysicalTickRate);
        _physicsDeltaTime = 1f / DefaultPhysicalTickRate;
        _snapToleranceTicks = Math.Min(MaxSnapToleranceTicks, _physicsTickInterval / 8);
        _maxPhysicsTickDelta = DefaultMaxPhysicsTickDelta;
        _maxPhysicsTickInterval = Math.Max(1, (long)Math.Round(Frequency * (double)DefaultMaxPhysicsTickDelta));
        _maxFrameDelta = DefaultMaxFrameDelta;
        _maxFrameInterval = Math.Max(1, (long)Math.Round(Frequency * (double)DefaultMaxFrameDelta));
        _maxPhysicsTicksPerFrame = DefaultMaxPhysicsTicksPerFrame;
        _maxPhysicsTickBudget = DefaultMaxPhysicsTickBudget;
        _maxPhysicsTickBudgetTicks = Math.Max(1, (long)Math.Round(Frequency * (double)DefaultMaxPhysicsTickBudget));
        _updateTickTimer = 0;
        _physicsTickTimer = 0;
        _frameIntervalTick = 0;
        _nextFrameDeadlineTick = 0;
        _tickBudgetStartTick = 0;
        _gameSpeed = 1f;
        _pendingStepDeltaTime = 0f;
        _pendingTicksThisFrame = 0;
        _ticksExecutedThisFrame = 0;
    }

    /// <summary>
    /// Samples elapsed frame time and plans the simulation substeps to run during this frame.
    /// Call <see cref="TryConsumePhysicsTick"/> in a loop to execute each planned step.
    /// </summary>
    /// <param name="updateDeltaTime">Clamped frame elapsed time in seconds, scaled by <see cref="GameSpeed"/>.</param>
    public void BeginFrame(out float updateDeltaTime)
    {
        long elapsedTicks = _stopwatch.ElapsedTicks;
        long deltaTicks = elapsedTicks - _updateTickTimer;
        _updateTickTimer = elapsedTicks;

        AdvanceFrame(deltaTicks, elapsedTicks, out updateDeltaTime);
        PreventTimerOverflow(elapsedTicks);
    }

    /// <summary>
    /// Consumes the next planned simulation tick for the current frame, respecting the CPU tick budget circuit breaker.
    /// </summary>
    /// <param name="physicsDeltaTime">Elapsed simulation time for this step in seconds, scaled by <see cref="GameSpeed"/>.</param>
    /// <returns>True if another simulation tick should run this frame; otherwise false.</returns>
    public bool TryConsumePhysicsTick(out float physicsDeltaTime)
    {
        return TryConsumePhysicsTick(_stopwatch.ElapsedTicks, out physicsDeltaTime);
    }

    internal void AdvanceFrame(long deltaTicks, long nowTicks, out float updateDeltaTime)
    {
        long clampedDeltaTicks = Math.Clamp(deltaTicks, 0, _maxFrameInterval);
        updateDeltaTime = (float)clampedDeltaTicks * _gameSpeed / Frequency;

        _physicsTickTimer += clampedDeltaTicks;
        _tickBudgetStartTick = nowTicks;
        _ticksExecutedThisFrame = 0;

        long snapThreshold = Math.Max(1, _physicsTickInterval - _snapToleranceTicks);
        if (clampedDeltaTicks < snapThreshold)
        {
            // High FPS (> tick rate): preserve fixed-step cadence with fractional accumulator carry.
            if (_physicsTickTimer < _physicsTickInterval)
            {
                _pendingTicksThisFrame = 0;
                _pendingStepDeltaTime = 0f;
                return;
            }

            _physicsTickTimer -= _physicsTickInterval;
            if (_physicsTickTimer >= _physicsTickInterval)
            {
                _physicsTickTimer %= _physicsTickInterval;
            }
            _pendingTicksThisFrame = 1;
            _pendingStepDeltaTime = _physicsDeltaTime * _gameSpeed;
            return;
        }

        // At or below tick rate (including 59.94Hz VSync jitter): drain cleanly in 1..N equal substeps.
        long effectiveMaxStep = Math.Max(_physicsTickInterval, _maxPhysicsTickInterval);
        long maxConsumableTicks = Math.Min(_maxFrameInterval, effectiveMaxStep * _maxPhysicsTicksPerFrame);
        long totalTicks = Math.Min(_physicsTickTimer, maxConsumableTicks);
        _physicsTickTimer = 0;

        int steps = (int)((totalTicks + effectiveMaxStep - 1) / effectiveMaxStep);
        steps = Math.Clamp(steps, 1, _maxPhysicsTicksPerFrame);
        _pendingTicksThisFrame = steps;
        _pendingStepDeltaTime = (float)totalTicks * _gameSpeed / (Frequency * steps);
    }

    internal bool TryConsumePhysicsTick(long nowTicks, out float physicsDeltaTime)
    {
        if (_pendingTicksThisFrame <= 0)
        {
            physicsDeltaTime = 0f;
            return false;
        }

        if (_ticksExecutedThisFrame > 0 && _maxPhysicsTickBudgetTicks > 0)
        {
            long elapsedTickWork = Math.Max(0, nowTicks - _tickBudgetStartTick);
            // Predict total tick duration including this next substep using the average duration so far.
            if ((Int128)elapsedTickWork * (_ticksExecutedThisFrame + 1) > (Int128)_maxPhysicsTickBudgetTicks * _ticksExecutedThisFrame)
            {
                _pendingTicksThisFrame = 0;
                physicsDeltaTime = 0f;
                return false;
            }
        }

        _pendingTicksThisFrame--;
        _ticksExecutedThisFrame++;
        physicsDeltaTime = _pendingStepDeltaTime;
        return true;
    }

    /// <summary>
    /// Restarts timing and configures optional frame pacing.
    /// </summary>
    /// <param name="targetFrameRate">Target frame rate, or a value less than or equal to zero for unlimited frames.</param>
    public void Start(int targetFrameRate = 0)
    {
        _stopwatch.Restart();
        _updateTickTimer = 0;
        _physicsTickTimer = 0;
        _tickBudgetStartTick = 0;
        _pendingTicksThisFrame = 0;
        _ticksExecutedThisFrame = 0;
        _pendingStepDeltaTime = 0f;
        _frameIntervalTick = targetFrameRate > 0
            ? Math.Max(1, Frequency / targetFrameRate)
            : 0;
        _nextFrameDeadlineTick = _frameIntervalTick;
    }

    /// <summary>
    /// Updates the target frame rate without restarting the stopwatch. Safe to call mid-loop;
    /// the next frame boundary is re-based on the current timestamp, so no single-frame hitch occurs.
    /// </summary>
    /// <param name="targetFrameRate">Target frame rate, or a value less than or equal to zero for unlimited frames.</param>
    public void SetTargetFrameRate(int targetFrameRate)
    {
        _frameIntervalTick = targetFrameRate > 0
            ? Math.Max(1, Frequency / targetFrameRate)
            : 0;
        _nextFrameDeadlineTick = _frameIntervalTick > 0
            ? _stopwatch.ElapsedTicks + _frameIntervalTick
            : 0;
    }

    /// <summary>
    /// Waits for the next configured frame boundary without allocating.
    /// </summary>
    internal void WaitForNextFrame()
    {
        if (_frameIntervalTick <= 0)
        {
            return;
        }

        long deadline = _nextFrameDeadlineTick;
        long beforeWait = _stopwatch.ElapsedTicks;
        bool missedDeadline = beforeWait >= deadline;

        long now = beforeWait;
        while (now < deadline)
        {
            long remainingTicks = deadline - now;
            if (remainingTicks > SleepReserveTicks)
            {
                long sleepTicks = remainingTicks - SleepReserveTicks;
                int sleepMilliseconds = (int)(sleepTicks * 1000 / Frequency);
                if (sleepMilliseconds > 0)
                {
                    Thread.Sleep(sleepMilliseconds);
                }
                else
                {
                    Thread.Yield();
                }
            }
            else
            {
                Thread.SpinWait(64);
            }

            now = _stopwatch.ElapsedTicks;
        }

        long lateness = now - deadline;
        _nextFrameDeadlineTick = missedDeadline || lateness > SleepReserveTicks
            ? now + _frameIntervalTick
            : deadline + _frameIntervalTick;
    }

    private void PreventTimerOverflow(long elapsedTicks)
    {
        if (elapsedTicks <= MaxTimerTick)
        {
            return;
        }

        _stopwatch.Restart();
        _updateTickTimer = 0;
        _physicsTickTimer = 0;
        _tickBudgetStartTick = 0;
        _nextFrameDeadlineTick = _frameIntervalTick;
    }
}
