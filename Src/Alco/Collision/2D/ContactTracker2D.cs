using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Alco;

/// <summary>A single 2D contact observation keyed by a caller-defined identity.</summary>
public readonly record struct ContactObservation2D<TKey>(TKey Key, object? Target, ContactManifold2D Manifold)
    where TKey : IEquatable<TKey>;

/// <summary>A keyed 2D contact transition with both manifolds and the duration of the observed contact.</summary>
public readonly record struct ContactEvent2D<TKey>(ContactEventPhase Phase, TKey Key, object? Target,
    ContactManifold2D Manifold, ContactManifold2D PreviousManifold, float ElapsedTime, int StepCount)
    where TKey : IEquatable<TKey>
{
    /// <summary>Finds the previous witness with the same feature ID, independent of manifold order.</summary>
    public bool TryGetPreviousPoint(int pointIndex, out ContactPoint2D point)
    {
        if ((uint)pointIndex < (uint)Manifold.PointCount)
        {
            uint id = Manifold[pointIndex].FeatureId;
            for (int i = 0; i < PreviousManifold.PointCount; i++)
            {
                if (PreviousManifold[i].FeatureId != id)
                    continue;
                point = PreviousManifold[i];
                return true;
            }
        }
        point = default;
        return false;
    }
}

/// <summary>Tracks consecutive 2D observations by a caller-defined key.</summary>
public sealed class ContactTracker2D<TKey> where TKey : IEquatable<TKey>
{
    private readonly record struct Active(object? Target, ContactManifold2D Manifold, float ElapsedTime, int StepCount);
    private Dictionary<TKey, Active> _previous = new();
    private Dictionary<TKey, Active> _current = new();

    /// <summary>Reserves both observation tables ahead of the first contact step.</summary>
    public void EnsureCapacity(int capacity)
    {
        _previous.EnsureCapacity(capacity);
        _current.EnsureCapacity(capacity);
    }

    /// <summary>Replaces the output with one event per key. The first observation counts as one full step.</summary>
    public void Step(ReadOnlySpan<ContactObservation2D<TKey>> currentContacts, float deltaTime, List<ContactEvent2D<TKey>> outEvents)
    {
        outEvents.Clear();
        foreach (ref readonly var hit in currentContacts)
        {
            ref var current = ref CollectionsMarshal.GetValueRefOrAddDefault(_current, hit.Key, out bool seen);
            if (seen)
                continue;

            bool stayed = _previous.Remove(hit.Key, out var last);
            Active next = new(hit.Target, hit.Manifold, last.ElapsedTime + deltaTime, last.StepCount + 1);
            current = next;
            outEvents.Add(new(stayed ? ContactEventPhase.Stay : ContactEventPhase.Enter,
                hit.Key, hit.Target, hit.Manifold, last.Manifold, next.ElapsedTime, next.StepCount));
        }

        foreach (var (key, last) in _previous)
        {
            outEvents.Add(new(ContactEventPhase.Exit, key, last.Target,
                default, last.Manifold, last.ElapsedTime, last.StepCount));
        }
        _previous.Clear();
        (_previous, _current) = (_current, _previous);
    }

    /// <summary>Forgets all contacts without emitting exits while retaining capacity.</summary>
    public void Reset()
    {
        _previous.Clear();
        _current.Clear();
    }
}

/// <summary>A contact transition with both manifolds and the duration of the observed contact.</summary>
public readonly record struct ContactEvent2D(ContactEventPhase Phase, ColliderHandle2D Handle, object? Target,
    int SubShapeIndex, ContactManifold2D Manifold, ContactManifold2D PreviousManifold, float ElapsedTime, int StepCount)
{
    /// <summary>Finds the previous witness with the same feature ID, independent of manifold order.</summary>
    public bool TryGetPreviousPoint(int pointIndex, out ContactPoint2D point)
    {
        if ((uint)pointIndex < (uint)Manifold.PointCount)
        {
            uint id = Manifold[pointIndex].FeatureId;
            for (int i = 0; i < PreviousManifold.PointCount; i++)
            {
                if (PreviousManifold[i].FeatureId != id)
                    continue;
                point = PreviousManifold[i];
                return true;
            }
        }
        point = default;
        return false;
    }
}

/// <summary>Tracks consecutive observations by collider generation and subshape.</summary>
public sealed class ContactTracker2D
{
    private readonly record struct Key(ColliderHandle2D Handle, int SubShapeIndex);
    private readonly record struct Active(object? Target, ContactManifold2D Manifold, float ElapsedTime, int StepCount);
    private Dictionary<Key, Active> _previous = new();
    private Dictionary<Key, Active> _current = new();

    /// <summary>Reserves both observation tables ahead of the first contact step.</summary>
    public void EnsureCapacity(int capacity)
    {
        _previous.EnsureCapacity(capacity);
        _current.EnsureCapacity(capacity);
    }

    /// <summary>Replaces the output with one event per key. The first observation counts as one full step.</summary>
    public void Step(ReadOnlySpan<ContactHit2D> currentContacts, float deltaTime, List<ContactEvent2D> outEvents)
    {
        outEvents.Clear();
        foreach (ref readonly var hit in currentContacts)
        {
            Key key = new(hit.Handle, hit.SubShapeIndex);
            ref var current = ref CollectionsMarshal.GetValueRefOrAddDefault(_current, key, out bool seen);
            if (seen)
                continue;

            bool stayed = _previous.Remove(key, out var last);
            Active next = new(hit.Target, hit.Manifold, last.ElapsedTime + deltaTime, last.StepCount + 1);
            current = next;
            outEvents.Add(new(stayed ? ContactEventPhase.Stay : ContactEventPhase.Enter,
                hit.Handle, hit.Target, hit.SubShapeIndex, hit.Manifold, last.Manifold, next.ElapsedTime, next.StepCount));
        }

        foreach (var (key, last) in _previous)
        {
            outEvents.Add(new(ContactEventPhase.Exit, key.Handle, last.Target, key.SubShapeIndex,
                default, last.Manifold, last.ElapsedTime, last.StepCount));
        }
        _previous.Clear();
        (_previous, _current) = (_current, _previous);
    }

    /// <summary>Forgets all contacts without emitting exits while retaining capacity.</summary>
    public void Reset()
    {
        _previous.Clear();
        _current.Clear();
    }
}
