using System.Text.Json;
using System.Text.Json.Serialization;
using Alco.Graphics;

namespace Alco.Rendering;

/// <summary>
/// Converts <see cref="ShaderModule"/> references to and from module name strings.
/// Empty or whitespace strings deserialize as <see langword="null"/>; when a
/// <see cref="ShaderModuleCatalog"/> is provided, unknown module names fail fast.
/// </summary>
public sealed class JsonConverterShaderModule : JsonConverter<ShaderModule>
{
    private readonly ShaderModuleCatalog? _catalog;

    /// <summary>Initializes a new instance of <see cref="JsonConverterShaderModule"/>.</summary>
    /// <param name="catalog">
    /// Optional catalog validating and resolving module names to cached instances.
    /// When null, deserialized strings create external <see cref="ShaderModule"/> references.
    /// </param>
    public JsonConverterShaderModule(ShaderModuleCatalog? catalog = null)
    {
        _catalog = catalog;
    }

    /// <inheritdoc />
    public override ShaderModule? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("Expected a shader module name string.");

        string? raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (_catalog != null)
        {
            if (!_catalog.TryResolve(raw, out ShaderModule? resolved))
                throw new JsonException($"Shader module '{raw}' could not be resolved.");
            return resolved;
        }

        return ShaderModule.FromExternal(raw);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ShaderModule value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.Name);
    }
}
