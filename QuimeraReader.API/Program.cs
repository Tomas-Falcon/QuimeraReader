using Polly;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Infrastructure.Providers;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.API.BackgroundServices;
using QuimeraReader.API.Middleware;
using QuimeraReader.API.Security;
using Microsoft.AspNetCore.RateLimiting;

// "admin reset-password <usuario>": modo consola (no arranca el servidor). Sus argumentos no son configuración.
var cliMode = AdminCli.IsCliInvocation(args);
var builder = WebApplication.CreateBuilder(cliMode ? Array.Empty<string>() : args);

// Configurar logging: JSON para producción (Docker), texto simple para desarrollo
if (builder.Environment.IsProduction())
{
    builder.Logging.AddJsonConsole(options =>
    {
        options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
    });
}

var dbPath = builder.Configuration["QUIMERA_DB_PATH"] ?? "quimerareader.db";
// Nota: sin Cache=Shared (en modo WAL provoca bloqueos SQLITE_LOCKED entre lectores y escritores)
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath};Default Timeout=30;"));

// Compresión Brotli/Gzip para los ~25 MB de .wasm/.js/.css de Blazor y las respuestas JSON
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
    options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(new[]
    {
        "application/wasm", "application/octet-stream", "application/javascript", "text/javascript", "image/svg+xml"
    });
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);

// Enlazar la interfaz de Aplicación con la implementación de Infraestructura
builder.Services.AddScoped<QuimeraReader.Application.Interfaces.IAppDbContext>(provider => 
    provider.GetRequiredService<AppDbContext>());

// Registrar HttpClient general
builder.Services.AddHttpClient();
// Portadas externas: solo direcciones públicas
builder.Services.AddHttpClient(RemoteImages.ClientName).ConfigurePrimaryHttpMessageHandler(RemoteImages.CreateHandler);

// Inyectar Metadata Providers
builder.Services.AddHttpClient<IMetadataProvider, GoogleBooksMetadataProvider>()
    .AddTransientHttpErrorPolicy(p => p.WaitAndRetryAsync(3, _ => TimeSpan.FromMilliseconds(600)));
builder.Services.AddHttpClient<IMetadataProvider, OpenLibraryMetadataProvider>()
    .AddTransientHttpErrorPolicy(p => p.WaitAndRetryAsync(3, _ => TimeSpan.FromMilliseconds(600)));
builder.Services.AddHttpClient<IMetadataProvider, HardcoverMetadataProvider>()
    .AddTransientHttpErrorPolicy(p => p.WaitAndRetryAsync(3, _ => TimeSpan.FromMilliseconds(600)));
builder.Services.AddScoped<IMetadataProvider, GoodreadsScraperProvider>();
builder.Services.AddScoped<IMetadataProvider, StoryGraphScraperProvider>();

// Registrar servicios de infraestructura
// Interruptores de plugins (adr/0002): ambos false por defecto
var pluginOptions = QuimeraReader.API.Plugins.PluginOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(pluginOptions);
// Plugins incluidos (cómics) y, con QUIMERA_PLUGINS, los de /config/plugins. Aportan formatos de libro, entre otros.
var pluginCatalog = QuimeraReader.API.Plugins.PluginLoader.Register(builder.Services, pluginOptions, builder.Configuration, dbPath);
builder.Services.AddSingleton<QuimeraReader.API.Plugins.PluginRepository>();
builder.Services.AddSingleton<BookFormatRegistry>();
builder.Services.AddSingleton<LibraryScanState>();
builder.Services.AddSingleton<AudioAlignmentQueue>();
builder.Services.AddScoped(sp => ActivatorUtilities.CreateInstance<EpubScannerService>(sp,
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(RemoteImages.ClientName)));
builder.Services.AddScoped<BackupService>();
builder.Services.AddScoped<CoverRepairService>();
builder.Services.AddScoped<CoverSearchService>();
// Miniaturas de portada en disco: junto a la base de datos (en Docker, /config/cache/covers, ya persistido) salvo QUIMERA_CACHE_DIR
var cacheRoot = builder.Configuration["QUIMERA_CACHE_DIR"]
    ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? AppContext.BaseDirectory, "cache");
