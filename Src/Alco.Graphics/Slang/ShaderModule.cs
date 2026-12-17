// Immutable, compiler-independent shader module descriptor carrying identity, source provenance, and declared imports.

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Alco.Graphics.Slang;

namespace Alco.Graphics;

/// <summary>Describes where a <see cref="ShaderModule"/> obtains its source code.</summary>
public enum ShaderModuleSourceKind : byte
{
    /// <summary>Backed by an asset or file stream read on demand.</summary>
    Asset = 0,

    /// <summary>Backed by an embedded assembly manifest resource.</summary>
    Embedded = 1,

    /// <summary>Backed by inline source text stored in memory.</summary>
    InMemory = 2,

    /// <summary>Named external module resolved through compiler search paths or a file resolver.</summary>
    External = 3,
}

/// <summary>
/// Immutable, compiler-independent reference to a shader module carrying its canonical name,
/// virtual or asset path, optional source provider, and declared module imports.
/// </summary>
public sealed class ShaderModule : IEquatable<ShaderModule>
{
    private readonly Func<byte[]?>? _sourceReader;
    private readonly Lock? _embeddedLock;
    private readonly int _hashCode;
    private byte[]? _cachedBytes;
    private byte[]? _cachedSha256;
    private string? _cachedSourceText;

    private ShaderModule(
        string name,
        string virtualPath,
        ShaderModuleSourceKind sourceKind,
        ShaderModule[] imports,
        Func<byte[]?>? sourceReader,
        byte[]? inlineBytes,
        byte[]? inlineSha256,
        string? inlineText)
    {
        Name = name;
        VirtualPath = virtualPath;
        SourceKind = sourceKind;
        Imports = imports.Length == 0 ? [] : Array.AsReadOnly(imports);
        _sourceReader = sourceReader;
        _embeddedLock = sourceKind == ShaderModuleSourceKind.Embedded ? new Lock() : null;
        _cachedBytes = inlineBytes;
        _cachedSha256 = inlineSha256;
        _cachedSourceText = inlineText;
        ContentFingerprint = inlineSha256 != null ? Convert.ToHexString(inlineSha256) : null;
        _hashCode = ContentFingerprint != null
            ? HashCode.Combine(StringComparer.Ordinal.GetHashCode(name), StringComparer.Ordinal.GetHashCode(ContentFingerprint))
            : StringComparer.Ordinal.GetHashCode(name);
    }

    /// <summary>The canonical module name (trimmed, with hyphens normalized to underscores).</summary>
    public string Name { get; }

    /// <summary>The normalized virtual or asset path used for diagnostics, dependency tracking, and editor navigation.</summary>
    public string VirtualPath { get; }

    /// <summary>Where this module obtains its source code.</summary>
    public ShaderModuleSourceKind SourceKind { get; }

    /// <summary>Modules imported by this module that are automatically registered alongside it.</summary>
    public IReadOnlyList<ShaderModule> Imports { get; }

    internal string? ContentFingerprint { get; }

    /// <summary>Normalizes a raw module name by trimming whitespace, removing any trailing <c>.slang</c> suffix, and replacing hyphens with underscores.</summary>
    /// <param name="moduleName">The raw module name.</param>
    /// <returns>The canonical module name.</returns>
    public static string NormalizeName(string moduleName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);
        string trimmed = moduleName.Trim();
        if (trimmed.EndsWith(".slang", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^".slang".Length];
        string normalized = trimmed.Replace('-', '_');
        if (normalized.Length == 0)
            throw new ArgumentException("Shader module name cannot be empty.", nameof(moduleName));
        return normalized;
    }

