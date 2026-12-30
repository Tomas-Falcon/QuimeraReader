using QuimeraReader.Shared.Services;

namespace QuimeraReader.Mobile.Services;

/// <summary>
/// Atiende las peticiones a <see cref="MediaProxy.PathPrefix"/> del WebView reenviándolas al servidor con el HttpClient nativo.
/// Evita el bloqueo por "mixed content" (la app corre en https://0.0.0.1 y el servidor suele ser http://) y añade la API key
/// en cabecera. Reenvía Range para que el audio pueda hacer streaming y saltos (206 Partial Content).
/// También sirve las descargas offline (<see cref="MediaProxy.LocalPathPrefix"/>).
/// </summary>
public static class MediaProxyInterceptor
{
    // Sin timeout global: un audiolibro puede tardar en descargarse; la cancelación la gestiona el propio WebView
    private static readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Si el servidor responde: estas peticiones ocupan los hilos del WebView y sin esto lo bloqueaban sin red.</summary>
    public static ServerReachability Reachability { get; } =
        new(ServerProbe.Create(() => Preferences.Default.Get(MobileServerConfigService.ServerUrlKey, "")));

    /// <summary>Portadas ya vistas: se sirven sin preguntar al servidor.</summary>
    public static CoverDiskCache Covers { get; } = new(Path.Combine(FileSystem.AppDataDirectory, "covers"));

    private static bool IsOffline => Reachability.IsDown || Preferences.Default.Get("ForceOffline", false);

    private static Task<HttpResponseMessage> SendAsync(Uri target, string? range) =>
        IsOffline
            ? throw new ServerUnreachableException()
            : Reachability.GuardAsync(token => _http.SendAsync(BuildRequest(target, range), HttpCompletionOption.ResponseHeadersRead, token), isAlive: ServerProbe.IsAlive);

    // Content-Length y Content-Type NO se copian a mano en Android: el WebView los añade él mismo (del mimeType y de
    // available() del stream) y, si además van en las cabeceras, quedan duplicados ("0, 2097152") y el audio se corta.
    private static readonly string[] ForwardedResponseHeaders =
    {
        "Content-Range", "Accept-Ranges", "Cache-Control", "Last-Modified", "ETag"
    };

    public static void OnWebResourceRequested(object? sender, WebViewWebResourceRequestedEventArgs e)
    {
        if (e.Uri.AbsolutePath.StartsWith(MediaProxy.LocalPathPrefix, StringComparison.Ordinal))
        {
            e.Handled = true;
            ServeLocalFile(e);
            return;
        }

        if (!e.Uri.AbsolutePath.StartsWith(MediaProxy.PathPrefix, StringComparison.Ordinal)) return;

        e.Handled = true;

        var serverUrl = Preferences.Default.Get(MobileServerConfigService.ServerUrlKey, "");
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            e.SetResponse(503, "Server not configured");
            return;
        }

        var relative = e.Uri.AbsolutePath.Substring(MediaProxy.PathPrefix.Length) + e.Uri.Query;
        if (MediaProxy.ResolveTarget(serverUrl, relative) is not { } target)
        {
            e.SetResponse(400, "Bad Request");
            return;
        }
        var range = GetRequestHeader(e, "Range");

        if (Covers.Find(relative, IsOffline) is { } cover)
        {
            ServeCover(e, cover);
            return;
        }

#if WINDOWS
        // En Windows el evento llega por el hilo de UI: se difiere la respuesta de WebView2 para no bloquearlo
        if (e.PlatformArgs?.RequestEventArgs is { } windowsArgs && e.PlatformArgs.Sender is { } coreWebView)
        {
            RespondDeferred(coreWebView, windowsArgs, target, relative, range);
            return;
        }
#endif

