using System;
using System.Collections.Generic;
using System.Numerics;

namespace Alco.Test.Collision;

/// <summary>Verifies contact history, identity and steady-state storage reuse.</summary>
public class TestContactTracker
{

    /// <summary>Exercises simultaneous keys, reordered features, replacement, exit and re-entry.</summary>
    [Test]
    public void Transitions2D()
    {
        ContactTracker2D tracker = new();
        List<ContactEvent2D> events = new();
        object target = new();
        ContactPoint2D p = new() { FeatureId = 10, PointOnA = Vector2.UnitX };
        ContactPoint2D q = new() { FeatureId = 20, PointOnA = Vector2.UnitY };
        ContactManifold2D before = new(Vector2.UnitX, [p, q]);
        ContactManifold2D after = new(Vector2.UnitX, [q, p with { FeatureId = 30 }]);
        ContactHit2D a = new(new(5, 1), target, 0, before);
        ContactHit2D b = a with { SubShapeIndex = 1 };
        ContactHit2D c = a with { Handle = new(5, 2) };

        tracker.Step([a, b, a], 0.25f, events);
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[0].PreviousManifold.PointCount, Is.Zero);
        Assert.That(events[0].StepCount, Is.EqualTo(1));
        Assert.That(events[0].ElapsedTime, Is.EqualTo(0.25f));
        tracker.Step([a with { Manifold = after }, c], 0.5f, events);
        Assert.That(events, Has.Count.EqualTo(3));
        var stay = events[0];
        Assert.That(stay.Phase, Is.EqualTo(ContactEventPhase.Stay));
        Assert.That(stay.PreviousManifold.Point0, Is.EqualTo(p));
        Assert.That(stay.TryGetPreviousPoint(0, out var old), Is.True);
        Assert.That(old, Is.EqualTo(q));
        Assert.That(stay.TryGetPreviousPoint(1, out _), Is.False);
        Assert.That(stay.StepCount, Is.EqualTo(2));
        Assert.That(stay.ElapsedTime, Is.EqualTo(0.75f));
        Assert.That(events[1].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[1].Handle, Is.EqualTo(c.Handle));
        Assert.That(events[2].Phase, Is.EqualTo(ContactEventPhase.Exit));
        Assert.That(events[2].Target, Is.SameAs(target));
        Assert.That(events[2].SubShapeIndex, Is.EqualTo(1));
        Assert.That(events[2].ElapsedTime, Is.EqualTo(0.25f));
        Assert.That(events[2].PreviousManifold.PointCount, Is.EqualTo(2));
        Assert.That(events[2].Manifold.PointCount, Is.Zero);
        tracker.Step([], 1, events);
        Assert.That(events, Has.Count.EqualTo(2));
        tracker.Step([a], 0.125f, events);
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[0].StepCount, Is.EqualTo(1));
        tracker.Reset();
        tracker.Step([a], 1, events);
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        tracker.Reset();
        tracker.Step([], 1, events);
        Assert.That(events, Is.Empty);
    }

    /// <summary>Checks steady-state allocations with changing contact membership.</summary>
    [Test]
    public void SteadyState2D()
    {
        ContactTracker2D tracker = new();
        List<ContactEvent2D> events = new(16);
        ContactHit2D[] hits = new ContactHit2D[12];
        for (int i = 0; i < hits.Length; i++)
            hits[i] = new(new(i, 1), this, i, default);
        for (int pass = 0; pass < 2; pass++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 512; i++)
                tracker.Step(hits.AsSpan(i % 3, 10), 0.01f, events);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            if (pass > 0)
                Assert.That(bytes, Is.Zero);
        }
    }

    /// <summary>Exercises simultaneous keys, reordered features, replacement, exit and re-entry.</summary>
    [Test]
    public void Transitions3D()
    {
        ContactTracker3D tracker = new();
        List<ContactEvent3D> events = new();
        object target = new();
        ContactPoint3D p = new() { FeatureId = 10, PointOnA = Vector3.UnitX };
        ContactPoint3D q = new() { FeatureId = 20, PointOnA = Vector3.UnitY };
        ContactManifold3D before = new(Vector3.UnitX, [p, q]);
        ContactManifold3D after = new(Vector3.UnitX, [q, p with { FeatureId = 30 }]);
        ContactHit3D a = new(new(5, 1), target, 0, before);
        ContactHit3D b = a with { SubShapeIndex = 1 };
        ContactHit3D c = a with { Handle = new(5, 2) };

        tracker.Step([a, b, a], 0.25f, events);
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[0].PreviousManifold.PointCount, Is.Zero);
        Assert.That(events[0].StepCount, Is.EqualTo(1));
        Assert.That(events[0].ElapsedTime, Is.EqualTo(0.25f));
        tracker.Step([a with { Manifold = after }, c], 0.5f, events);
        Assert.That(events, Has.Count.EqualTo(3));
        var stay = events[0];
        Assert.That(stay.Phase, Is.EqualTo(ContactEventPhase.Stay));
        Assert.That(stay.PreviousManifold.Point0, Is.EqualTo(p));
        Assert.That(stay.TryGetPreviousPoint(0, out var old), Is.True);
        Assert.That(old, Is.EqualTo(q));
        Assert.That(stay.TryGetPreviousPoint(1, out _), Is.False);
        Assert.That(stay.StepCount, Is.EqualTo(2));
        Assert.That(stay.ElapsedTime, Is.EqualTo(0.75f));
        Assert.That(events[1].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[1].Handle, Is.EqualTo(c.Handle));
        Assert.That(events[2].Phase, Is.EqualTo(ContactEventPhase.Exit));
        Assert.That(events[2].Target, Is.SameAs(target));
        Assert.That(events[2].SubShapeIndex, Is.EqualTo(1));
        Assert.That(events[2].ElapsedTime, Is.EqualTo(0.25f));
        Assert.That(events[2].PreviousManifold.PointCount, Is.EqualTo(2));
        Assert.That(events[2].Manifold.PointCount, Is.Zero);
        tracker.Step([], 1, events);
        Assert.That(events, Has.Count.EqualTo(2));
        tracker.Step([a], 0.125f, events);
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[0].StepCount, Is.EqualTo(1));
        tracker.Reset();
        tracker.Step([a], 1, events);
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        tracker.Reset();
        tracker.Step([], 1, events);
        Assert.That(events, Is.Empty);
    }

    /// <summary>Checks steady-state allocations with changing contact membership.</summary>
    [Test]
    public void SteadyState3D()
    {
        ContactTracker3D tracker = new();
        List<ContactEvent3D> events = new(16);
        ContactHit3D[] hits = new ContactHit3D[12];
        for (int i = 0; i < hits.Length; i++)
            hits[i] = new(new(i, 1), this, i, default);
        tracker.EnsureCapacity(16);
        for (int pass = 0; pass < 2; pass++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 512; i++)
                tracker.Step(hits.AsSpan(i % 3, 10), 0.01f, events);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            if (pass > 0)
                Assert.That(bytes, Is.Zero);
        }
    }

    /// <summary>Verifies keyed 2D contact transitions, previous-point lookup, reset, and zero steady-state allocations.</summary>
    [Test]
    public void KeyedTransitionsAndSteadyState2D()
    {
        ContactTracker2D<int> tracker = new();
        tracker.EnsureCapacity(16);
        List<ContactEvent2D<int>> events = new(16);
        object target = new();
        ContactPoint2D p = new() { FeatureId = 10, PointOnA = Vector2.UnitX };
        ContactPoint2D q = new() { FeatureId = 20, PointOnA = Vector2.UnitY };
        ContactManifold2D before = new(Vector2.UnitX, [p, q]);
        ContactManifold2D after = new(Vector2.UnitX, [q, p with { FeatureId = 30 }]);

        ContactObservation2D<int> a = new(101, target, before);
        ContactObservation2D<int> b = new(102, target, before);
        tracker.Step([a, b, a], 0.25f, events);
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[0].Key, Is.EqualTo(101));

        tracker.Step([a with { Manifold = after }], 0.5f, events);
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Stay));
        Assert.That(events[0].ElapsedTime, Is.EqualTo(0.75f));
        Assert.That(events[0].StepCount, Is.EqualTo(2));
        Assert.That(events[0].TryGetPreviousPoint(0, out var old), Is.True);
        Assert.That(old, Is.EqualTo(q));
        Assert.That(events[0].TryGetPreviousPoint(1, out _), Is.False);
        Assert.That(events[1].Phase, Is.EqualTo(ContactEventPhase.Exit));
        Assert.That(events[1].Key, Is.EqualTo(102));

        tracker.Reset();
        tracker.Step([], 1f, events);
        Assert.That(events, Is.Empty);

        ContactObservation2D<int>[] obs = new ContactObservation2D<int>[12];
        for (int i = 0; i < obs.Length; i++)
            obs[i] = new(i, this, default);
        for (int pass = 0; pass < 2; pass++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 256; i++)
                tracker.Step(obs.AsSpan(i % 3, 10), 0.01f, events);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            if (pass > 0)
                Assert.That(bytes, Is.Zero);
        }
    }

    /// <summary>Verifies keyed 3D contact transitions, previous-point lookup, reset, and zero steady-state allocations.</summary>
    [Test]
    public void KeyedTransitionsAndSteadyState3D()
    {
        ContactTracker3D<int> tracker = new();
        tracker.EnsureCapacity(16);
        List<ContactEvent3D<int>> events = new(16);
        object target = new();
        ContactPoint3D p = new() { FeatureId = 10, PointOnA = Vector3.UnitX };
        ContactPoint3D q = new() { FeatureId = 20, PointOnA = Vector3.UnitY };
        ContactManifold3D before = new(Vector3.UnitX, [p, q]);
        ContactManifold3D after = new(Vector3.UnitX, [q, p with { FeatureId = 30 }]);

        ContactObservation3D<int> a = new(201, target, before);
        ContactObservation3D<int> b = new(202, target, before);
        tracker.Step([a, b, a], 0.25f, events);
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Enter));
        Assert.That(events[0].Key, Is.EqualTo(201));

        tracker.Step([a with { Manifold = after }], 0.5f, events);
        Assert.That(events, Has.Count.EqualTo(2));
        Assert.That(events[0].Phase, Is.EqualTo(ContactEventPhase.Stay));
        Assert.That(events[0].ElapsedTime, Is.EqualTo(0.75f));
        Assert.That(events[0].StepCount, Is.EqualTo(2));
        Assert.That(events[0].TryGetPreviousPoint(0, out var old), Is.True);
        Assert.That(old, Is.EqualTo(q));
        Assert.That(events[0].TryGetPreviousPoint(1, out _), Is.False);
        Assert.That(events[1].Phase, Is.EqualTo(ContactEventPhase.Exit));
        Assert.That(events[1].Key, Is.EqualTo(202));

        tracker.Reset();
        tracker.Step([], 1f, events);
        Assert.That(events, Is.Empty);

        ContactObservation3D<int>[] obs = new ContactObservation3D<int>[12];
        for (int i = 0; i < obs.Length; i++)
            obs[i] = new(i, this, default);
        for (int pass = 0; pass < 2; pass++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 256; i++)
                tracker.Step(obs.AsSpan(i % 3, 10), 0.01f, events);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            if (pass > 0)
                Assert.That(bytes, Is.Zero);
        }
    }
}
