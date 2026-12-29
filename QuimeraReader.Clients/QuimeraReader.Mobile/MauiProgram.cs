using Microsoft.Extensions.Logging;
using Radzen;
#if ANDROID
using Android.Webkit;
using Microsoft.AspNetCore.Components.WebView.Maui;
#endif

namespace QuimeraReader.Mobile;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
			});

		builder.Services.AddMauiBlazorWebView();
		builder.Services.AddSingleton<QuimeraReader.Shared.Interfaces.INetworkStateService, QuimeraReader.Mobile.Services.MauiNetworkStateService>();

#if ANDROID
        BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping("AllowMixedContent", (handler, view) =>
        {
            handler.PlatformView.Settings.MixedContentMode = MixedContentHandling.AlwaysAllow;
        });
        BlazorWebViewHandler.BlazorWebViewMapper.AppendToMapping("SaneViewport", (handler, view) =>
        {
            // Explícito en vez de depender de los valores por defecto del fabricante (MIUI y otros los cambian):
            // ancho de diseño = ancho del WebView, sin vista general alejada y sin escalar el texto con la fuente del sistema
            var settings = handler.PlatformView.Settings;
            settings.UseWideViewPort = false;
            settings.LoadWithOverviewMode = false;
            settings.TextZoom = 100;
            settings.SetSupportZoom(false);
            settings.BuiltInZoomControls = false;
            settings.DisplayZoomControls = false;
        });
#if DEBUG
        // Depuración remota (chrome://inspect) en compilaciones Debug
        Android.Webkit.WebView.SetWebContentsDebuggingEnabled(true);
#endif
#endif


        builder.Services.AddRadzenComponents();


#if DEBUG
        builder.Services.AddBlazorWebViewDeveloperTools();
		builder.Logging.AddDebug();
#endif

#if ANDROID || IOS
        builder.Logging.AddProvider(new QuimeraReader.Mobile.Logging.MauiDbLoggerProvider());
#endif
		
        builder.Services.AddScoped<QuimeraReader.Shared.Services.IServerConfigService, QuimeraReader.Mobile.Services.MobileServerConfigService>();
        
        builder.Services.AddScoped(sp => 
        {
            var config = sp.GetRequiredService<QuimeraReader.Shared.Services.IServerConfigService>();
            var defaultUrl = DeviceInfo.Platform == DevicePlatform.Android ? "http://10.0.2.2:5000/" : "http://localhost:5000/";
            var url = config.ServerUrl ?? defaultUrl;
            // La sesión va como Bearer (token en SecureStorage); el handler la lee en cada petición
#if ANDROID
            // Servidor apagado o inalcanzable (Tailscale caído): fallar en segundos al conectar en vez de esperar los 25 s
            // del timeout total, para que la biblioteca pase pronto a las descargas offline o al error con "Reintentar"
            HttpMessageHandler inner = new Xamarin.Android.Net.AndroidMessageHandler { ConnectTimeout = TimeSpan.FromSeconds(8) };
#else
            HttpMessageHandler inner = new HttpClientHandler();
#endif
            var network = sp.GetRequiredService<QuimeraReader.Shared.Interfaces.INetworkStateService>();
            return new HttpClient(new QuimeraReader.Shared.Services.AuthHeaderHandler(() => config.AuthToken, inner,
                sp.GetRequiredService<QuimeraReader.Shared.Services.ServerReachability>(), () => network.IsOffline))
            {
                BaseAddress = new Uri(url),
                Timeout = TimeSpan.FromSeconds(25)
            };
        });
        builder.Services.AddScoped<QuimeraReader.Shared.Services.AuthStateService>();

        // Lo último que mandó el servidor (listas, portadas) y lo leído sin enviar: para usar la app sin conexión.
        // El proxy de medios los comparte y atiende al WebView fuera del contenedor, así que las instancias son únicas
        builder.Services.AddSingleton(QuimeraReader.Mobile.Services.MediaProxyInterceptor.Reachability);
        builder.Services.AddSingleton(QuimeraReader.Mobile.Services.MediaProxyInterceptor.Covers);
        builder.Services.AddSingleton<QuimeraReader.Shared.Services.IResponseCache>(new QuimeraReader.Shared.Services.FileResponseCache(
            Path.Combine(FileSystem.AppDataDirectory, "responses")));
        builder.Services.AddSingleton(new QuimeraReader.Shared.Services.PendingReading(Path.Combine(FileSystem.AppDataDirectory, "pending-reading.json")));
        builder.Services.AddScoped<QuimeraReader.Shared.Services.CachedReads>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.PendingReadingSender>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.OfflineWarmup>();

        builder.Services.AddScoped<QuimeraReader.Shared.Services.IBookService, QuimeraReader.Shared.Services.BookService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.ISettingsService, QuimeraReader.Shared.Services.SettingsService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.IReadingService, QuimeraReader.Shared.Services.ReadingService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.IScanService, QuimeraReader.Shared.Services.ScanService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.ITranslationService, QuimeraReader.Shared.Services.TranslationService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.ToastService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.UploadService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.CollectionsService>();

        builder.Services.AddDbContext<QuimeraReader.Mobile.Data.LocalAppDbContext>();
        builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.ILocalBookRepository, QuimeraReader.Mobile.Data.LocalBookRepository>();
        builder.Services.AddSingleton<QuimeraReader.Shared.Interfaces.IOfflineSyncWorker, QuimeraReader.Mobile.Services.MauiOfflineSyncWorker>();
        builder.Services.AddSingleton<QuimeraReader.Shared.Interfaces.ILocalMediaServer, QuimeraReader.Mobile.Services.MobileLocalMediaServer>();
        builder.Services.AddSingleton<QuimeraReader.Shared.Services.IOfflinePageStore>(sp => new QuimeraReader.Shared.Services.FileOfflinePageStore(
            FileSystem.AppDataDirectory, sp.GetService<QuimeraReader.Shared.Interfaces.ILocalMediaServer>()));
#if ANDROID
        // "Compartir con QuimeraReader": fuera de la caché (lo pendiente no se puede perder) y de las copias de seguridad
        builder.Services.AddSingleton(new QuimeraReader.Shared.Services.SharedFileInbox(
            Path.Combine(Android.App.Application.Context.NoBackupFilesDir!.AbsolutePath, "shared"), QuimeraReader.Shared.Services.UploadService.MaxFileSize));
        // Actualizar la app desde la propia app (APK de las releases de GitHub)
        builder.Services.AddSingleton<QuimeraReader.Shared.Services.IAppUpdateService, QuimeraReader.Mobile.Services.AndroidAppUpdateService>();
#elif WINDOWS
        builder.Services.AddSingleton<QuimeraReader.Shared.Services.IAppUpdateService>(new QuimeraReader.Shared.Services.DesktopAppUpdateService(
            key => Preferences.Default.Get(key, string.Empty), (key, value) => Preferences.Default.Set(key, value ?? string.Empty),
            Path.Combine(FileSystem.CacheDirectory, "updates"),
            () => MainThread.BeginInvokeOnMainThread(() => Application.Current?.Quit())));
#endif


        // Ya, mientras se carga la interfaz: si no hay servidor, al pintar la biblioteca ya se sabe y se usa lo guardado
        _ = QuimeraReader.Mobile.Services.MediaProxyInterceptor.Reachability.CheckAsync();
        QuimeraReader.Mobile.Data.LocalBookRepository.WarmUp();
		var app = builder.Build();
		QuimeraReader.Shared.ClientLog.Initialize(app.Services.GetRequiredService<ILoggerFactory>());
		return app;
	}
}



