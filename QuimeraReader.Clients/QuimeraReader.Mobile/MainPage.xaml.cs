namespace QuimeraReader.Mobile;

public partial class MainPage : ContentPage
{
    private static WeakReference<MainPage>? _current;

#if ANDROID
    // Segundo Atrás en la raíz antes de este instante: se sale
    private DateTime _exitArmedUntil = DateTime.MinValue;
#endif

    public MainPage()
    {
        InitializeComponent();
        _current = new WeakReference<MainPage>(this);
#if ANDROID || WINDOWS
        blazorWebView.WebResourceRequested += QuimeraReader.Mobile.Services.MediaProxyInterceptor.OnWebResourceRequested;
#endif
#if ANDROID
        // El WebView de Android pinta blanco hasta que carga el HTML: se le da el fondo de la pantalla de arranque
        blazorWebView.HandlerChanged += (_, _) =>
        {
            if (blazorWebView.Handler?.PlatformView is Android.Webkit.WebView androidWebView)
            {
                androidWebView.SetBackgroundColor(Android.Graphics.Color.ParseColor("#1A1A1A"));
            }
        };
#endif
    }

    private static MainPage? Current => _current != null && _current.TryGetTarget(out var page) ? page : null;

    /// <summary>
    /// Fondo nativo que queda detrás de las barras del sistema (de borde a borde desde Android 15): se iguala al de la
    /// cabecera y al de la barra inferior de la página para que las barras parezcan parte de la app.
    /// </summary>
    public static void SetChromeBackground(Color top, Color bottom)
    {
        var page = Current;
        if (page == null) return;
        page.BackgroundColor = top;
        page.rootGrid.BackgroundColor = bottom;
    }

    /// <summary>Ejecuta JavaScript en la página (sin esperar resultado). Seguro desde cualquier hilo.</summary>
    public static void EvaluateJavaScript(string script)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
#if ANDROID
            if (Current?.blazorWebView.Handler?.PlatformView is Android.Webkit.WebView webView)
            {
                webView.EvaluateJavascript(script, null);
            }
#endif
        });
    }

    protected override bool OnBackButtonPressed()
    {
#if ANDROID
        if (blazorWebView?.Handler?.PlatformView is Android.Webkit.WebView androidWebView)
        {
            // WebView.GoBack() se salta las entradas de pushState sin gesto del usuario (Biblioteca → Géneros → Ajustes
            // volvía directo a Biblioteca): la página decide con history.back() (wwwroot/js/host-bridge.js)
            androidWebView.EvaluateJavascript(
                "(function(){try{return window.qrHost?window.qrHost.back()+'|'+window.qrHost.lang():'missing';}catch(e){return 'error';}})()",
                new JsResultCallback(result => OnBackResult(androidWebView, result)));
            return true;
        }
#endif
        return base.OnBackButtonPressed();
    }

#if ANDROID
    private void OnBackResult(Android.Webkit.WebView webView, string? raw)
    {
        // EvaluateJavascript devuelve el valor como JSON: "\"back|es\""
        var result = (raw ?? "").Trim('"');
        var parts = result.Split('|');
        switch (parts[0])
        {
            case "back":
            case "closed":
            case "home":
                _exitArmedUntil = DateTime.MinValue;
                return;
            case "root":
                break;
            default:
                // La página aún no cargó el puente: comportamiento clásico
                if (webView.CanGoBack())
                {
                    webView.GoBack();
                    return;
                }
                break;
        }

        if (DateTime.UtcNow <= _exitArmedUntil)
        {
            _exitArmedUntil = DateTime.MinValue;
            // Se manda la app al fondo en vez de destruir la actividad: si suena un audiolibro sigue sonando
            Platform.CurrentActivity?.MoveTaskToBack(true);
            return;
        }

        _exitArmedUntil = DateTime.UtcNow.AddSeconds(2);
        var lang = parts.Length > 1 ? parts[1] : "es";
        var message = lang.StartsWith("es", StringComparison.OrdinalIgnoreCase)
            ? "Pulsa Atrás otra vez para salir"
            : "Press Back again to exit";
        Android.Widget.Toast.MakeText(Platform.AppContext, message, Android.Widget.ToastLength.Short)?.Show();
    }

    private sealed class JsResultCallback : Java.Lang.Object, Android.Webkit.IValueCallback
    {
        private readonly Action<string?> _onResult;

        public JsResultCallback(Action<string?> onResult) => _onResult = onResult;

        public void OnReceiveValue(Java.Lang.Object? value) => _onResult(value?.ToString());
    }
#endif
}
