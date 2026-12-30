using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuimeraReader.Plugins;

/// <summary>Contenido de plugin.json, el manifiesto que acompaña a las .dll de cada plugin.</summary>
public sealed record PluginManifest
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("author")] public string Author { get; init; } = "";
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    [JsonPropertyName("description")] public string? Description { get; init; }
    /// <summary>Versión mínima del contrato que necesita (ver <see cref="PluginContract"/>).</summary>
    [JsonPropertyName("contract")] public string Contract { get; init; } = "";
    /// <summary>Ensamblado principal, el que contiene el <see cref="IQuimeraPlugin"/> (p. ej. "MiPlugin.dll").</summary>
    [JsonPropertyName("assembly")] public string Assembly { get; init; } = "";
    /// <summary>Qué pide el plugin, para enseñárselo al administrador (p. ej. "book-formats").</summary>
    [JsonPropertyName("permissions")] public IReadOnlyList<string> Permissions { get; init; } = [];

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static PluginManifest Parse(string json)
    {
        var m = JsonSerializer.Deserialize<PluginManifest>(json, Options) ?? throw new InvalidDataException("plugin.json vacío");
        // Un null explícito ("id": null) se trata como un campo que falta
        return m with { Id = m.Id ?? "", Name = m.Name ?? "", Author = m.Author ?? "", Version = m.Version ?? "", Contract = m.Contract ?? "", Assembly = m.Assembly ?? "", Permissions = m.Permissions ?? [] };
    }

    /// <summary>Errores del manifiesto; vacío si es válido.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Id)) errors.Add("falta \"id\"");
        else if (Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))) errors.Add("\"id\" solo admite letras, números, '.', '-' y '_'");
        else if (Id.Length > 100 || Id[0] is '.' or '-' || Id[^1] == '.') errors.Add("\"id\" debe empezar por letra o número, no acabar en punto y tener 100 caracteres como máximo");
        if (string.IsNullOrWhiteSpace(Name)) errors.Add("falta \"name\"");
        if (string.IsNullOrWhiteSpace(Version)) errors.Add("falta \"version\"");
        if (string.IsNullOrWhiteSpace(Assembly) || !Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || Assembly.Contains('/') || Assembly.Contains('\\'))
            errors.Add("\"assembly\" debe ser el nombre de una .dll de la carpeta del plugin");
        if (PluginContract.Incompatibility(Contract) is { } incompatible) errors.Add(incompatible);
        return errors;
    }
}
