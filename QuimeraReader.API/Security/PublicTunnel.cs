namespace QuimeraReader.API.Security;

/// <summary>
/// Peticiones que entran por el túnel público (Tailscale Funnel o el server block público de nginx). Por ahí el rol
/// Admin no existe: su login se rechaza y los endpoints de administración responden 403. Las cabeceras las pone el
/// proxy (el cliente no puede quitarlas); quien entra por la tailnet no las lleva.
/// </summary>
public static class PublicTunnel
{
    public const string FunnelHeader = "Tailscale-Funnel-Request";
    public const string PublicHeader = "X-Quimera-Public";

    public static bool IsPublic(HttpRequest request) =>
        request.Headers.ContainsKey(FunnelHeader)
        || string.Equals(request.Headers[PublicHeader].ToString().Trim(), "1", StringComparison.Ordinal);
}