builder.Services.AddSingleton(sp => new CoverThumbnailService(Path.Combine(cacheRoot, "covers"), sp.GetRequiredService<ILogger<CoverThumbnailService>>()));
builder.Services.AddSingleton<CoverRepairQueue>();
builder.Services.AddScoped<RatingRefreshService>();
builder.Services.AddScoped<LibraryResetService>();
builder.Services.AddScoped<QuimeraReader.Application.Interfaces.IEpubScannerService>(sp => sp.GetRequiredService<EpubScannerService>());
// Transcripción (Whisper local o API externa). Un trozo de 10 minutos puede tardar mucho en un servidor sin GPU
builder.Services.AddHttpClient(QuimeraReader.Infrastructure.Services.Transcription.TranscriptionProviderFactory.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(30));
builder.Services.AddScoped<QuimeraReader.Infrastructure.Services.Transcription.TranscriptionProviderFactory>();
builder.Services.AddSingleton<QuimeraReader.Infrastructure.Services.Transcription.AudioConverter>();
builder.Services.AddScoped<AudioAlignmentService>();
builder.Services.AddScoped<AudioMatchingService>();
builder.Services.AddScoped<QuimeraReader.Application.Interfaces.IAudioMatchingService>(sp => sp.GetRequiredService<AudioMatchingService>());
builder.Services.AddScoped<DeepLibraryScannerService>();
builder.Services.AddScoped<MediaPackagerService>();
builder.Services.AddScoped<QuimeraReader.Infrastructure.Services.HardcoverSyncService>();
builder.Services.AddScoped<QuimeraReader.Application.Interfaces.ISearchIndex, SqliteSearchIndex>();

// Registrar los Background Services
builder.Services.AddHostedService<LibraryScanBackgroundService>();
builder.Services.AddHostedService<AudioAlignmentBackgroundService>();
builder.Services.AddHostedService<CoverRepairBackgroundService>();
builder.Services.AddHostedService<MaintenanceBackgroundService>();
builder.Services.AddHostedService<SeriesBackfillBackgroundService>();
builder.Services.AddHostedService<ContentHashBackfillBackgroundService>();
builder.Services.AddSingleton<MaintenanceJobRunner>();

builder.Services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(QuimeraReader.Application.Interfaces.IAppDbContext).Assembly));

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

// /api/health comprueba de verdad la base de datos (antes siempre respondía "Healthy")
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>();

// Usuarios y sesiones (sustituye a la antigua QUIMERA_API_KEY): toda la API exige sesión salvo health, auth y estáticos.
// Incluye el rate limit de login por IP, forwarded headers de proxies de confianza y Data Protection persistida.
var configDir = Path.GetDirectoryName(Path.GetFullPath(dbPath)) ?? AppContext.BaseDirectory;
builder.Services.AddQuimeraAuth(builder.Configuration, configDir);
if (!string.IsNullOrWhiteSpace(builder.Configuration["QUIMERA_API_KEY"]))
{
    Console.WriteLine("[Startup] QUIMERA_API_KEY ya no se usa: el acceso es con usuario y contraseña. Puedes quitarla del compose.");
}

