using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace QuimeraReader.Infrastructure.Services;

/// <summary>
/// Descarga de portadas externas. La URL la da un servicio de metadatos (o el editor), así que el cliente
/// <see cref="ClientName"/> solo conecta con direcciones públicas y la descarga tiene un tamaño máximo.
/// </summary>
public static class RemoteImages
{
    public const string ClientName = "covers";
    public const int MaxBytes = 15 * 1024 * 1024;

    /// <summary>
    /// La dirección se comprueba al conectar, con el DNS ya resuelto: también vale para las redirecciones y para un
    /// nombre que cambie de IP. Sin proxy, porque entonces el destino lo resolvería él.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = (await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken)).Where(IsPublic).ToArray();
            if (addresses.Length == 0) throw new HttpRequestException($"{context.DnsEndPoint.Host} no es una dirección pública.");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    /// <summary>Los bytes de la imagen, o null si el servicio no la da o pasa de <paramref name="maxBytes"/>.</summary>
    public static async Task<byte[]?> DownloadAsync(HttpClient client, string url, CancellationToken cancellationToken = default, int maxBytes = MaxBytes)
    {
        // Con ResponseHeadersRead, el Timeout del cliente no cubre la lectura del cuerpo
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(client.Timeout);

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) return null;

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var result = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (result.Length + read > maxBytes) return null;
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // NAT64 (64:ff9b::/96) y 6to4 (2002::/16) llevan dentro una IPv4: cuenta esa
            if (b.AsSpan(0, 12).SequenceEqual(new byte[] { 0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0 })) return IsPublic(new IPAddress(b.AsSpan(12, 4)));
            if (b[0] == 0x20 && b[1] == 0x02) return IsPublic(new IPAddress(b.AsSpan(2, 4)));
            // Lo demás asignado como público es 2000::/3 (fuera quedan ::1, fc00::/7, fe80::/10 y multicast)
            return (b[0] & 0xE0) == 0x20;
        }
        return !(b[0] is 0 or 10 or 127 or >= 224
            || (b[0] == 100 && (b[1] & 0xC0) == 64) // CGNAT, el rango de Tailscale
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && (b[1] & 0xF0) == 16)
            || (b[0] == 192 && b[1] == 168));
    }
}
