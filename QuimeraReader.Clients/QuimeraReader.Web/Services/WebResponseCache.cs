using System.Collections.Concurrent;
using Microsoft.JSInterop;
using QuimeraReader.Shared;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Web.Services;

/// <summary>
/// Web: lo último que mandó el servidor, en memoria y en IndexedDB, para que la web instalada abra sin conexión con la
/// biblioteca puesta. Si el navegador no deja guardar (modo privado, sin espacio) dura lo que la pestaña.
/// </summary>
public sealed class WebResponseCache(IJSRuntime js) : IResponseCache
{
    private readonly ConcurrentDictionary<string, byte[]> _memory = new();

    public async Task<byte[]?> GetAsync(string key)
    {
        if (_memory.TryGetValue(key, out var body)) return body;
        try
        {
            body = await js.InvokeAsync<byte[]?>("window.quimeraResponseCache.get", key);
            if (body is { Length: > 0 }) _memory.TryAdd(key, body);
            return body is { Length: > 0 } ? body : null;
        }
        catch (JSException ex) { ClientLog.Swallowed(ex, "Leer una respuesta guardada"); return null; }
    }

    public async Task SetAsync(string key, byte[] body)
    {
        _memory[key] = body;
        try { await js.InvokeVoidAsync("window.quimeraResponseCache.set", key, body); }
        catch (JSException ex) { ClientLog.Swallowed(ex, "Guardar una respuesta"); }
    }

    public void Remove(string key)
    {
        _memory.TryRemove(key, out _);
        _ = InvokeAsync("window.quimeraResponseCache.remove", key);
    }

    public void Clear()
    {
        _memory.Clear();
        _ = InvokeAsync("window.quimeraResponseCache.clear");
    }

    private async Task InvokeAsync(string function, params object?[] args)
    {
        try { await js.InvokeVoidAsync(function, args); }
        catch (JSException ex) { ClientLog.Swallowed(ex, "Borrar respuestas guardadas"); }
    }
}
