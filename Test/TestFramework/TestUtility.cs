using System.Diagnostics;
using NUnit.Framework;

namespace TestFramework;

/// <summary>Shared formatting helpers for tests.</summary>
public static class TestUtility
{
    private readonly static long SizeK = 1024;
    private readonly static long SizeM = 1024 * 1024;
    private readonly static long SizeG = 1024 * 1024 * 1024;




    /// <summary>Gets the shared on-disk Slang shader cache directory for tests.</summary>
    /// <param name="scope">Optional scope subdirectory name; <see langword="null"/> uses the shared cache root.</param>
    /// <returns>The full path to the shader cache directory.</returns>
    public static string GetShaderCacheDirectory(string? scope = null) =>
        EnsureCacheSubdirectory("ShaderCache", scope);

    /// <summary>Gets the shared on-disk GPU pipeline cache directory for tests.</summary>
    /// <param name="scope">Optional scope subdirectory name; <see langword="null"/> uses the shared cache root.</param>
    /// <returns>The full path to the pipeline cache directory.</returns>
    public static string GetPipelineCacheDirectory(string? scope = null) =>
        EnsureCacheSubdirectory("PipelineCache", scope);

    private static string EnsureCacheSubdirectory(string kind, string? scope)
    {
        string? root = Environment.GetEnvironmentVariable("ALCO_TEST_CACHE_DIR");
        string baseDir = string.IsNullOrWhiteSpace(root)
            ? Path.Combine(Path.GetTempPath(), "AlcoTests")
            : Path.GetFullPath(root);

        string target = string.IsNullOrWhiteSpace(scope)
            ? Path.Combine(baseDir, kind)
            : Path.Combine(baseDir, kind, scope);

        Directory.CreateDirectory(target);
        return target;
    }

    //size in bytes, to B, KB, MB, GB
    /// <summary>Formats a byte count as a human-readable size.</summary>
    public static string FormatSize(long size)
    {
        if (size < SizeK)
        {
            return size + " B";
        }
        if (size < SizeM)
        {
            return size / SizeK + " KB" + (size % SizeK > 0 ? " " + size % SizeK + " B" : "");
        }
        if (size < SizeG)
        {
            return size / SizeM + " MB" + (size % SizeM > 0 ? " " + size % SizeK + " KB" : "");
        }
        return size / SizeG + " GB" + (size % SizeG > 0 ? " " + size % SizeK + " MB" : "");
    }
}
