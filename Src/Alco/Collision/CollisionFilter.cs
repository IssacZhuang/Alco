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
public readonly record struct CollisionFilter(uint CategoryBits = 1, uint MaskBits = uint.MaxValue, int GroupId = 0)
{
    /// <summary>Creates a member of category one accepting every category.</summary>
    public CollisionFilter() : this(1) { }

    /// <summary>Belongs to and accepts every category.</summary>
    public static CollisionFilter All => new(uint.MaxValue);

    /// <summary>Belongs to category one and accepts every category.</summary>
    public static CollisionFilter Default => new();

    /// <summary>Checks both masks and excludes equal nonzero groups.</summary>
    public bool Matches(in CollisionFilter other) =>
        (CategoryBits & other.MaskBits) != 0 && (other.CategoryBits & MaskBits) != 0 &&
        (GroupId == 0 || GroupId != other.GroupId);
}

/// <summary>Restricts a world query by category, exclusion group and storage tier.</summary>
public readonly record struct CollisionQueryFilter(uint MaskBits = uint.MaxValue, uint RequiredCategoryBits = 0,
    int IgnoreGroupId = 0, bool IncludeStatic = true, bool IncludeDynamic = true)
{
    /// <summary>Includes both tiers and accepts every category.</summary>
    public CollisionQueryFilter() : this(uint.MaxValue) { }

    /// <summary>Searches both tiers.</summary>
    public static CollisionQueryFilter All => new();

    /// <summary>Searches only static colliders.</summary>
    public static CollisionQueryFilter StaticOnly => new(IncludeDynamic: false);

    /// <summary>Searches only dynamic colliders.</summary>
    public static CollisionQueryFilter DynamicOnly => new(IncludeStatic: false);

    /// <summary>Requires any masked category, all required categories and no ignored group.</summary>
    public bool Matches(in CollisionFilter colliderFilter) =>
        (MaskBits & colliderFilter.CategoryBits) != 0 &&
        (RequiredCategoryBits & colliderFilter.CategoryBits) == RequiredCategoryBits &&
        (IgnoreGroupId == 0 || colliderFilter.GroupId != IgnoreGroupId);
}

/// <summary>Consumes query results without allocating a collection.</summary>
public interface ICollisionCollector<THit>
{
    /// <summary>Returns false to stop the query immediately.</summary>
    bool OnHit(in THit hit);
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
