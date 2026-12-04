using Microsoft.AspNetCore.Components;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Web.Services;

public class WebServerConfigService : IServerConfigService
{
    private readonly NavigationManager _navManager;

    public WebServerConfigService(NavigationManager navManager)
    {
        _navManager = navManager;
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
}
