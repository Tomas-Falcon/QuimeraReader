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

    /// <summary>
    /// La dirección en la que contesta el servidor (api/health es público: no necesita sesión), o null si no contesta.
    /// Vale la que se copia del navegador con una página detrás (…/library), y si el servidor redirige de http a https
    /// devuelve la final: al seguir una redirección, el POST de entrar se convertiría en GET.
    /// </summary>
    public static async Task<string?> FindAsync(string url, HttpMessageHandler? handler = null)
    {
        using var http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(8) };
        var typed = new Uri(url);
        var root = new Uri(typed.GetLeftPart(UriPartial.Authority) + "/");
        var plain = new Uri(typed.GetLeftPart(UriPartial.Path));
        if (!plain.AbsoluteUri.EndsWith('/')) plain = new Uri(plain.AbsoluteUri + "/");

        foreach (var address in new[] { plain, root }.Distinct())
        {
            try
            {
                using var response = await http.GetAsync(new Uri(address, HealthPath));
                if (!response.IsSuccessStatusCode || !ServerProbe.IsAlive(response)) continue;
                var final = response.RequestMessage?.RequestUri?.GetLeftPart(UriPartial.Path);
                return final != null && final.EndsWith("/" + HealthPath, StringComparison.Ordinal) ? final[..^HealthPath.Length] : address.AbsoluteUri;
            }
            catch (Exception ex) when (ServerReachability.IsConnectionFailure(ex))
            {
                return null;
            }
        }
        return null;
    }

    private const string HealthPath = "api/health";

    public static bool Same(string? a, string? b) => string.Equals(a?.TrimEnd('/'), b?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
