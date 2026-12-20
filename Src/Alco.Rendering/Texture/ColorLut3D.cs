using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Alco.Graphics;

namespace Alco.Rendering;

/// <summary>
/// Parsed CPU payload of an Adobe/Iridas <c>.cube</c> 3D color lookup table.
/// </summary>
/// <param name="Size">Cube edge dimension N (total entries = N^3).</param>
/// <param name="DomainMin">Minimum input RGB domain mapped to the lower LUT edge.</param>
/// <param name="DomainMax">Maximum input RGB domain mapped to the upper LUT edge.</param>
/// <param name="Title">Optional LUT title declared in the <c>.cube</c> header.</param>
/// <param name="Entries">Packed RGB entries in standard <c>.cube</c> order (R fastest, then G, then B).</param>
public readonly record struct CubeLutData(
    int Size,
    Vector3 DomainMin,
    Vector3 DomainMax,
    string Title,
    Vector3[] Entries);

/// <summary>
/// Immutable GPU 3D color grading lookup table backed by an <see cref="Format.Rgba16Float"/>
/// <see cref="TextureType.ThreeD"/> texture.
/// </summary>
public sealed class ColorLut3D : AutoDisposable
{
    /// <summary>Minimum supported cube edge dimension.</summary>
    public const int MinSize = 2;

    /// <summary>Maximum supported cube edge dimension.</summary>
    public const int MaxSize = 129;

    /// <summary>Gets the GPU 3D lookup texture.</summary>
    public Texture Texture { get; }

    /// <summary>Gets the cube edge dimension N of the N x N x N lookup table.</summary>
    public int Size { get; }

    /// <summary>Gets the minimum RGB input domain mapped to texel 0.</summary>
    public Vector3 DomainMin { get; }

    /// <summary>Gets the maximum RGB input domain mapped to texel N - 1.</summary>
    public Vector3 DomainMax { get; }

    /// <summary>Gets the optional title parsed from the source LUT file.</summary>
    public string Title { get; }

    private ColorLut3D(Texture texture, int size, Vector3 domainMin, Vector3 domainMax, string title)
    {
        Texture = texture;
        Size = size;
        DomainMin = domainMin;
        DomainMax = domainMax;
        Title = title;
    }

    /// <summary>Attempts to parse UTF-8 bytes of a standard Adobe/Iridas <c>.cube</c> 3D LUT file.</summary>
    /// <param name="utf8Bytes">Raw UTF-8 file contents.</param>
    /// <param name="data">Receives the parsed cube table when parsing succeeds.</param>
    /// <param name="error">Receives a diagnostic message when parsing fails.</param>
    /// <returns><c>true</c> if parsing succeeded; otherwise, <c>false</c>.</returns>
    public static bool TryParseCube(ReadOnlySpan<byte> utf8Bytes, out CubeLutData data, out string error)
    {
        data = default;
        if (utf8Bytes.IsEmpty)
        {
            error = "LUT file is empty.";
            return false;
        }

        if (utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF)
        {
            utf8Bytes = utf8Bytes[3..];
        }

        string text = Encoding.UTF8.GetString(utf8Bytes);
        int size = 0;
        Vector3 domainMin = Vector3.Zero;
        Vector3 domainMax = Vector3.One;
        string title = string.Empty;
        Vector3[]? entries = null;
        int entryCount = 0;

        int lineNumber = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            ++lineNumber;
            int lineStart = pos;
            int lineEnd = text.IndexOf('\n', pos);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
                pos = text.Length;
            }
            else
            {
                pos = lineEnd + 1;
            }

            if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
            {
                --lineEnd;
            }

            ReadOnlySpan<char> rawLine = text.AsSpan(lineStart, lineEnd - lineStart).Trim();
            if (rawLine.IsEmpty || rawLine[0] == '#')
            {
                continue;
            }

            if (StartsWithKeyword(rawLine, "TITLE"))
            {
                title = ParseTitle(rawLine["TITLE".Length..]);
                continue;
            }

            int commentIndex = rawLine.IndexOf('#');
            ReadOnlySpan<char> line = (commentIndex >= 0 ? rawLine[..commentIndex] : rawLine).Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            if (StartsWithKeyword(line, "LUT_1D_SIZE"))
            {
                error = $"Line {lineNumber}: 1D .cube LUTs are not supported; expected LUT_3D_SIZE.";
                return false;
            }