// CORS: la web se sirve desde el mismo origen y no lo necesita. Solo se permiten los orígenes de los WebView
// de MAUI/Photino (fetch del EPUB desde epub.js) y los que se añadan en QUIMERA_CORS_ORIGINS (separados por comas).
var corsOrigins = new List<string> { "https://0.0.0.0", "https://0.0.0.1", "app://0.0.0.0", "app://localhost", "http://localhost" };
corsOrigins.AddRange((builder.Configuration["QUIMERA_CORS_ORIGINS"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
builder.Services.AddCors(options =>
{
    options.AddPolicy("Clients", policy =>
    {
        if (builder.Environment.IsDevelopment())
            policy.AllowAnyOrigin();
        else
            policy.WithOrigins(corsOrigins.ToArray());

        policy.AllowAnyMethod().AllowAnyHeader();
    });
});

var app = builder.Build();

// Primero: esquema e IP reales detrás del proxy (cookies Secure, rate limit por IP)
app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseCors("Clients");

// Middleware de logging y manejo de errores
app.UseMiddleware<GlobalExceptionMiddleware>();
app.UseMiddleware<RequestLoggingMiddleware>();
app.UseRateLimiter();

// Asegurar que la BD se migra correctamente en cada arranque y habilitar WAL para concurrencia lectora/escritora
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await BackupService.MigrateWithSnapshotAsync(dbContext, app.Logger);
    try
    {
        dbContext.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
    }
    catch (Exception ex) { app.Logger.LogWarning(ex, "No se pudo ajustar SQLite (WAL): habrá más esperas al leer y escribir a la vez"); }

    // Índices que faltaban sobre Books (138k filas): estados de lectura, offline, título (escáner), etc.
    string[] indexSql =
    {
        "CREATE INDEX IF NOT EXISTS IX_Books_ReadingStatus_LastReadAt ON Books (ReadingStatus, LastReadAt);",
        "CREATE INDEX IF NOT EXISTS IX_Books_LastReadAt ON Books (LastReadAt);",
        "CREATE INDEX IF NOT EXISTS IX_Books_IsAvailableOffline ON Books (IsAvailableOffline);",
        "CREATE INDEX IF NOT EXISTS IX_Books_Title ON Books (Title);",
        "CREATE INDEX IF NOT EXISTS IX_Books_SourceFilePath ON Books (SourceFilePath);",
        "CREATE INDEX IF NOT EXISTS IX_Books_ProcessingStatus ON Books (ProcessingStatus);",
        "CREATE INDEX IF NOT EXISTS IX_Books_AverageRating ON Books (AverageRating);",
        "CREATE INDEX IF NOT EXISTS IX_BookAuthors_AuthorId ON BookAuthors (AuthorId);",
        "CREATE INDEX IF NOT EXISTS IX_BookCategories_CategoryId ON BookCategories (CategoryId);",
        "CREATE INDEX IF NOT EXISTS IX_BookAudioTracks_BookId ON BookAudioTracks (BookId);"
    };
    foreach (var sql in indexSql)
    {
        try { dbContext.Database.ExecuteSqlRaw(sql); } catch (Exception ex) { app.Logger.LogWarning(ex, "No se pudo crear un índice: {Sql}", sql); }
    }
    try { dbContext.Database.ExecuteSqlRaw("PRAGMA optimize;"); } catch (Exception ex) { app.Logger.LogDebug(ex, "PRAGMA optimize falló"); }
}

if (cliMode)
{
    Environment.ExitCode = await AdminCli.RunAsync(app.Services, args);
    return;
}

// Roles, primer administrador (código de un solo uso en el log o QUIMERA_ADMIN_USER) y reparto de los datos anteriores
await app.Services.GetRequiredService<UserBootstrapper>().InitializeAsync(app.Services, app.Configuration);

if (pluginOptions.Enabled)
    app.Logger.LogWarning("Plugins habilitados (QUIMERA_PLUGINS). Modo desarrollo: {Dev}. Un plugin corre con los permisos del servidor.", pluginOptions.DevMode);
if (QuimeraReader.API.Plugins.PluginOptions.DevIgnored(app.Configuration))
    app.Logger.LogWarning("QUIMERA_PLUGINS_DEV se ignora porque QUIMERA_PLUGINS no está activo.");
foreach (var applied in pluginCatalog.AppliedAtStartup)
    app.Logger.LogInformation("Plugins: {Change}", applied);
foreach (var plugin in pluginCatalog.Plugins)
{
    if (plugin.Loaded)
        app.Logger.LogInformation("Plugin {Id} {Version} cargado ({Source})", plugin.Id, plugin.Version, plugin.Source);
    else if (plugin.Disabled)
        app.Logger.LogInformation("Plugin {Id} desactivado desde Ajustes", plugin.Id);
    else
        app.Logger.LogWarning("Plugin {Id} no cargado: {Error}", plugin.Id, plugin.Error);
}

// Qué plugin atiende cada extensión: se recuerda para que, si se desactiva o se quita, sus libros digan qué les falta
using (var scope = app.Services.CreateScope())
{
    var formats = app.Services.GetRequiredService<BookFormatRegistry>();
    var current = new Dictionary<string, PluginFormatOwner>(StringComparer.OrdinalIgnoreCase);
    foreach (var (ext, handler) in formats.Owners)
    {
        var pluginId = pluginCatalog.PluginOf(handler.GetType()) ?? "";
        var name = pluginCatalog.Plugins.FirstOrDefault(p => p.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase))?.Name ?? pluginId;
        current[ext] = new PluginFormatOwner(pluginId, name, handler.FormatId);
    }
    try
    {
        formats.SetKnownOwners(await PluginFormatOwners.MergeAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), current));
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "No se pudo guardar qué plugin atiende cada formato");
        formats.SetKnownOwners(current);
    }
    foreach (var plugin in pluginCatalog.Plugins.Where(p => p.Loaded && p.Error != null))
        app.Logger.LogWarning("Plugin {Id} cargado con errores: {Error}", plugin.Id, plugin.Error);
}