        try
        {
            // El estado y las cabeceras (206, Content-Range) deben conocerse antes de responder, así que se espera a las cabeceras.
            // Task.Run evita bloquear un posible contexto de sincronización; el cuerpo se transmite después en streaming.
            var response = Task.Run(() => SendAsync(target, range)).GetAwaiter().GetResult();

            var headers = NewHeaders();
            foreach (var name in ForwardedResponseHeaders)
            {
                if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                {
                    headers[name] = string.Join(", ", values);
                }
            }

            var status = (int)response.StatusCode;
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var length = response.Content.Headers.ContentLength ?? -1;
            long start = 0;
            if (status == 206 && LocalMediaFile.ParseContentRange(headers.GetValueOrDefault("Content-Range")) is { } served)
            {
                start = served.Start;
                if (length < 0) length = served.Length;
            }

            Stream body;
            if (status == 200 && CoverDiskCache.IsCover(relative))
            {
                var image = Task.Run(() => response.Content.ReadAsByteArrayAsync()).GetAwaiter().GetResult();
                _ = Covers.SaveAsync(relative, image);
                body = new MemoryStream(image);
                length = image.Length;
            }
            else body = Task.Run(() => response.Content.ReadAsStreamAsync()).GetAwaiter().GetResult();
            Respond(e, status, response.ReasonPhrase, contentType, headers, body, start, length);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaProxy] Error reenviando {target}: {ex.Message}");
            e.SetResponse(502, "Bad Gateway");
        }
    }

    private static void ServeCover(WebViewWebResourceRequestedEventArgs e, string path)
    {
        try
        {
            var image = File.ReadAllBytes(path);
            var headers = NewHeaders();
            // Que el WebView la conserve en memoria: la URL cambia con cada portada nueva
            headers["Cache-Control"] = "public, max-age=86400";
            Respond(e, 200, "OK", CoverDiskCache.ContentType(image) ?? "image/jpeg", headers, new MemoryStream(image), 0, image.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            e.SetResponse(404, "Not Found");
        }
    }

    /// <summary>
    /// Sirve una descarga offline (ver <see cref="MobileLocalMediaServer"/>) desde la carpeta de datos de la app, con el
    /// tramo pedido en Range para que el audio pueda saltar sin leer el archivo entero. Un tramo abierto ("bytes=a-")
    /// se sirve hasta el final con un FileStream posicionado: el WebView lee lo que necesita y corta la conexión.
    /// </summary>
    private static void ServeLocalFile(WebViewWebResourceRequestedEventArgs e)
    {
        try
        {
            var path = LocalMediaFile.ResolveFile(FileSystem.AppDataDirectory, e.Uri.AbsolutePath.Substring(MediaProxy.LocalPathPrefix.Length));
            if (path == null)
            {
                e.SetResponse(404, "Not Found");
                return;
            }

            var length = new FileInfo(path).Length;
            var contentType = LocalMediaFile.ContentType(path);
            var headers = NewHeaders();
            headers["Accept-Ranges"] = "bytes";
            var range = LocalMediaFile.ParseRange(GetRequestHeader(e, "Range"), length);

            if (range == null)
            {
                Respond(e, 200, "OK", contentType, headers, OpenShared(path), 0, length);
                return;
            }

            headers["Content-Range"] = range.ContentRange(length);
            if (!range.Satisfiable)
            {
                Respond(e, 416, "Range Not Satisfiable", contentType, headers, new MemoryStream(), 0, 0);
                return;
            }

            var fs = OpenShared(path);
            fs.Seek(range.Start, SeekOrigin.Begin);
            Respond(e, 206, "Partial Content", contentType, headers, fs, range.Start, range.Length);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaProxy] Error sirviendo archivo local {e.Uri.AbsolutePath}: {ex.Message}");
            e.SetResponse(500, "Internal Server Error");
        }
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);

    // Las respuestas de otro "origen" lógico necesitan CORS para que fetch() (epub.js) pueda leerlas; aquí es el mismo origen
    private static Dictionary<string, string> NewHeaders() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Access-Control-Allow-Origin"] = "*"
    };

    private static string? GetRequestHeader(WebViewWebResourceRequestedEventArgs e, string name) =>
        e.Headers?.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>
    /// Entrega la respuesta. <paramref name="start"/> es el byte del recurso en el que empieza <paramref name="body"/> y
    /// <paramref name="length"/> los bytes que contiene (-1 si no se sabe).
    /// </summary>
    private static void Respond(WebViewWebResourceRequestedEventArgs e, int status, string? reason, string contentType,
        Dictionary<string, string> headers, Stream body, long start, long length)
    {
        if (string.IsNullOrWhiteSpace(reason)) reason = status is >= 200 and < 300 ? "OK" : "Error";
#if ANDROID
        if (e.PlatformArgs != null)
        {
            // Respuesta nativa: el tipo MIME va en su parámetro (no en las cabeceras) y el cuerpo es un stream que el
            // WebView puede recortar según el Range de la petición (ver RangedInputStream). InputStreamInvoker hace que el
            // binding entregue el InputStream de Java tal cual, en vez de envolverlo en un adaptador sin available()/skip().
            var (mime, charset) = SplitContentType(contentType);
            var javaStream = new QuimeraReader.Mobile.Platforms.Android.RangedInputStream(body, start, length);
            e.PlatformArgs.Response = new Android.Webkit.WebResourceResponse(mime, charset, status, reason, headers,
                new Android.Runtime.InputStreamInvoker(javaStream));
            return;
        }
#endif
        headers["Content-Type"] = contentType;
        e.SetResponse(status, reason, headers, body);
    }

    private static (string Mime, string? Charset) SplitContentType(string contentType)
    {
        var parts = contentType.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var mime = parts.Length > 0 ? parts[0] : "application/octet-stream";
        string? charset = null;
        foreach (var part in parts.Skip(1))
        {
            if (part.StartsWith("charset=", StringComparison.OrdinalIgnoreCase)) charset = part.Substring(8).Trim('"');
        }
        return (mime, charset);
    }

    private static HttpRequestMessage BuildRequest(Uri target, string? range)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, target);
        var token = MobileServerConfigService.CurrentToken;
        if (!string.IsNullOrWhiteSpace(token)) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (!string.IsNullOrEmpty(range)) request.Headers.TryAddWithoutValidation("Range", range);
        return request;
    }