            if (StartsWithKeyword(line, "LUT_3D_SIZE"))
            {
                if (size != 0)
                {
                    error = $"Line {lineNumber}: duplicate LUT_3D_SIZE declaration.";
                    return false;
                }

                ReadOnlySpan<char> valueSpan = line["LUT_3D_SIZE".Length..].Trim();
                if (!int.TryParse(valueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out size) ||
                    size < MinSize || size > MaxSize)
                {
                    error = $"Line {lineNumber}: invalid LUT_3D_SIZE '{valueSpan}' (expected {MinSize}..{MaxSize}).";
                    return false;
                }

                entries = new Vector3[size * size * size];
                continue;
            }

            if (StartsWithKeyword(line, "DOMAIN_MIN"))
            {
                if (!TryParseVector3(line["DOMAIN_MIN".Length..], out domainMin))
                {
                    error = $"Line {lineNumber}: invalid DOMAIN_MIN '{line}'.";
                    return false;
                }
                continue;
            }

            if (StartsWithKeyword(line, "DOMAIN_MAX"))
            {
                if (!TryParseVector3(line["DOMAIN_MAX".Length..], out domainMax))
                {
                    error = $"Line {lineNumber}: invalid DOMAIN_MAX '{line}'.";
                    return false;
                }
                continue;
            }

            if (char.IsLetter(line[0]))
            {
                error = $"Line {lineNumber}: unsupported .cube directive '{line}'.";
                return false;
            }

            if (!TryParseVector3(line, out Vector3 rgb))
            {
                error = $"Line {lineNumber}: invalid RGB entry '{line}'.";
                return false;
            }

            if (entries == null)
            {
                error = $"Line {lineNumber}: RGB data appeared before LUT_3D_SIZE.";
                return false;
            }

            if (entryCount >= entries.Length)
            {
                error = $"Line {lineNumber}: too many RGB entries (expected {entries.Length} for size {size}).";
                return false;
            }

