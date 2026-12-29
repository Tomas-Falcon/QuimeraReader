using Microsoft.Extensions.Logging;
using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Plugins;

namespace QuimeraReader.Infrastructure.Providers;

/// <summary>Lo que se sabe de un libro de formato de plugin al buscar sus metadatos (de su archivo o de su saga).</summary>
public sealed record PluginMetadataContext(string? Title, string? SeriesName, double? SeriesNumber, string? FileName,
    IReadOnlyList<string>? Categories = null, string? SeriesNumberUnit = null)
{
    /// <summary>La unidad guardada en el libro ("volume", "issue", "chapter") como la del contrato de plugins.</summary>
    public SeriesNumberUnit Unit => Enum.TryParse<SeriesNumberUnit>(SeriesNumberUnit, ignoreCase: true, out var unit) ? unit : default;

    /// <summary>La unidad del contrato como se guarda en el libro (null si no se sabe).</summary>
    public static string? Stored(SeriesNumberUnit unit) => unit == default ? null : unit.ToString().ToLowerInvariant();
}

/// <summary>
/// Un proveedor de metadatos de un plugin (<see cref="IBookMetadataProvider"/>) visto como uno del núcleo, para que la
/// importación, «Buscar metadatos» y el buscador de portadas lo usen igual. Lleva el contexto del libro (saga, número,
/// archivo) que la interfaz del núcleo no tiene, y solo le pasa al plugin sus propios ajustes.
/// </summary>
public sealed class PluginMetadataProvider : IMetadataProvider
{
    private readonly IBookMetadataProvider _inner;
    private readonly PluginMetadataContext _context;
    private readonly ILogger? _logger;

    public PluginMetadataProvider(IBookMetadataProvider inner, PluginMetadataContext context, ILogger? logger = null)
    {
        _inner = inner;
        _context = context;
        _logger = logger;
    }

    /// <summary>Lo máximo que se espera a un proveedor de plugin.</summary>
    internal static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(20);

    public string ProviderName => _inner.Name;

    /// <summary>Clave en SystemSettings de un ajuste de proveedor de plugin.</summary>
    public static string SettingKey(string providerId, string key) => $"plugin:{providerId}:{key}";

    public async Task<BookMetadata?> GetMetadataAsync(string query, IEnumerable<string>? isbns = null, Dictionary<string, string>? settings = null, string? authorHint = null)
    {
        var results = await SearchAsync(query, authorHint, isbns, settings, maxResults: 5, interactive: false);
        // Un resultado de otro autor es otra obra: se toma el primero que encaje
        var best = results.FirstOrDefault(r => CoverPolicy.AuthorsMatch(authorHint, r.Authors));
        if (best == null) return null;

        return new BookMetadata
        {
            Title = best.Title,
            Authors = best.Authors.ToList(),
            CoverImageUri = best.CoverImageUrl,
            Synopsis = best.Description,
            Categories = best.Categories.ToList(),
            // La saga del archivo (ComicInfo.xml o el nombre) manda: la del servicio solo si el libro no tiene
            SeriesName = _context.SeriesName == null ? best.SeriesName : null,
            AverageRating = best.Rating,
            RatingsCount = best.RatingsCount,
            Source = _inner.Name,
            SourceUrl = SafeUrl(best.SourceUrl),
            Universe = best.Universe,
        };
    }

    public async Task<List<CoverCandidate>> SearchCoversAsync(string title, string? author, Dictionary<string, string>? settings = null)
    {
        var results = await SearchAsync(title, author, null, settings, maxResults: 10, interactive: true);
        return results
            .Where(r => !string.IsNullOrWhiteSpace(r.CoverImageUrl))
            .Select(r => new CoverCandidate
            {
                ImageUrl = r.CoverImageUrl!,
                Provider = _inner.Name,
                Title = r.Title,
                Authors = r.Authors.ToList(),
                Synopsis = r.Description,
                Categories = r.Categories.ToList(),
                Rating = r.Rating,
                RatingsCount = r.RatingsCount,
                SourceUrl = SafeUrl(r.SourceUrl),
            })
            .ToList();
    }

    /// <summary>Solo enlaces https: lo que dé un plugin acaba como enlace en la ficha del libro.</summary>
    public static string? SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.ToString() : null;

    private async Task<IReadOnlyList<MetadataResult>> SearchAsync(string text, string? author, IEnumerable<string>? isbns,
        Dictionary<string, string>? settings, int maxResults, bool interactive)
    {
        try
        {
            // Si el usuario escribió otra cosa en el buscador, se busca eso y no la saga del libro
            var custom = !string.IsNullOrWhiteSpace(text) && !string.Equals(text.Trim(), _context.Title?.Trim(), StringComparison.OrdinalIgnoreCase);
            var query = new MetadataQuery
            {
                Text = string.IsNullOrWhiteSpace(text) ? _context.Title ?? "" : text.Trim(),
                SeriesName = custom ? null : _context.SeriesName,
                SeriesNumber = custom ? null : _context.SeriesNumber,
                SeriesNumberUnit = custom ? default : _context.Unit,
                FileName = custom ? null : _context.FileName,
                Authors = string.IsNullOrWhiteSpace(author) ? [] : [author],
                Isbns = isbns?.ToList() ?? [],
                Settings = SettingsFor(_inner, settings),
                MaxResults = maxResults,
                Categories = _context.Categories ?? [],
                Interactive = interactive,
            };
            if (query.Text.Length == 0) return [];
            using var timeout = new CancellationTokenSource(Timeout);
            // WaitAsync: el límite vale también para un plugin que no mira el token o que bloquea el hilo
            var found = await Task.Run(() => _inner.SearchAsync(query, timeout.Token)).WaitAsync(Timeout);
            return found?.Where(r => r != null)
                .Select(r => r with { Authors = r.Authors ?? [], Categories = r.Categories ?? [], Isbns = r.Isbns ?? [] }).ToList() ?? [];
        }
        catch (Exception ex)
        {
            // Un plugin que falla no puede tumbar la importación ni el buscador
            _logger?.LogWarning(ex, "{Provider} (plugin) falló buscando '{Text}'", _inner.Name, text);
            return [];
        }
    }

    /// <summary>Solo los ajustes que declaró el proveedor, sin prefijo: un plugin no ve las claves de otros.</summary>
    public static IReadOnlyDictionary<string, string> SettingsFor(IBookMetadataProvider provider, IReadOnlyDictionary<string, string>? all)
    {
        var mine = new Dictionary<string, string>();
        if (all == null) return mine;
        foreach (var setting in provider.Settings)
            if (all.TryGetValue(SettingKey(provider.Id, setting.Key), out var value) && !string.IsNullOrEmpty(value))
                mine[setting.Key] = value;
        return mine;
    }
}
