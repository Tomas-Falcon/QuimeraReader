using Radzen;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using QuimeraReader.Web;
using QuimeraReader.Shared.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Apuntar SIEMPRE a la API (puerto 5166) en vez de al servidor de desarrollo de Blazor
var apiBaseUrl = builder.HostEnvironment.IsDevelopment() ? "http://localhost:5166/" : builder.HostEnvironment.BaseAddress;
// El handler no añade token (la sesión va en la cookie HttpOnly) pero avisa de los 401 para volver al login
builder.Services.AddScoped(sp =>
{
    var network = sp.GetRequiredService<QuimeraReader.Shared.Interfaces.INetworkStateService>();
    return new HttpClient(new AuthHeaderHandler(() => null, new HttpClientHandler(), sp.GetRequiredService<ServerReachability>(), () => network.IsOffline))
    { BaseAddress = new Uri(apiBaseUrl), Timeout = TimeSpan.FromSeconds(25) };
});
builder.Services.AddScoped<AuthStateService>();
builder.Services.AddScoped(sp => new ServerReachability(ServerProbe.Create(() => apiBaseUrl)));
// Lo último que mandó el servidor, para abrir sin conexión
builder.Services.AddScoped<IResponseCache, QuimeraReader.Web.Services.WebResponseCache>();
// Lo hecho sin conexión sobrevive a cerrar la pestaña
builder.Services.AddScoped(sp =>
{
    const string key = "quimera_pending_changes";
    var js = (Microsoft.JSInterop.IJSInProcessRuntime)sp.GetRequiredService<Microsoft.JSInterop.IJSRuntime>();
    return new PendingReading(() => js.Invoke<string?>("localStorage.getItem", key), json => js.Invoke<object?>("localStorage.setItem", key, json));
});
builder.Services.AddScoped<CachedReads>();
builder.Services.AddScoped<PendingReadingSender>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.IBookService, QuimeraReader.Shared.Services.BookService>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.IScanService, QuimeraReader.Shared.Services.ScanService>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.ISettingsService, QuimeraReader.Shared.Services.SettingsService>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.IReadingService, QuimeraReader.Shared.Services.ReadingService>();
builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.ITranslationService, QuimeraReader.Shared.Services.TranslationService>();
builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.UploadService>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.CollectionsService>();
builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.INetworkStateService, QuimeraReader.Web.Services.WebNetworkStateService>();
builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.ILocalBookRepository, QuimeraReader.Web.Services.WebLocalBookRepository>();
builder.Services.AddScoped<QuimeraReader.Shared.Services.IOfflinePageStore, QuimeraReader.Web.Services.WebOfflinePageStore>();
builder.Services.AddScoped<QuimeraReader.Shared.Interfaces.IOfflineSyncWorker, QuimeraReader.Web.Services.WebOfflineSyncWorker>();
builder.Services.AddScoped<IServerConfigService, QuimeraReader.Web.Services.WebServerConfigService>();
builder.Services.AddRadzenComponents();

var host = builder.Build();
QuimeraReader.Shared.ClientLog.Initialize(host.Services.GetRequiredService<ILoggerFactory>());

await host.RunAsync();
