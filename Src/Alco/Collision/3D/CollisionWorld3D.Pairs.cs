namespace Alco;

public sealed partial class CollisionWorld3D
{
    private ref struct PairVisitor<TCollector>(Slot[] slots, TCollector collector)
        : IBvhPairVisitor, IBvhAabb3DLeafVisitor
        where TCollector : ICollisionCollector<ColliderPair3D>, allows ref struct
    {
        public TCollector Collector = collector;
        public int DynamicIndex;
        public bool Stopped;

        /// <inheritdoc/>
        public bool OnLeaf(int payload) => OnPair(DynamicIndex, payload);

        /// <inheritdoc/>
        public bool OnPair(int payloadA, int payloadB)
        {
            ref readonly var a = ref slots[payloadA];
            ref readonly var b = ref slots[payloadB];
            if (!a.Enabled || !b.Enabled || !a.Filter.Matches(b.Filter))
                return true;

            // Dynamic leaves include padding. Only emit tight AABB overlaps.
            if (!a.Shape.GetBoundingBox().Intersects(b.Shape.GetBoundingBox()))
                return true;

            Stopped = !Collector.OnHit(new(a.Handle, b.Handle));
            return !Stopped;
        }
    }

    private ref struct ContactPairs<TCollector>(Slot[] slots, TCollector collector)
        : ICollisionCollector<ColliderPair3D>
        where TCollector : ICollisionCollector<ContactPair3D>, allows ref struct
    {
        public TCollector Collector = collector;

        /// <inheritdoc/>
        public bool OnHit(in ColliderPair3D pair)
        {
            if (!Collision3D.TryComputeManifold(slots[pair.A.Index].Shape, slots[pair.B.Index].Shape, out var manifold))
                return true;
            return Collector.OnHit(new(pair.A, pair.B, manifold));
        }
    }

    /// <summary>Visits unique filtered dynamic pairs and optionally dynamic-static overlaps.</summary>
    public void CollectPotentialDynamicPairs<TCollector>(ref TCollector collector, bool includeDynamicStatic = true)
        where TCollector : ICollisionCollector<ColliderPair3D>, allows ref struct
    {
        PairVisitor<TCollector> visitor = new(_slots, collector);
        if (_dynamic.VisitSelfOverlapPairs(ref visitor) && includeDynamicStatic && StaticCount > 0)
        {
            for (int i = 0; i < DynamicCount && !visitor.Stopped; i++)
            {
                int index = _dynamicIds[i];
                if (!_slots[index].Enabled)
                    continue;
                visitor.DynamicIndex = index;
                var bounds = _slots[index].Shape.GetBoundingBox();
                if (_staticDirty)
                    _liveStatic.VisitOverlapAabb(bounds, ref visitor);
                else
                    _static.VisitOverlapAabb(bounds, ref visitor);
            }
        }
        collector = visitor.Collector;
        System.GC.KeepAlive(this);
    }

    /// <summary>Visits exact contacts for each qualifying pair with at least one dynamic collider.</summary>
    public void ComputeDynamicContactPairs<TCollector>(ref TCollector collector, bool includeDynamicStatic = true)
        where TCollector : ICollisionCollector<ContactPair3D>, allows ref struct
    {
        ContactPairs<TCollector> contacts = new(_slots, collector);
        CollectPotentialDynamicPairs(ref contacts, includeDynamicStatic);
        collector = contacts.Collector;
    }
}