            entries[entryCount++] = rgb;
        }

        if (size == 0 || entries == null)
        {
            error = "Missing required LUT_3D_SIZE declaration.";
            return false;
        }

        if (domainMax.X <= domainMin.X || domainMax.Y <= domainMin.Y || domainMax.Z <= domainMin.Z)
        {
            error = $"Invalid LUT domain: DOMAIN_MAX {domainMax} must be strictly greater than DOMAIN_MIN {domainMin}.";
            return false;
        }

        if (entryCount != entries.Length)
        {
            error = $"Unexpected RGB entry count: found {entryCount}, expected {entries.Length} for size {size}.";
            return false;
        }

        data = new CubeLutData(size, domainMin, domainMax, title, entries);
        error = string.Empty;
        return true;
    }

    /// <summary>Parses a <c>.cube</c> 3D LUT file and uploads it to a GPU 3D texture.</summary>
    /// <param name="system">The rendering system owning the created GPU texture.</param>
    /// <param name="utf8Bytes">Raw UTF-8 bytes of the <c>.cube</c> file.</param>
    /// <returns>A newly created <see cref="ColorLut3D"/>.</returns>
    public static ColorLut3D CreateFromCube(RenderingSystem system, ReadOnlySpan<byte> utf8Bytes)
    {
        ArgumentNullException.ThrowIfNull(system);
        if (!TryParseCube(utf8Bytes, out CubeLutData data, out string error))
        {
            throw new FormatException($"Failed to parse 3D .cube LUT: {error}");
        }

        return CreateFromRgbData(system, data.Size, data.Entries, data.DomainMin, data.DomainMax, data.Title);
    }

    /// <summary>Creates a GPU 3D LUT texture from packed RGB entries in standard R-fastest, G-middle, B-slowest order.</summary>
    /// <param name="system">The rendering system owning the created GPU texture.</param>
    /// <param name="size">Cube edge dimension N ({MinSize}..{MaxSize}).</param>
    /// <param name="rgbEntries">Exactly N^3 RGB entries ordered with R fastest, G middle, B slowest.</param>
    /// <param name="domainMin">Optional minimum RGB input domain; defaults to <see cref="Vector3.Zero"/>.</param>
    /// <param name="domainMax">Optional maximum RGB input domain; defaults to <see cref="Vector3.One"/>.</param>
    /// <param name="title">Optional descriptive title.</param>
    /// <returns>A newly created <see cref="ColorLut3D"/>.</returns>
    public static ColorLut3D CreateFromRgbData(
        RenderingSystem system,
        int size,
        ReadOnlySpan<Vector3> rgbEntries,
        Vector3? domainMin = null,
        Vector3? domainMax = null,
        string title = "")
    {
        ArgumentNullException.ThrowIfNull(system);
        if (size < MinSize || size > MaxSize)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, $"LUT size must be between {MinSize} and {MaxSize}.");
        }

        int expectedCount = size * size * size;
        if (rgbEntries.Length != expectedCount)
        {
            throw new ArgumentException($"Expected {expectedCount} RGB entries for a {size}^3 LUT, got {rgbEntries.Length}.", nameof(rgbEntries));
        }

        Vector3 min = domainMin ?? Vector3.Zero;
        Vector3 max = domainMax ?? Vector3.One;
        if (max.X <= min.X || max.Y <= min.Y || max.Z <= min.Z)
        {
            throw new ArgumentException($"DomainMax {max} must be strictly greater than DomainMin {min}.");
        }

        uint dim = (uint)size;
        Texture texture = system.CreateTexture(new TextureDesc
        {
            Type = TextureType.ThreeD,
            Extent = new Extent3D(dim, dim, dim),
            MipLevels = 1,
            LayerCount = 1,
            Format = Format.Rgba16Float,
            Usage = TextureUsage.Sampled | TextureUsage.TransferDestination,
            SampleCount = 1,
        });

        Half4[] rented = ArrayPool<Half4>.Shared.Rent(expectedCount);
        try
        {
            Half one = (Half)1.0f;
            for (int i = 0; i < expectedCount; ++i)
            {
                Vector3 c = rgbEntries[i];
                rented[i] = new Half4((Half)c.X, (Half)c.Y, (Half)c.Z, one);
            }

            system.UploadTexture(texture, MemoryMarshal.AsBytes(rented.AsSpan(0, expectedCount)));
            return new ColorLut3D(texture, size, min, max, title ?? string.Empty);
        }
        catch
        {
            if (!texture.IsDisposed)
            {
                texture.Dispose();
            }
            throw;
        }
        finally
        {
            ArrayPool<Half4>.Shared.Return(rented);
        }
    }

    private static bool StartsWithKeyword(ReadOnlySpan<char> line, string keyword)
    {
        if (!line.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return line.Length == keyword.Length || char.IsWhiteSpace(line[keyword.Length]);
    }

    private static string ParseTitle(ReadOnlySpan<char> rest)
    {
        rest = rest.Trim();
        if (rest.Length >= 2 && rest[0] == '"')
        {
            int closeQuote = rest[1..].IndexOf('"');
            if (closeQuote >= 0)
            {
                return rest.Slice(1, closeQuote).ToString();
            }
        }

        int commentIdx = rest.IndexOf('#');
        if (commentIdx >= 0)
        {
            rest = rest[..commentIdx].Trim();
        }
        return rest.ToString();
    }

    private static bool TryParseVector3(ReadOnlySpan<char> span, out Vector3 value)
    {
        value = default;
        if (!TryReadToken(ref span, out ReadOnlySpan<char> t0) ||
            !TryReadToken(ref span, out ReadOnlySpan<char> t1) ||
            !TryReadToken(ref span, out ReadOnlySpan<char> t2))
        {
            return false;
        }

        if (!span.Trim().IsEmpty)
        {
            return false;
        }

        const NumberStyles floatStyle = NumberStyles.Float;
        if (!float.TryParse(t0, floatStyle, CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(t1, floatStyle, CultureInfo.InvariantCulture, out float y) ||
            !float.TryParse(t2, floatStyle, CultureInfo.InvariantCulture, out float z))
        {
            return false;
        }

        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            return false;
        }

        value = new Vector3(x, y, z);
        return true;
    }

    private static bool TryReadToken(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> token)
    {
        span = span.TrimStart();
        if (span.IsEmpty)
        {
            token = default;
            return false;
        }

        int i = 0;
        while (i < span.Length && !char.IsWhiteSpace(span[i]))
        {
            ++i;
        }

        token = span[..i];
        span = span[i..];
        return true;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !Texture.IsDisposed)
        {
            Texture.Dispose();
        }
    }
}
