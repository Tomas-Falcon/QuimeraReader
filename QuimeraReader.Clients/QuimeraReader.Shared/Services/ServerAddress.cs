namespace QuimeraReader.Shared.Services;

/// <summary>La dirección del servidor tal como la escribe el usuario en las apps.</summary>
public static class ServerAddress
{
    /// <summary>Completa lo que falte (http:// y la barra final); null si no es una dirección.</summary>
    public static string? Normalize(string? input)
    {
        var url = input?.Trim();
        if (string.IsNullOrEmpty(url)) return null;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;
        if (!url.EndsWith('/')) url += "/";
        return Uri.TryCreate(url, UriKind.Absolute, out _) ? url : null;
    }

    /// <summary>Si en esa dirección contesta un servidor (api/health es público: no necesita sesión).</summary>
    public static async Task<bool> RespondsAsync(string url, HttpMessageHandler? handler = null)
    {
        try
        {
            using var http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(8) };
            using var response = await http.GetAsync(new Uri(new Uri(url), "api/health"));
            return response.IsSuccessStatusCode && ServerProbe.IsAlive(response);
        }
        catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex))
        {
            return false;
        }
    }

    public static bool Same(string? a, string? b) => string.Equals(a?.TrimEnd('/'), b?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
