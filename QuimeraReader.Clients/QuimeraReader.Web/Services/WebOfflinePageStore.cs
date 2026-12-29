using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.JSInterop;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Web.Services;

/// <summary>
/// Web: las páginas se guardan en IndexedDB junto a los demás archivos del libro ("page0", "page1"…) y el índice en
/// "pagesIndex", que se escribe al final. El lector las carga con URL blob:.
/// </summary>
public sealed class WebOfflinePageStore(IJSRuntime js) : IOfflinePageStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record PagesState(string? Index, List<int> Pages);
    private sealed record PageSet(string Index, List<string> Urls);

    public async Task<bool> DownloadAsync(HttpClient http, int bookId, CancellationToken cancellationToken = default)
    {
        var state = await js.InvokeAsync<PagesState>("window.quimeraIndexedDb.getPagesState", cancellationToken, bookId);
        if (state.Index != null) return true;

        var manifest = await http.GetFromJsonAsync<PageManifestDto>(OfflinePages.ManifestPath(bookId), cancellationToken);
        if (manifest == null || manifest.PageCount <= 0) return false;

        var have = state.Pages.ToHashSet();
        var baseUrl = http.BaseAddress?.ToString().TrimEnd('/') ?? "";
        for (var page = 0; page < manifest.PageCount; page++)
        {
            if (have.Contains(page)) continue; // una descarga interrumpida sigue donde se quedó
            var url = $"{baseUrl}/{OfflinePages.PagePath(bookId, page)}";
            var stored = await js.InvokeAsync<string>("window.quimeraIndexedDb.downloadFileToDb", cancellationToken, bookId, $"page{page}", url);
            if (stored == url) return false; // falló: se reintenta en la próxima sincronización
        }
        await js.InvokeAsync<bool>("window.quimeraIndexedDb.savePagesIndex", cancellationToken, bookId, JsonSerializer.Serialize(manifest, Json));
        return true;
    }

    public async Task<OfflinePageSet?> GetAsync(int bookId)
    {
        try
        {
            var set = await js.InvokeAsync<PageSet?>("window.quimeraIndexedDb.getPageSet", bookId);
            if (set == null) return null;
            var manifest = JsonSerializer.Deserialize<PageManifestDto>(set.Index, Json);
            return manifest == null || set.Urls.Count != manifest.PageCount ? null : new OfflinePageSet(manifest, set.Urls);
        }
        catch (Exception ex) when (ex is JSException or JsonException)
        {
            return null;
        }
    }

    public async Task DeleteAsync(int bookId)
    {
        try { await js.InvokeAsync<bool>("window.quimeraIndexedDb.deletePages", bookId); }
        catch (JSException ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Borrar las páginas guardadas"); }
    }
}
