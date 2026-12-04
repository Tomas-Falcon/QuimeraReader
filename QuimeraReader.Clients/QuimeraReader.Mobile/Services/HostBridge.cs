using Microsoft.JSInterop;

namespace QuimeraReader.Mobile.Services;

/// <summary>
/// Métodos que llama wwwroot/js/host-bridge.js (DotNet.invokeMethodAsync('QuimeraReader.Mobile', ...)).
/// Solo hacen algo en Android; en el resto de plataformas son no-ops para que la página no tenga que distinguir.
/// </summary>
public static class HostBridge
{
    /// <summary>Estado del &lt;audio&gt; del lector que se refleja en la notificación y la pantalla de bloqueo</summary>
    public sealed class MediaState
    {
        public bool Playing { get; set; }
        public double Position { get; set; }
        public double Duration { get; set; }
        public double Rate { get; set; } = 1;
        public string? Title { get; set; }
        public string? Subtitle { get; set; }
    }

    /// <summary>
    /// Colorea las barras del sistema con el fondo de la app (o del lector) y elige iconos claros u oscuros.
    /// Con <paramref name="immersive"/> las oculta (vuelven un momento al deslizar desde el borde).
    /// </summary>
    [JSInvokable]
    public static void SetSystemChrome(string topColor, bool topIsLight, string bottomColor, bool bottomIsLight, bool immersive)
    {
#if ANDROID
        MainThread.BeginInvokeOnMainThread(() =>
            QuimeraReader.Mobile.Platforms.Android.SystemChrome.Apply(topColor, topIsLight, bottomColor, bottomIsLight, immersive));
#endif
    }

    [JSInvokable]
    public static void OnMediaState(MediaState state)
    {
#if ANDROID
        MainThread.BeginInvokeOnMainThread(() => QuimeraReader.Mobile.Platforms.Android.AudioPlaybackService.Update(state));
#endif
    }

    [JSInvokable]
    public static void OnMediaStopped()
    {
#if ANDROID
        MainThread.BeginInvokeOnMainThread(QuimeraReader.Mobile.Platforms.Android.AudioPlaybackService.StopPlayback);
#endif
    }

    /// <summary>Ejecuta un comando de reproducción (desde la notificación o la pantalla de bloqueo) en la página</summary>
    public static void SendMediaCommand(string command, double argument = 0)
    {
        var arg = argument.ToString(System.Globalization.CultureInfo.InvariantCulture);
        MainPage.EvaluateJavaScript($"window.qrHost && window.qrHost.media.command('{command}', {arg})");
    }
}
