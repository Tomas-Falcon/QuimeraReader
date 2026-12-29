using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Photino.Blazor;
using Radzen;
using QuimeraReader.Desktop.Data;
using QuimeraReader.Desktop.Services;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Desktop;

public class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Arrancado por la versión anterior para sustituirla: ni ventana ni servicios
        if (FolderUpdate.RunIfRequested(args)) return;

        var appBuilder = PhotinoBlazorAppBuilder.CreateDefault(args);

        // UI Components
        appBuilder.Services.AddRadzenComponents();
        appBuilder.Services.AddLogging(logging =>
        {
            logging.AddConsole();
            logging.SetMinimumLevel(LogLevel.Information);
        });

        // Desktop Services
        appBuilder.Services.AddSingleton<INetworkStateService, DesktopNetworkStateService>();
        appBuilder.Services.AddScoped<IServerConfigService, DesktopServerConfigService>();

        appBuilder.Services.AddScoped(sp =>
        {
            var config = sp.GetRequiredService<IServerConfigService>();
            var defaultUrl = "http://localhost:5000/";
            var url = config.ServerUrl ?? defaultUrl;
            // La sesión va como Bearer (token protegido con DPAPI); el handler la lee en cada petición
            var network = sp.GetRequiredService<INetworkStateService>();
            return new HttpClient(new AuthHeaderHandler(() => config.AuthToken, new HttpClientHandler(),
                sp.GetRequiredService<ServerReachability>(), () => network.IsOffline))
            {
                BaseAddress = new Uri(url),
                Timeout = TimeSpan.FromSeconds(60)
            };
        });
        appBuilder.Services.AddScoped<AuthStateService>();

        // Lo último que mandó el servidor (listas, portadas) y lo leído sin enviar: para usar la app sin conexión
        appBuilder.Services.AddSingleton(new ServerReachability(ServerProbe.Create(() => DesktopServerConfigService.CurrentServerUrl)));
        appBuilder.Services.AddSingleton(new CoverDiskCache(Path.Combine(DesktopStorage.AppDataDirectory, "covers")));
        appBuilder.Services.AddSingleton<IResponseCache>(new FileResponseCache(Path.Combine(DesktopStorage.AppDataDirectory, "responses")));
        appBuilder.Services.AddSingleton(new PendingReading(Path.Combine(DesktopStorage.AppDataDirectory, "pending-reading.json")));
        appBuilder.Services.AddScoped<CachedReads>();
        appBuilder.Services.AddScoped<PendingReadingSender>();
        appBuilder.Services.AddScoped<OfflineWarmup>();

        // Core Shared Services
        appBuilder.Services.AddScoped<IBookService, BookService>();
        appBuilder.Services.AddScoped<ISettingsService, SettingsService>();
        appBuilder.Services.AddScoped<QuimeraReader.Shared.Services.IReadingService, QuimeraReader.Shared.Services.ReadingService>();
        appBuilder.Services.AddScoped<IScanService, ScanService>();
        appBuilder.Services.AddScoped<ITranslationService, TranslationService>();
        appBuilder.Services.AddScoped<ToastService>();
        appBuilder.Services.AddScoped<UploadService>();
        appBuilder.Services.AddScoped<CollectionsService>();

        // Local SQLite Database and Offline Sync
        appBuilder.Services.AddDbContext<DesktopLocalAppDbContext>();
        appBuilder.Services.AddScoped<ILocalBookRepository, DesktopLocalBookRepository>();
        appBuilder.Services.AddSingleton<IOfflineSyncWorker, DesktopOfflineSyncWorker>();
        appBuilder.Services.AddSingleton<ILocalMediaServer>(sp => new DesktopLocalMediaServer(
            sp.GetRequiredService<ServerReachability>(), sp.GetRequiredService<CoverDiskCache>(), sp.GetRequiredService<INetworkStateService>()));
        appBuilder.Services.AddSingleton<QuimeraReader.Shared.Services.IOfflinePageStore>(sp => new QuimeraReader.Shared.Services.FileOfflinePageStore(
            DesktopStorage.AppDataDirectory, sp.GetService<ILocalMediaServer>()));

        // Actualizar la app desde la propia app (paquete de las releases de GitHub)
        PhotinoBlazorApp? running = null;
        appBuilder.Services.AddSingleton<IAppUpdateService>(new DesktopAppUpdateService(
            key => DesktopPreferences.Get(key, ""), (key, value) => DesktopPreferences.Set(key, value ?? ""),
            Path.Combine(DesktopStorage.AppDataDirectory, "updates"), () => running?.MainWindow.Invoke(() => running.MainWindow.Close())));

        // Register Root Component
        appBuilder.RootComponents.Add<Routes>("#app");

        var app = running = appBuilder.Build();
        QuimeraReader.Shared.ClientLog.Initialize(app.Services.GetRequiredService<ILoggerFactory>());
        // Ya, mientras se carga la ventana: si no hay servidor, al pintar la biblioteca ya se sabe y se usa lo guardado
        _ = app.Services.GetRequiredService<ServerReachability>().CheckAsync();
        QuimeraReader.Desktop.Data.DesktopLocalBookRepository.WarmUp();

        // Start background sync loop
        StartBackgroundSync(app.Services);

        // Customize Native Window
        app.MainWindow
            .SetTitle("QuimeraReader")
            .SetSize(1280, 800)
            .SetUseOsDefaultSize(false)
            .Center();

        // Icono de la ventana (X11 y Windows). En Wayland sale del archivo .desktop
        QuimeraReader.Desktop.Services.LinuxWindowIcon.Register(AppContext.BaseDirectory);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "favicon.png");
        if (File.Exists(iconPath))
        {
            try { app.MainWindow.SetIconFile(iconPath); }
            catch (Exception ex) { Console.WriteLine($"[Icon] {ex.Message}"); }
        }

        AppDomain.CurrentDomain.UnhandledException += (sender, error) =>
        {
            Console.WriteLine($"[FATAL ERROR] {error.ExceptionObject}");
        };

        app.Run();
    }

    private static void StartBackgroundSync(IServiceProvider services)
    {
        Task.Run(async () =>
        {
            // Initial delay before first sync
            await Task.Delay(8000);
            while (true)
            {
                try
                {
                    var syncWorker = services.GetRequiredService<IOfflineSyncWorker>();
                    await syncWorker.SyncNowAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SyncLoop] {ex.Message}");
                }
                // Sync every 5 minutes
                await Task.Delay(TimeSpan.FromMinutes(5));
            }
        });
    }
}