// Índices de búsqueda (FTS5): se crean/reconstruyen en segundo plano para no retrasar el arranque
// (la primera vez indexa toda la biblioteca; después solo si están descuadrados con Books/Authors)
_ = Task.Run(async () =>
{
    try
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await SqliteSearchIndex.EnsureUpToDateAsync(db);
        app.Logger.LogInformation("Índices de búsqueda listos en {Ms} ms", sw.ElapsedMilliseconds);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "No se pudieron preparar los índices de búsqueda");
    }
});

app.UseResponseCompression();

// Configurar los Content Types para que la API pueda servir los archivos de Blazor WebAssembly sin dar Error 404
var provider = new FileExtensionContentTypeProvider();
provider.Mappings[".dat"] = "application/octet-stream";
provider.Mappings[".wasm"] = "application/wasm";
provider.Mappings[".dll"] = "application/octet-stream";

var staticFileOptions = new StaticFileOptions
{
    ContentTypeProvider = provider,
    OnPrepareResponse = ctx => StaticCachePolicy.Apply(ctx.Context, ctx.File.Name)
};
app.UseStaticFiles(staticFileOptions); // Servir wwwroot (Blazor WebAssembly)

app.UseAuthentication();
app.UseMiddleware<CsrfProtectionMiddleware>();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/api/health").AllowAnonymous();

// SPA Fallback para enrutamiento Blazor: mismas cabeceras que index.html, o el navegador
// reutiliza heurísticamente un shell viejo tras un redeploy al entrar por una ruta profunda.
// Público: la propia app muestra el login.
app.MapFallbackToFile("index.html", staticFileOptions).AllowAnonymous();
// La ruta general no cubre las direcciones con un punto ("/author/J. R. R. Tolkien"): recargar esa página daba 404
app.MapFallbackToFile("/author/{**name}", "index.html", staticFileOptions).AllowAnonymous();
app.MapFallbackToFile("/category/{**name}", "index.html", staticFileOptions).AllowAnonymous();

app.Run();

/// <summary>Punto de entrada visible para WebApplicationFactory en los tests de integración.</summary>
public partial class Program { }

// Política de caché de la app web: los archivos con huella en _framework no cambian nunca;
// todo lo demás (shell, _content/*, css/js sin huella) se revalida siempre con ETag (304 barato).
static partial class StaticCachePolicy
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\.[a-z0-9]{10,}\.(wasm|js|dat|dll|pdb|json)(\.br|\.gz)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Fingerprinted();

    public static void Apply(HttpContext context, string fileName)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        context.Response.Headers.CacheControl =
            fileName.Equals("index.html", StringComparison.OrdinalIgnoreCase) ? "no-cache, no-store, must-revalidate"
            : path.StartsWith("/_framework/", StringComparison.OrdinalIgnoreCase) && Fingerprinted().IsMatch(fileName) ? "public, max-age=31536000, immutable"
            : "no-cache";
    }
}
