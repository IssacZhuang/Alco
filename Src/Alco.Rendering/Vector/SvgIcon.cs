namespace Alco.Rendering;

/// <summary>Immutable handle identifying an SVG icon definition with precomputed content hash.</summary>
public sealed class SvgIcon : IEquatable<SvgIcon>
{
    /// <summary>Initializes an immutable SVG icon handle from its XML markup.</summary>
    /// <param name="svg">Non-empty SVG XML document text.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="svg"/> is null or whitespace.</exception>
    public SvgIcon(string svg)
    {
        if (string.IsNullOrWhiteSpace(svg))
            throw new ArgumentException("SVG markup must not be null or whitespace.", nameof(svg));

        Svg = svg;
        ContentHash = ComputeFnv1a64(svg);
    }

    /// <summary>Gets the raw SVG XML document text.</summary>
    public string Svg { get; }

    /// <summary>Gets the deterministic 64-bit FNV-1a hash of <see cref="Svg"/>.</summary>
    public ulong ContentHash { get; }

    /// <inheritdoc/>
    public bool Equals(SvgIcon? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        return ContentHash == other.ContentHash && string.Equals(Svg, other.Svg, StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SvgIcon other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => (int)(ContentHash ^ (ContentHash >> 32));

    private static ulong ComputeFnv1a64(string text)
    {
        const ulong offsetBasis = 14695981039346656037ul;
        const ulong prime = 1099511628211ul;
        ulong hash = offsetBasis;
        for (int i = 0; i < text.Length; ++i)
        {
            char c = text[i];
            hash ^= (byte)c;
            hash *= prime;
            hash ^= (byte)(c >> 8);
            hash *= prime;
        }
        return hash;
    }
}
