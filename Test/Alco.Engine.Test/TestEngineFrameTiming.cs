using System.Diagnostics;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using NUnit.Framework;
using TestFramework;

namespace Alco.Engine.Test;

/// <summary>
/// Verifies frame notification order, wall-clock metrics, and main-loop frame pacing.
/// </summary>
public class TestEngineFrameTiming
{
    /// <summary>
    /// Verifies that submitting enqueued contexts via <see cref="ViewPresenter.EndFrame"/> allows deferred <see cref="RenderGraph.Resize"/> handlers to run without submission callbacks.
    /// </summary>
    [Test]
    public void PresenterSubmissionMarksAttachedRenderGraphBeforeResize()
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc
        {
            Backend = GraphicsBackend.NoGPU,
            Headless = true,
            PipelineCacheDirectory = TestUtility.GetPipelineCacheDirectory(),
        });
        RenderingSystem rendering = new(
            device,
            textureHeapByteCount: 1024 * 1024,
            bufferHeapByteCount: 1024 * 1024,
            shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestUtility.GetShaderCacheDirectory() });
        RenderContext context = new(rendering);
        RenderGraph graph = new(rendering, new Extent2D(64, 64));
        try
        {
            using NoView view = new(new ViewSetting(64, 64, "Render graph resize"));
            using ViewPresenter presenter = new(view, rendering);
            presenter.OnResize += size => graph.Resize(new Extent2D(size.X, size.Y));

            presenter.BeginFrame();
            context.BeginFrame();
            graph.Execute(context);
            presenter.EnqueueFrameContext(context);
            view.DoResize(new uint2(96, 80));
            presenter.EndFrame();

            Assert.That(graph.Viewport, Is.EqualTo(new Extent2D(96, 80)));
        }
        finally
        {
            graph.Dispose();
            context.Dispose();
            rendering.Dispose();
            device.Destroy();
        }
    }

    /// <summary>
    /// Verifies that an exception in <see cref="ViewPresenter.OnBeforePresent"/> discards enqueued contexts cleanly so associated render graphs can resize and continue.
    /// </summary>
    [Test]
    public void PresenterEndFrameDiscardsContextsAndAttachedGraphsOnBeforePresentFailure()
    {
        GPUDevice device = Gpu.CreateDevice(new DeviceDesc
        {
            Backend = GraphicsBackend.NoGPU,
            Headless = true,
            PipelineCacheDirectory = TestUtility.GetPipelineCacheDirectory(),
        });
        RenderingSystem rendering = new(
            device,
            textureHeapByteCount: 1024 * 1024,
            bufferHeapByteCount: 1024 * 1024,
            shaderOptions: new ShaderCompilerOptions { CacheDirectory = TestUtility.GetShaderCacheDirectory() });
        RenderContext context = new(rendering);
        RenderGraph graph = new(rendering, new Extent2D(64, 64));
        try
        {
            using NoView view = new(new ViewSetting(64, 64, "Discard on failure"));
            using ViewPresenter presenter = new(view, rendering);
            presenter.OnBeforePresent += () => throw new InvalidOperationException("Simulated pre-present failure");

            presenter.BeginFrame();
            context.BeginFrame();
            graph.Execute(context);
            presenter.EnqueueFrameContext(context);

            Assert.Throws<InvalidOperationException>(() => presenter.EndFrame());

            graph.Resize(new Extent2D(96, 80));
            Assert.That(graph.Viewport, Is.EqualTo(new Extent2D(96, 80)));

            context.BeginFrame();
            context.Submit();
            rendering.WaitIdle();
        }
        finally
        {
            graph.Dispose();
            context.Dispose();
            rendering.Dispose();
            device.Destroy();
        }
    }

    /// <summary>
    /// Verifies that stable frame intervals produce matching average and low frame rates.
    /// </summary>
    [Test]
    public void ProfilerReportsStableWallClockCadence()
    {
        var profiler = new EngineProfiler();
        long timestamp = 1;
        long frameInterval = Stopwatch.Frequency / 120;
        profiler.Update(timestamp);

        for (int i = 0; i < 100; i++)
        {
            timestamp += frameInterval;
            profiler.Update(timestamp);
        }

        Assert.That(profiler.FPS, Is.EqualTo(120));
        Assert.That(profiler.OnePercentLowFPS, Is.EqualTo(120));
        Assert.That(profiler.FrameTime, Is.EqualTo(1f / 120f).Within(0.00001f));
        Assert.That(profiler.P99FrameTime, Is.EqualTo(1f / 120f).Within(0.00001f));
    }

    /// <summary>
    /// Verifies that rare long frames remain visible in one-percent-low and percentile metrics.
    /// </summary>
    [Test]
    public void ProfilerExposesRareLongFrames()
    {
        var profiler = new EngineProfiler();
        long timestamp = 1;
        long regularFrameInterval = Stopwatch.Frequency / 200;
        long longFrameInterval = Stopwatch.Frequency * 40 / 1000;
        profiler.Update(timestamp);

        for (int i = 0; i < 200; i++)
        {
            timestamp += i < 2 ? longFrameInterval : regularFrameInterval;
            profiler.Update(timestamp);
        }

        Assert.That(profiler.FPS, Is.EqualTo(200));
        Assert.That(profiler.OnePercentLowFPS, Is.EqualTo(25));
        Assert.That(profiler.P99FrameTime, Is.EqualTo(0.04f).Within(0.00001f));
    }

    /// <summary>
    /// Verifies that the frame pacer does not complete target frame boundaries early.
    /// </summary>
    [Test]
    public void FramePacerHonorsTargetCadence()
    {
        var timer = new EngineTimer();
        timer.Start(100);
        var stopwatch = Stopwatch.StartNew();

        for (int i = 0; i < 10; i++)
        {
            timer.WaitForNextFrame();
        }

        Assert.That(stopwatch.Elapsed.TotalMilliseconds, Is.GreaterThanOrEqualTo(90));
    }

    /// <summary>
    /// Verifies that a missed deadline is re-phased instead of producing immediate catch-up frames.
    /// </summary>
    [Test]
    public void FramePacerDoesNotBurstAfterOverrun()
    {
        var timer = new EngineTimer();
        timer.Start(100);

        for (int i = 0; i < 3; i++)
        {
            timer.WaitForNextFrame();
        }

        Thread.Sleep(25);
        timer.WaitForNextFrame();

        var stopwatch = Stopwatch.StartNew();
        timer.WaitForNextFrame();

        Assert.That(stopwatch.Elapsed.TotalMilliseconds, Is.GreaterThanOrEqualTo(5));
    }

    /// <summary>
    /// Verifies that low frame rates (30 FPS and 20 FPS) subdivide frames so simulation advances at real time.
    /// </summary>
    [Test]
    public void HybridTimerPreservesRealTimeAtLowFrameRates()
    {
        var timer = new EngineTimer();
        timer.Start();
        long now = 0;

        long frame30 = (long)Math.Round(EngineTimer.Frequency / 30.0);
        float simulated30 = 0f;
        for (int i = 0; i < 30; i++)
        {
            now += frame30;
            timer.AdvanceFrame(frame30, now, out float updateDelta);
            Assert.That(updateDelta, Is.EqualTo(1f / 30f).Within(0.0005f));

            int steps = 0;
            while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
            {
                Assert.That(physicsDelta, Is.LessThanOrEqualTo(EngineTimer.DefaultMaxPhysicsTickDelta + 0.0001f));
                simulated30 += physicsDelta;
                steps++;
            }

            Assert.That(steps, Is.EqualTo(2));
        }

        Assert.That(simulated30, Is.EqualTo(1f).Within(0.002f));

        timer.Start();
        now = 0;
        long frame20 = (long)Math.Round(EngineTimer.Frequency / 20.0);
        float simulated20 = 0f;
        for (int i = 0; i < 20; i++)
        {
            now += frame20;
            timer.AdvanceFrame(frame20, now, out _);

            int steps = 0;
            while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
            {
                Assert.That(physicsDelta, Is.EqualTo(0.025f).Within(0.0005f));
                simulated20 += physicsDelta;
                steps++;
            }

            Assert.That(steps, Is.EqualTo(2));
        }

        Assert.That(simulated20, Is.EqualTo(1f).Within(0.002f));
    }

    /// <summary>
    /// Verifies that mild drops (50 FPS) and 60Hz VSync jitter run exactly one smooth tick per frame without beats.
    /// </summary>
    [Test]
    public void HybridTimerRunsSingleSmoothStepNear60FpsAndInMildDrops()
    {
        var timer = new EngineTimer();
        timer.Start();
        long now = 0;

        long frame50 = (long)Math.Round(EngineTimer.Frequency / 50.0);
        float simulated50 = 0f;
        for (int i = 0; i < 50; i++)
        {
            now += frame50;
            timer.AdvanceFrame(frame50, now, out _);

            int steps = 0;
            while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
            {
                simulated50 += physicsDelta;
                steps++;
            }

            Assert.That(steps, Is.EqualTo(1));
        }

        Assert.That(simulated50, Is.EqualTo(1f).Within(0.002f));

        // 60Hz VSync jitter alternating 16.2ms / 17.1ms must stay 1-1-1-1 with zero drift.
        timer.Start();
        now = 0;
        long shortJitter = (long)Math.Round(EngineTimer.Frequency * 0.0162);
        long longJitter = (long)Math.Round(EngineTimer.Frequency * 0.0171);
        float simulatedJitter = 0f;
        for (int i = 0; i < 60; i++)
        {
            long dt = (i & 1) == 0 ? shortJitter : longJitter;
            now += dt;
            timer.AdvanceFrame(dt, now, out _);

            int steps = 0;
            while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
            {
                simulatedJitter += physicsDelta;
                steps++;
            }

            Assert.That(steps, Is.EqualTo(1));
        }

        Assert.That(simulatedJitter, Is.EqualTo(30 * (0.0162f + 0.0171f)).Within(0.002f));
    }

    /// <summary>
    /// Verifies that high frame rates remain capped to the nominal 60 Hz fixed tick cadence.
    /// </summary>
    [Test]
    public void HybridTimerCapsTickRateAt60HzUnderHighFrameRates()
    {
        var timer = new EngineTimer();
        timer.Start();
        long now = 0;
        long frame144 = (long)Math.Round(EngineTimer.Frequency / 144.0);
        int totalTicks = 0;
        float simulated = 0f;

        for (int i = 0; i < 144; i++)
        {
            now += frame144;
            timer.AdvanceFrame(frame144, now, out _);

            int frameTicks = 0;
            while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
            {
                Assert.That(physicsDelta, Is.EqualTo(1f / 60f).Within(0.0001f));
                simulated += physicsDelta;
                frameTicks++;
            }

            Assert.That(frameTicks, Is.LessThanOrEqualTo(1));
            totalTicks += frameTicks;
        }

        Assert.That(totalTicks, Is.InRange(59, 61));
        Assert.That(simulated, Is.EqualTo(1f).Within(1f / 60f + 0.001f));
    }

    /// <summary>
    /// Verifies that stalls clamp to MaxFrameDelta and discard excess debt instead of bursting on recovery frames.
    /// </summary>
    [Test]
    public void HybridTimerClampsStallsWithoutLingeringDebt()
    {
        var timer = new EngineTimer();
        timer.Start();

        long stallTicks = EngineTimer.Frequency * 2;
        long now = stallTicks;
        timer.AdvanceFrame(stallTicks, now, out float updateDelta);

        Assert.That(updateDelta, Is.EqualTo(EngineTimer.DefaultMaxFrameDelta).Within(0.0005f));

        int stallSteps = 0;
        float stallSimulated = 0f;
        while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
        {
            stallSimulated += physicsDelta;
            stallSteps++;
        }

        Assert.That(stallSteps, Is.EqualTo(EngineTimer.DefaultMaxPhysicsTicksPerFrame));
        Assert.That(stallSimulated, Is.EqualTo(EngineTimer.DefaultMaxFrameDelta).Within(0.001f));

        // Next normal 60 FPS frame must execute exactly 1 normal tick with no residual catch-up.
        long frame60 = (long)Math.Round(EngineTimer.Frequency / 60.0);
        now += frame60;
        timer.AdvanceFrame(frame60, now, out _);

        int recoverySteps = 0;
        float recoveryDelta = 0f;
        while (timer.TryConsumePhysicsTick(now, out float physicsDelta))
        {
            recoveryDelta += physicsDelta;
            recoverySteps++;
        }

        Assert.That(recoverySteps, Is.EqualTo(1));
        Assert.That(recoveryDelta, Is.EqualTo(1f / 60f).Within(0.0005f));
    }

    /// <summary>
    /// Verifies that the CPU tick budget circuit breaker stops catch-up substeps when simulation itself is slow,
    /// while allowing catch-up when rendering is the bottleneck.
    /// </summary>
    [Test]
    public void HybridTimerCircuitBreakerStopsCpuBoundCatchUpOnly()
    {
        var timer = new EngineTimer();
        timer.Start();

        long frame20 = (long)Math.Round(EngineTimer.Frequency / 20.0);
        long now = frame20;

        // GPU-bound: each tick takes 2ms (projected 4ms <= 16.67ms budget) -> both substeps execute.
        timer.AdvanceFrame(frame20, now, out _);
        int gpuBoundSteps = 0;
        long gpuTickCost = (long)Math.Round(EngineTimer.Frequency * 0.002);
        while (timer.TryConsumePhysicsTick(now, out _))
        {
            gpuBoundSteps++;
            now += gpuTickCost;
        }

        Assert.That(gpuBoundSteps, Is.EqualTo(2));

        // CPU-bound: first tick takes 12ms (projected 24ms > 16.67ms budget) -> circuit-breaks before step 2.
        now += frame20;
        timer.AdvanceFrame(frame20, now, out _);
        int cpuBoundSteps = 0;
        long cpuTickCost = (long)Math.Round(EngineTimer.Frequency * 0.012);
        while (timer.TryConsumePhysicsTick(now, out _))
        {
            cpuBoundSteps++;
            now += cpuTickCost;
        }

        Assert.That(cpuBoundSteps, Is.EqualTo(1));
    }
}