    /// <summary>Creates a shader module backed by an embedded assembly manifest resource.</summary>
    /// <param name="assembly">The assembly containing the embedded resource.</param>
    /// <param name="resourceName">The manifest resource logical name (e.g. <c>SpriteScenePass.slang</c>).</param>
    /// <param name="name">Optional canonical module name; defaults to the resource file stem.</param>
    /// <param name="imports">Optional modules imported by this module.</param>
    /// <returns>The immutable embedded shader module.</returns>
    public static ShaderModule FromEmbedded(
        Assembly assembly,
        string resourceName,
        string? name = null,
        params ReadOnlySpan<ShaderModule> imports)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);

        string trimmedResource = resourceName.Trim();
        string resolvedName = NormalizeName(string.IsNullOrWhiteSpace(name)
            ? Path.GetFileNameWithoutExtension(trimmedResource)
            : name);
        string virtualPath = SlangPathUtility.NormalizePath(
            trimmedResource.EndsWith(".slang", StringComparison.OrdinalIgnoreCase)
                ? trimmedResource
                : resolvedName + ".slang");

        return new ShaderModule(
            resolvedName,
            virtualPath,
            ShaderModuleSourceKind.Embedded,
            CopyImports(imports),
            () => ReadEmbeddedBytes(assembly, trimmedResource),
            inlineBytes: null,
            inlineSha256: null,
            inlineText: null);
    }

    /// <summary>Creates a shader module from in-memory source text.</summary>
    /// <param name="name">The logical module name.</param>
    /// <param name="source">The shader source text.</param>
    /// <param name="virtualPath">Optional virtual path for diagnostics and relative includes; defaults to <c>{Name}.slang</c>.</param>
    /// <param name="imports">Optional modules imported by this module.</param>
    /// <returns>The immutable in-memory shader module.</returns>
    public static ShaderModule FromSource(
        string name,
        string source,
        string? virtualPath = null,
        params ReadOnlySpan<ShaderModule> imports)
    {
        ArgumentNullException.ThrowIfNull(source);
        string resolvedName = NormalizeName(name);
        string resolvedPath = SlangPathUtility.NormalizePath(
            string.IsNullOrWhiteSpace(virtualPath) ? resolvedName + ".slang" : virtualPath.Trim());
        byte[] utf8 = Encoding.UTF8.GetBytes(source);
        byte[] sha = SHA256.HashData(utf8);

        return new ShaderModule(
            resolvedName,
            resolvedPath,
            ShaderModuleSourceKind.InMemory,
            CopyImports(imports),
            sourceReader: null,
            inlineBytes: utf8,
            inlineSha256: sha,
            inlineText: source);
    }

    /// <summary>Creates a shader module whose source bytes are read on demand from a provider callback.</summary>
    /// <param name="name">The canonical module name.</param>
    /// <param name="virtualPath">The normalized asset or virtual path.</param>
    /// <param name="sourceReader">Callback returning UTF-8 source bytes, or null when unavailable.</param>
    /// <param name="sourceKind">The module's source classification; defaults to <see cref="ShaderModuleSourceKind.Asset"/>.</param>
    /// <param name="imports">Optional modules imported by this module.</param>
    /// <returns>The immutable provider-backed shader module.</returns>
    public static ShaderModule FromProvider(
        string name,
        string virtualPath,
        Func<byte[]?> sourceReader,
        ShaderModuleSourceKind sourceKind = ShaderModuleSourceKind.Asset,
        params ReadOnlySpan<ShaderModule> imports)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(sourceReader);
        string resolvedName = NormalizeName(name);
        string resolvedPath = SlangPathUtility.NormalizePath(virtualPath.Trim());

        return new ShaderModule(
            resolvedName,
            resolvedPath,
            sourceKind,
            CopyImports(imports),
            sourceReader,
            inlineBytes: null,
            inlineSha256: null,
            inlineText: null);
    }

    /// <summary>Creates a named external shader module resolved through compiler search paths or a file resolver.</summary>
    /// <param name="name">The shader module name.</param>
    /// <param name="virtualPath">Optional virtual path; defaults to <c>{Name}.slang</c>.</param>
    /// <returns>The immutable external shader module reference.</returns>
    public static ShaderModule FromExternal(string name, string? virtualPath = null)
    {
        string resolvedName = NormalizeName(name);
        string resolvedPath = SlangPathUtility.NormalizePath(
            string.IsNullOrWhiteSpace(virtualPath) ? resolvedName + ".slang" : virtualPath.Trim());

        return new ShaderModule(
            resolvedName,
            resolvedPath,
            ShaderModuleSourceKind.External,
            [],
            sourceReader: null,
            inlineBytes: null,
            inlineSha256: null,
            inlineText: null);
    }

    /// <summary>Attempts to read this module's UTF-8 source bytes and SHA-256 hash.</summary>
    /// <param name="utf8Bytes">Receives the UTF-8 source bytes when available.</param>
    /// <param name="sha256">Receives the SHA-256 hash of <paramref name="utf8Bytes"/> when available.</param>
    /// <returns><see langword="true"/> when this module has a direct source; <see langword="false"/> for external or unavailable modules.</returns>
    public bool TryGetSource(out ReadOnlyMemory<byte> utf8Bytes, out ReadOnlyMemory<byte> sha256)
    {
        if (TryGetSourceArrays(out byte[]? bytes, out byte[]? hash))
        {
            utf8Bytes = bytes;
            sha256 = hash;
            return true;
        }

        utf8Bytes = default;
        sha256 = default;
        return false;
    }

    /// <summary>Attempts to read this module's UTF-8 source as a string.</summary>
    /// <param name="source">Receives the decoded source text when available.</param>
    /// <returns><see langword="true"/> when this module has a direct source; otherwise <see langword="false"/>.</returns>
    public bool TryGetSourceText(out string source)
    {
        if (SourceKind == ShaderModuleSourceKind.InMemory)
        {
            source = _cachedSourceText!;
            return true;
        }

        if (SourceKind == ShaderModuleSourceKind.Embedded)
        {
            EnsureEmbeddedLoaded();
            source = _cachedSourceText!;
            return true;
        }

        if (_sourceReader != null)
        {
            byte[]? raw = _sourceReader();
            if (raw != null)
            {
                source = DecodeUtf8(raw);
                return true;
            }
        }

        source = string.Empty;
        return false;
    }

    internal bool TryGetSourceArrays(out byte[]? utf8Bytes, out byte[]? sha256)
    {
        if (SourceKind == ShaderModuleSourceKind.InMemory)
        {
            utf8Bytes = _cachedBytes!;
            sha256 = _cachedSha256!;
            return true;
        }

        if (SourceKind == ShaderModuleSourceKind.Embedded)
        {
            EnsureEmbeddedLoaded();
            utf8Bytes = _cachedBytes!;
            sha256 = _cachedSha256!;
            return true;
        }

        if (_sourceReader != null)
        {
            byte[]? raw = _sourceReader();
            if (raw != null)
            {
                utf8Bytes = StripUtf8Bom(raw);
                sha256 = SHA256.HashData(utf8Bytes);
                return true;
            }
        }

        utf8Bytes = null;
        sha256 = null;
        return false;
    }

    /// <inheritdoc />
    public bool Equals(ShaderModule? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;
        return _hashCode == other._hashCode &&
               string.Equals(Name, other.Name, StringComparison.Ordinal) &&
               string.Equals(ContentFingerprint, other.ContentFingerprint, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ShaderModule other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _hashCode;

    /// <inheritdoc />
    public override string ToString() => Name;

    /// <summary>Compares two shader module references for identity equality.</summary>
    public static bool operator ==(ShaderModule? left, ShaderModule? right) =>
        ReferenceEquals(left, right) || (left is not null && left.Equals(right));

    /// <summary>Compares two shader module references for inequality.</summary>
    public static bool operator !=(ShaderModule? left, ShaderModule? right) => !(left == right);

    private void EnsureEmbeddedLoaded()
    {
        if (Volatile.Read(ref _cachedBytes) != null)
            return;

        lock (_embeddedLock!)
        {
            if (_cachedBytes != null)
                return;

            byte[] raw = _sourceReader!()
                ?? throw new FileNotFoundException($"Embedded shader module '{Name}' ({VirtualPath}) returned no content.");
            byte[] bytes = StripUtf8Bom(raw);
            _cachedSha256 = SHA256.HashData(bytes);
            _cachedSourceText = Encoding.UTF8.GetString(bytes);
            Volatile.Write(ref _cachedBytes, bytes);
        }
    }

    private static ShaderModule[] CopyImports(ReadOnlySpan<ShaderModule> imports)
    {
        if (imports.IsEmpty)
            return [];

        ShaderModule[] copy = new ShaderModule[imports.Length];
        for (int i = 0; i < imports.Length; i++)
            copy[i] = imports[i] ?? throw new ArgumentNullException(nameof(imports), "Shader module import cannot be null.");
        return copy;
    }

    private static byte[] ReadEmbeddedBytes(Assembly assembly, string resourceName)
    {
        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException(
                $"Embedded shader resource '{resourceName}' was not found in assembly '{assembly.FullName}'.");
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] StripUtf8Bom(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return bytes[3..];
        return bytes;
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        return Encoding.UTF8.GetString(span);
    }
}
