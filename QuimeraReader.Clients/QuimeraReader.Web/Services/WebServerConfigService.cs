using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Web.Services;

public class WebServerConfigService : IServerConfigService
{
    private readonly NavigationManager _navManager;
    private readonly IJSInProcessRuntime? _js;

    public WebServerConfigService(NavigationManager navManager, IJSRuntime js)
    {
        _navManager = navManager;
        _js = js as IJSInProcessRuntime; // WebAssembly: localStorage se lee de forma síncrona
    }

    public bool NeedsConfiguration => false; // En web nunca lo necesita
    public string? ServerUrl => _navManager.BaseUri;

    public void SaveServerUrl(string url)
    {
        // No-op en web
    }

    // La web se autentica con la cookie HttpOnly que fija /api/auth/login: el token nunca llega a JavaScript
    public bool UsesBearerToken => false;
    public string? AuthToken => null;

    public void SaveAuthToken(string? token)
    {
        // No-op en web
    }

    public bool UseNativeMediaProxy => false;

    private const string CachedUserKey = "qr_cached_user";
    public string? CachedUserJson
    {
        get { try { return _js?.Invoke<string?>("localStorage.getItem", CachedUserKey); } catch { return null; } }
    }

    public void SaveCachedUser(string? json)
    {
        try
        {
            if (string.IsNullOrEmpty(json)) _js?.InvokeVoid("localStorage.removeItem", CachedUserKey);
            else _js?.InvokeVoid("localStorage.setItem", CachedUserKey, json);
        }
        catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Guardar el usuario en el navegador"); }
    }
}
