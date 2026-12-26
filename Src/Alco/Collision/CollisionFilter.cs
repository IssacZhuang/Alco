using System;
using System.Collections.Generic;

namespace Alco;

/// <summary>Selects the storage tier for a collider.</summary>
public enum CollisionMotionType : byte
{
    /// <summary>Compiled on commit, with immediate visibility of edits.</summary>
    Static = 0,
    /// <summary>Maintained incrementally or rebuilt in bulk.</summary>
    Dynamic = 1
}

/// <summary>Defines category membership, accepted categories and an optional exclusion group.</summary>
public readonly struct CollisionFilter : IEquatable<CollisionFilter>
{
    // Stored XOR'd/inverted relative to default values so default(CollisionFilter)
    // equals CategoryBits = 1, MaskBits = uint.MaxValue, IgnoreGroupId = 0.
    private readonly uint _categoryBitsXor;
    private readonly uint _maskBitsNot;
    private readonly int _ignoreGroupId;

    /// <summary>Bitmask of categories this collider belongs to.</summary>
    public uint CategoryBits { get => _categoryBitsXor ^ 1u; init => _categoryBitsXor = value ^ 1u; }

    /// <summary>Bitmask of categories this collider interacts with.</summary>
    public uint MaskBits { get => ~_maskBitsNot; init => _maskBitsNot = ~value; }

    /// <summary>Optional nonzero group identifier excluded from matching peers and queries.</summary>
    public int IgnoreGroupId { get => _ignoreGroupId; init => _ignoreGroupId = value; }

    /// <summary>Creates a filter with category membership, accepted categories, and an optional exclusion group.</summary>
    public CollisionFilter(uint CategoryBits = 1, uint MaskBits = uint.MaxValue, int IgnoreGroupId = 0)
    {
        _categoryBitsXor = CategoryBits ^ 1u;
        _maskBitsNot = ~MaskBits;
        _ignoreGroupId = IgnoreGroupId;
    }

    /// <summary>Belongs to and accepts every category.</summary>
    public static CollisionFilter All => new(uint.MaxValue);

    /// <summary>Belongs to category one and accepts every category.</summary>
    public static CollisionFilter Default => default;

    /// <summary>Checks both masks and excludes equal nonzero groups.</summary>
    public bool Matches(in CollisionFilter other) =>
        (CategoryBits & other.MaskBits) != 0 && (other.CategoryBits & MaskBits) != 0 &&
        (_ignoreGroupId == 0 || _ignoreGroupId != other._ignoreGroupId);

    /// <inheritdoc/>
    public bool Equals(CollisionFilter other) =>
        _categoryBitsXor == other._categoryBitsXor &&
        _maskBitsNot == other._maskBitsNot &&
        _ignoreGroupId == other._ignoreGroupId;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is CollisionFilter other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_categoryBitsXor, _maskBitsNot, _ignoreGroupId);

    /// <summary>Checks whether two filters are identical.</summary>
    public static bool operator ==(CollisionFilter left, CollisionFilter right) => left.Equals(right);

    /// <summary>Checks whether two filters differ.</summary>
    public static bool operator !=(CollisionFilter left, CollisionFilter right) => !left.Equals(right);
}

/// <summary>Restricts a world query by category, exclusion group and storage tier.</summary>
public readonly struct CollisionQueryFilter : IEquatable<CollisionQueryFilter>
{
    // Stored inverted relative to defaults so default(CollisionQueryFilter) equals All.
    private readonly uint _maskBitsNot;
    private readonly uint _requiredCategoryBits;
    private readonly int _ignoreGroupId;
    private readonly bool _excludeStatic;
    private readonly bool _excludeDynamic;

    /// <summary>Bitmask of accepted collider categories.</summary>
    public uint MaskBits { get => ~_maskBitsNot; init => _maskBitsNot = ~value; }

    /// <summary>Bitmask of categories every matching collider must include.</summary>
    public uint RequiredCategoryBits { get => _requiredCategoryBits; init => _requiredCategoryBits = value; }

    /// <summary>Optional nonzero group identifier excluded by this query.</summary>
    public int IgnoreGroupId { get => _ignoreGroupId; init => _ignoreGroupId = value; }

    /// <summary>Whether static colliders are searched.</summary>
    public bool IncludeStatic { get => !_excludeStatic; init => _excludeStatic = !value; }

    /// <summary>Whether dynamic colliders are searched.</summary>
    public bool IncludeDynamic { get => !_excludeDynamic; init => _excludeDynamic = !value; }

    /// <summary>Creates a query filter over categories, exclusion group, and storage tiers.</summary>
    public CollisionQueryFilter(uint MaskBits = uint.MaxValue, uint RequiredCategoryBits = 0,
        int IgnoreGroupId = 0, bool IncludeStatic = true, bool IncludeDynamic = true)
    {
        _maskBitsNot = ~MaskBits;
        _requiredCategoryBits = RequiredCategoryBits;
        _ignoreGroupId = IgnoreGroupId;
        _excludeStatic = !IncludeStatic;
        _excludeDynamic = !IncludeDynamic;
    }

    /// <summary>Searches both tiers and accepts every category.</summary>
    public static CollisionQueryFilter All => default;

    /// <summary>Searches only static colliders.</summary>
    public static CollisionQueryFilter StaticOnly => new(IncludeDynamic: false);

    /// <summary>Searches only dynamic colliders.</summary>
    public static CollisionQueryFilter DynamicOnly => new(IncludeStatic: false);

    /// <summary>Requires any masked category, all required categories and no ignored group.</summary>
    public bool Matches(in CollisionFilter colliderFilter) =>
        (MaskBits & colliderFilter.CategoryBits) != 0 &&
        (_requiredCategoryBits & colliderFilter.CategoryBits) == _requiredCategoryBits &&
        (_ignoreGroupId == 0 || colliderFilter.IgnoreGroupId != _ignoreGroupId);

    /// <inheritdoc/>
    public bool Equals(CollisionQueryFilter other) =>
        _maskBitsNot == other._maskBitsNot &&
        _requiredCategoryBits == other._requiredCategoryBits &&
        _ignoreGroupId == other._ignoreGroupId &&
        _excludeStatic == other._excludeStatic &&
        _excludeDynamic == other._excludeDynamic;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is CollisionQueryFilter other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(_maskBitsNot, _requiredCategoryBits, _ignoreGroupId, _excludeStatic, _excludeDynamic);

    /// <summary>Checks whether two query filters are identical.</summary>
    public static bool operator ==(CollisionQueryFilter left, CollisionQueryFilter right) => left.Equals(right);

    /// <summary>Checks whether two query filters differ.</summary>
    public static bool operator !=(CollisionQueryFilter left, CollisionQueryFilter right) => !left.Equals(right);
}

/// <summary>Consumes query results without allocating a collection.</summary>
public interface ICollisionCollector<THit>
{
    /// <summary>Returns false to stop the query immediately.</summary>
    bool OnHit(in THit hit);
}

/// <summary>Appends every query hit to a caller-owned list.</summary>
public readonly struct ListCollector<THit>(List<THit> results) : ICollisionCollector<THit>
{
    /// <inheritdoc/>
    public bool OnHit(in THit hit)
    {
        results.Add(hit);
        return true;
    }
}

internal struct FirstHit<THit> : ICollisionCollector<THit>
{
    public bool Found;

    /// <inheritdoc/>
    public bool OnHit(in THit hit)
    {
        Found = true;
        return false;
    }
}