#if WINDOWS
    private static void RespondDeferred(Microsoft.Web.WebView2.Core.CoreWebView2 coreWebView,
        Microsoft.Web.WebView2.Core.CoreWebView2WebResourceRequestedEventArgs args, Uri target, string relative, string? range)
    {
        var deferral = args.GetDeferral();
        _ = Task.Run(async () =>
        {
            int status;
            string reason;
            string headers = "Access-Control-Allow-Origin: *";
            // WebView2 necesita un stream con posición: se carga la respuesta en memoria. El audio llega por
            // peticiones Range (trozos), así que no se descarga el archivo entero de una vez.
            var body = new MemoryStream();
            try
            {
                using var response = await SendAsync(target, range);
                status = (int)response.StatusCode;
                reason = response.ReasonPhrase ?? "OK";
                // WebView2 (a diferencia del WebView de Android) no añade Content-Type/Length por su cuenta
                foreach (var name in ForwardedResponseHeaders.Append("Content-Type").Append("Content-Length"))
                {
                    if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                    {
                        headers += $"\r\n{name}: {string.Join(", ", values)}";
                    }
                }
                await response.Content.CopyToAsync(body);
                if (status == 200 && CoverDiskCache.IsCover(relative)) await Covers.SaveAsync(relative, body.ToArray());
                body.Position = 0;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MediaProxy] Error reenviando {target}: {ex.Message}");
                status = 502;
                reason = "Bad Gateway";
            }

            // Los objetos de WebView2 solo se pueden usar desde su hilo de UI
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                try
                {
                    args.Response = coreWebView.Environment.CreateWebResourceResponse(
                        System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(body), status, reason, headers);
                }
                finally
                {
                    deferral.Complete();
                }
            });
        });
    }
#endif
}
