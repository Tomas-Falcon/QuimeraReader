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
            return new HttpClient(new QuimeraReader.Shared.Services.AuthHeaderHandler(() => config.AuthToken, new HttpClientHandler()))
            {
                BaseAddress = new Uri(url),
                Timeout = TimeSpan.FromSeconds(25)
            };
        });
        builder.Services.AddScoped<QuimeraReader.Shared.Services.AuthStateService>();

        builder.Services.AddScoped<QuimeraReader.Shared.Services.IBookService, QuimeraReader.Shared.Services.BookService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.ISettingsService, QuimeraReader.Shared.Services.SettingsService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.IScanService, QuimeraReader.Shared.Services.ScanService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.ITranslationService, QuimeraReader.Shared.Services.TranslationService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.ToastService>();
        builder.Services.AddScoped<QuimeraReader.Shared.Services.CollectionsService>();

        builder.Services.AddDbContext<QuimeraReader.Mobile.Data.LocalAppDbContext>();
        builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.ILocalBookRepository, QuimeraReader.Mobile.Data.LocalBookRepository>();
        builder.Services.AddSingleton<QuimeraReader.Shared.Interfaces.IOfflineSyncWorker, QuimeraReader.Mobile.Services.MauiOfflineSyncWorker>();
        builder.Services.AddSingleton<QuimeraReader.Shared.Interfaces.ILocalMediaServer, QuimeraReader.Mobile.Services.MobileLocalMediaServer>();


		return builder.Build();
	}
}



