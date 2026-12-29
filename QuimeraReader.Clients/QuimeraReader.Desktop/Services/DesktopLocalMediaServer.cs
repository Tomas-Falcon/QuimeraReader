using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Tasks;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Desktop.Services;

/// <summary>
/// Servidor HTTP de loopback que sirve al WebView de Photino las descargas offline (el WebView no carga rutas
/// del disco en &lt;audio src&gt;). Escucha solo en localhost, en un puerto libre, y exige un token aleatorio en la
/// ruta; solo sirve archivos sueltos de la carpeta de datos de la app. Atiende Range para poder saltar en el audio.
/// </summary>
public sealed class DesktopLocalMediaServer : ILocalMediaServer, IDisposable
{
    // Tramo máximo por respuesta: el reproductor pide el resto con nuevas peticiones Range
    private const long MaxChunk = 16 * 1024 * 1024;

    private readonly string _directory;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly object _startLock = new();
    // Reenvío al servidor: sin límite de tiempo global (un audio largo se sirve en streaming)
    private static readonly HttpClient RemoteClient = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    private HttpListener? _listener;
    private string? _baseUrl;

    private readonly ServerReachability _reachability;
    private readonly CoverDiskCache _covers;
    private readonly INetworkStateService _network;

    public DesktopLocalMediaServer(ServerReachability reachability, CoverDiskCache covers, INetworkStateService network)
    {
        _reachability = reachability;
        _covers = covers;
        _network = network;
        _directory = Path.GetFullPath(DesktopStorage.AppDataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public string? GetUrl(string localFilePath)
    {
        if (string.IsNullOrEmpty(localFilePath) || !File.Exists(localFilePath)) return null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(localFilePath));
        if (!string.Equals(directory, _directory, StringComparison.OrdinalIgnoreCase)) return null;

        var baseUrl = EnsureStarted();
        return baseUrl == null ? null : baseUrl + Uri.EscapeDataString(Path.GetFileName(localFilePath));
    }

    /// <summary>
    /// El WebView no puede mandar la cabecera Authorization en &lt;img&gt;/&lt;audio&gt;: estas URLs de loopback reenvían
    /// la petición al servidor con el token de sesión, sin que el token aparezca nunca en una URL.
    /// Solo se reenvía bajo api/media/.
    /// </summary>
    public string? GetRemoteUrl(string serverRelativePath)
    {
        var relative = serverRelativePath.TrimStart('/');
        if (!relative.StartsWith("api/media/", StringComparison.OrdinalIgnoreCase)) return null;
        var baseUrl = EnsureStarted();
        return baseUrl == null ? null : baseUrl + "r/" + relative;
    }

    private string? EnsureStarted()
    {
        lock (_startLock)
        {
            if (_baseUrl != null) return _baseUrl;
            try
            {
                var port = GetFreePort();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://localhost:{port}/");
                listener.Start();
                _listener = listener;
                _baseUrl = $"http://localhost:{port}/{_token}/";
                _ = Task.Run(AcceptLoopAsync);
                return _baseUrl;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LocalMediaServer] No se pudo arrancar: {ex.Message}");
                return null;
            }
        }
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        while (_listener is { IsListening: true } listener)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch
            {
                return; // listener detenido
            }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            response.AddHeader("Access-Control-Allow-Origin", "*");
            var segments = context.Request.Url?.AbsolutePath.Trim('/').Split('/') ?? Array.Empty<string>();
            if (segments.Length > 2 && segments[0] == _token && segments[1] == "r")
            {
                await ForwardAsync(context, string.Join('/', segments, 2, segments.Length - 2) + context.Request.Url!.Query);
                return;
            }
            var path = segments.Length == 2 && segments[0] == _token ? LocalMediaFile.ResolveFile(_directory, segments[1]) : null;
            if (path == null)
            {
                response.StatusCode = 404;
                return;
            }

            var length = new FileInfo(path).Length;
            response.ContentType = LocalMediaFile.ContentType(path);
            response.AddHeader("Accept-Ranges", "bytes");

            var range = LocalMediaFile.ParseRange(context.Request.Headers["Range"], length, MaxChunk);
            if (range is { Satisfiable: false })
            {
                response.StatusCode = 416;
                response.AddHeader("Content-Range", range.ContentRange(length));
                return;
            }

            long start = range?.Start ?? 0;
            long count = range?.Length ?? length;
            if (range != null)
            {
                response.StatusCode = 206;
                response.AddHeader("Content-Range", range.ContentRange(length));
            }
            response.ContentLength64 = count;
            if (context.Request.HttpMethod == "HEAD") return;

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
            fs.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[81920];
            while (count > 0)
            {
                var read = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)));
                if (read == 0) break;
                await response.OutputStream.WriteAsync(buffer.AsMemory(0, read));
                count -= read;
            }
        }
        catch (HttpListenerException)
        {
            // El reproductor cancela peticiones al saltar en el audio: no es un error
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LocalMediaServer] Error sirviendo {context.Request.Url}: {ex.Message}");
            try { response.StatusCode = 500; } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Responder 500 en el servidor de medios"); }
        }
        finally
        {
            try { response.Close(); } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Cerrar la respuesta de medios"); }
        }
    }

    private async Task ForwardAsync(HttpListenerContext context, string relative)
    {
        var response = context.Response;
        var serverUrl = DesktopServerConfigService.CurrentServerUrl;
        if (serverUrl == null || !relative.StartsWith("api/media/", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 404;
            return;
        }

        // Portadas ya vistas: del disco, sin preguntar al servidor
        if (_covers.Find(relative, _network.IsOffline) is { } cover)
        {
            await RespondImageAsync(response, await File.ReadAllBytesAsync(cover));
            return;
        }
        if (_network.IsOffline)
        {
            response.StatusCode = 503;
            return;
        }

        HttpRequestMessage NewRequest()
        {
            var request = new HttpRequestMessage(context.Request.HttpMethod == "HEAD" ? HttpMethod.Head : HttpMethod.Get, new Uri(new Uri(serverUrl), relative));
            var token = DesktopServerConfigService.CurrentToken;
            if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var range = context.Request.Headers["Range"];
            if (!string.IsNullOrEmpty(range)) request.Headers.TryAddWithoutValidation("Range", range);
            return request;
        }

        using var upstream = await _reachability.GuardAsync(
            token => RemoteClient.SendAsync(NewRequest(), HttpCompletionOption.ResponseHeadersRead, token), isAlive: ServerProbe.IsAlive);
        if (upstream.StatusCode == HttpStatusCode.OK && context.Request.HttpMethod == "GET" && CoverDiskCache.IsCover(relative))
        {
            var image = await upstream.Content.ReadAsByteArrayAsync();
            await _covers.SaveAsync(relative, image);
            await RespondImageAsync(response, image);
            return;
        }
        response.StatusCode = (int)upstream.StatusCode;
        foreach (var header in new[] { "Accept-Ranges", "Cache-Control", "ETag", "Last-Modified" })
        {
            if (upstream.Headers.TryGetValues(header, out var values)) response.AddHeader(header, string.Join(",", values));
        }
        if (upstream.Content.Headers.ContentType is { } contentType) response.ContentType = contentType.ToString();
        if (upstream.Content.Headers.ContentRange is { } contentRange) response.AddHeader("Content-Range", contentRange.ToString());
        if (upstream.Content.Headers.ContentLength is { } contentLength) response.ContentLength64 = contentLength;
        if (upstream.Content.Headers.LastModified is { } lastModified) response.AddHeader("Last-Modified", lastModified.ToString("R"));
        if (context.Request.HttpMethod == "HEAD") return;

        await using var body = await upstream.Content.ReadAsStreamAsync();
        await body.CopyToAsync(response.OutputStream);
    }

    private static async Task RespondImageAsync(HttpListenerResponse response, byte[] image)
    {
        response.ContentType = CoverDiskCache.ContentType(image) ?? "image/jpeg";
        // La URL lleva la versión de la portada: una nueva es otra URL
        response.AddHeader("Cache-Control", "public, max-age=86400");
        response.ContentLength64 = image.Length;
        await response.OutputStream.WriteAsync(image);
    }

    public void Dispose()
    {
        try { _listener?.Close(); } catch (Exception ignored) { QuimeraReader.Shared.ClientLog.Swallowed(ignored, "Parar el servidor de medios"); }
    }
}
