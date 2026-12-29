using QuimeraReader.API.Security;
using QuimeraReader.API.Plugins;
using Microsoft.AspNetCore.Authorization;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Infrastructure.Services.Transcription;
using QuimeraReader.Domain.Entities;
using System.Threading.Tasks;

namespace QuimeraReader.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SettingsController : ControllerBase
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<SettingsController> _logger;
    private readonly PluginOptions _plugins;

    public SettingsController(AppDbContext dbContext, ILogger<SettingsController> logger, PluginOptions plugins)
    {
        _dbContext = dbContext;
        _logger = logger;
        _plugins = plugins;
    }

    // Los secretos nunca salen del servidor: se devuelve una máscara y, si el cliente la reenvía al guardar, se conserva el valor actual
    public const string SecretMask = "••••••••";
    private static readonly HashSet<string> SecretKeys = new() { "HardcoverApiKey", "GoogleBooksApiKey", "OpenAIApiKey" };

    [Authorize(Policy = Policies.Admin)]
    [HttpGet]
    public async Task<IActionResult> GetSettings()
    {
        var settings = await _dbContext.SystemSettings.ToDictionaryAsync(s => s.Key, s => s.Value);
        foreach (var key in SecretKeys)
        {
            if (settings.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)) settings[key] = SecretMask;
        }
        // Los ajustes de los plugins tienen su propio endpoint (y sus claves no salen nunca)
        foreach (var key in settings.Keys.Where(k => k.StartsWith(PluginSettingPrefix, StringComparison.Ordinal)
                     || k.StartsWith(AlignmentErrorStore.KeyPrefix, StringComparison.Ordinal)).ToList())
            settings.Remove(key);
        return Ok(settings);
    }

    private const string PluginSettingPrefix = "plugin:";

    [Authorize(Policy = Policies.Admin)]
    [HttpPost]
    public async Task<IActionResult> SaveSetting([FromBody] SystemSetting setting)
    {
        if (SecretKeys.Contains(setting.Key) && setting.Value == SecretMask) return Ok();

        if (setting.Key.StartsWith(PluginSettingPrefix, StringComparison.Ordinal))
            return BadRequest(new { Error = "Usa PUT api/settings/plugins/settings." });

        if (setting.Key.StartsWith(AlignmentErrorStore.KeyPrefix, StringComparison.Ordinal))
            return BadRequest(new { Error = "Los errores de alineación no se editan." });

        // Solo se cambia desde su propio endpoint, que comprueba QUIMERA_PLUGINS_DEV
        if (setting.Key == PluginOptions.AllowUnsignedSettingKey || setting.Key == PluginStore.DisabledSettingKey || setting.Key == PluginFormatOwners.SettingKey)
            return BadRequest(new { Error = "Usa PUT api/settings/plugins/allow-unsigned." });

        if ((setting.Key == "LibraryRootPath" || setting.Key == "IncomingScanFolder")
            && QuimeraReader.Application.Common.LibraryPathUtils.IsEphemeralContainerPath(setting.Value))
        {
            return BadRequest(new { Error = $"\"{setting.Value}\" está dentro del contenedor y se borraría al actualizarlo. Usa una carpeta montada como volumen (/library o /media)." });
        }

        if (setting.Key == "LibraryRootPath" && !string.IsNullOrWhiteSpace(setting.Value))
        {
            if (!Directory.Exists(setting.Value))
            {
                try 
                {
                    Directory.CreateDirectory(setting.Value);
                }
                catch (System.Exception ex)
                {
                    _logger.LogWarning(ex, "No se pudo crear la carpeta de biblioteca: {Path}", setting.Value);
                    return BadRequest(new { Error = QuimeraReader.Application.Common.FolderAccess.Explain(setting.Value) });
                }
            }
        }

        var existingSetting = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == setting.Key);
        
        if (existingSetting != null)
        {
            existingSetting.Value = setting.Value;
        }
        else
        {
            _dbContext.SystemSettings.Add(setting);
        }

        await _dbContext.SaveChangesAsync();
        return Ok();
    }
    /// <summary>Estado de los interruptores de plugins (QUIMERA_PLUGINS / QUIMERA_PLUGINS_DEV).</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("plugins")]
    public async Task<ActionResult<PluginStatusDto>> GetPluginStatus([FromServices] PluginCatalog catalog, [FromServices] BookFormatRegistry formats)
    {
        return Ok(await BuildStatusAsync(catalog, formats));
    }

    /// <summary>Un ajuste que pide un proveedor de un plugin (p. ej. una clave de API). Los secretos no se devuelven.</summary>
    public sealed record PluginSettingDto(string ProviderId, string ProviderName, string Key, string LabelEn, string? LabelEs,
        string? DescriptionEn, string? DescriptionEs, bool Secret, bool HasValue, string? Value, string? PluginId = null);

    public sealed record SavePluginSettingRequest(string ProviderId, string Key, string? Value);

    /// <summary>Guarda un ajuste declarado por un proveedor de plugin. Solo los declarados: no es una puerta a SystemSettings.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("plugins/settings")]
    public async Task<ActionResult<IReadOnlyList<PluginSettingDto>>> SavePluginSetting([FromBody] SavePluginSettingRequest request,
        [FromServices] BookFormatRegistry formats, [FromServices] PluginCatalog catalog)
    {
        var provider = formats.MetadataProviders.FirstOrDefault(p => p.Id == request.ProviderId);
        var declared = provider?.Settings.FirstOrDefault(s => s.Key == request.Key);
        if (provider == null || declared == null) return NotFound();
        if (declared.Secret && request.Value == SecretMask) return Ok(await PluginSettingsAsync(formats, catalog));

        var key = QuimeraReader.Infrastructure.Providers.PluginMetadataProvider.SettingKey(provider.Id, declared.Key);
        var value = request.Value?.Trim() ?? "";
        var existing = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == key);
        if (value.Length == 0)
        {
            if (existing != null) _dbContext.SystemSettings.Remove(existing);
        }
        else if (existing != null) existing.Value = value;
        else _dbContext.SystemSettings.Add(new SystemSetting { Key = key, Value = value });
        await _dbContext.SaveChangesAsync();
        _logger.LogInformation("Ajuste {Key} del plugin {Provider} {State}", declared.Key, provider.Name, value.Length == 0 ? "borrado" : "guardado");
        return Ok(await PluginSettingsAsync(formats, catalog));
    }

    private async Task<IReadOnlyList<PluginSettingDto>> PluginSettingsAsync(BookFormatRegistry formats, PluginCatalog catalog)
    {
        var stored = await _dbContext.SystemSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith(PluginSettingPrefix))
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        return formats.MetadataProviders
            .SelectMany(p => p.Settings.Select(s =>
            {
                stored.TryGetValue(QuimeraReader.Infrastructure.Providers.PluginMetadataProvider.SettingKey(p.Id, s.Key), out var value);
                var has = !string.IsNullOrEmpty(value);
                return new PluginSettingDto(p.Id, p.Name, s.Key, s.Label.En, s.Label.Es, s.Description?.En, s.Description?.Es,
                    s.Secret, has, s.Secret ? (has ? SecretMask : null) : value, catalog.PluginOf(p.GetType()));
            }))
            .ToList();
    }

    /// <summary>Interruptor «Permitir plugins sin firmar»: solo existe con QUIMERA_PLUGINS y QUIMERA_PLUGINS_DEV activos.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("plugins/allow-unsigned")]
    public async Task<ActionResult<PluginStatusDto>> SetAllowUnsigned([FromBody] bool allow, [FromServices] PluginCatalog catalog, [FromServices] BookFormatRegistry formats)
    {
        if (!_plugins.DevMode)
            return Conflict(new { Error = "Hace falta QUIMERA_PLUGINS=true y QUIMERA_PLUGINS_DEV=true para permitir plugins sin firmar." });

        var existing = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == PluginOptions.AllowUnsignedSettingKey);
        if (existing != null) existing.Value = allow.ToString();
        else _dbContext.SystemSettings.Add(new SystemSetting { Key = PluginOptions.AllowUnsignedSettingKey, Value = allow.ToString() });
        await _dbContext.SaveChangesAsync();

        _logger.LogWarning("Plugins sin firmar {State} por {User}", allow ? "permitidos" : "bloqueados", User.Identity?.Name);
        return Ok(await BuildStatusAsync(catalog, formats));
    }

    /// <summary>
    /// Plugins: los incluidos siempre aparecen; los externos, cargados o con el motivo por el que no. <paramref name="Disabled"/>
    /// es lo guardado (puede no coincidir con este arranque), <paramref name="Pending"/> lo que se instala o quita al
    /// reiniciar y <paramref name="Formats"/> qué plugin abre cada extensión.
    /// </summary>
    public sealed record PluginStatusDto(bool Enabled, bool DevMode, bool AllowUnsigned, IReadOnlyList<PluginInfo>? Plugins = null,
        IReadOnlyList<PluginSettingDto>? Settings = null, IReadOnlyList<string>? Disabled = null,
        IReadOnlyList<PluginStore.PendingPlugin>? Pending = null, IReadOnlyList<PluginFormatDto>? Formats = null,
        bool RestartRequired = false, bool CanInstall = false);

    /// <summary>
    /// Una extensión y el plugin que la abre. <paramref name="Active"/>: false si ese plugin ya no está cargado (sus libros
    /// no se abren hasta reactivarlo). <paramref name="Contenders"/>: otros plugins cargados que también la piden y no la reciben.
    /// </summary>
    public sealed record PluginFormatDto(string Extension, string FormatId, string PluginId, string PluginName, bool Active,
        IReadOnlyList<string> Contenders);

    private async Task<PluginStatusDto> BuildStatusAsync(PluginCatalog catalog, BookFormatRegistry formats)
    {
        var disabledJson = await _dbContext.SystemSettings.AsNoTracking().Where(s => s.Key == PluginStore.DisabledSettingKey).Select(s => s.Value).FirstOrDefaultAsync();
        var disabled = PluginStore.ParseDisabled(disabledJson);
        var pending = PluginStore.ListPending(catalog.Directory);
        var conflicts = formats.Conflicts;
        string NameOf(Type t) => catalog.PluginOf(t) is { } id ? catalog.Plugins.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Name ?? id : "?";

        var formatList = new List<PluginFormatDto>();
        foreach (var (ext, handler) in formats.Owners.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            var contenders = conflicts.TryGetValue(ext, out var all)
                ? all.Where(h => h != handler).Select(h => NameOf(h.GetType())).ToList() : new List<string>();
            formatList.Add(new PluginFormatDto(ext, handler.FormatId, catalog.PluginOf(handler.GetType()) ?? "", NameOf(handler.GetType()), true, contenders));
        }
        // Las de plugins que estuvieron activos y ya no: sus libros siguen ahí
        foreach (var (ext, owner) in formats.KnownOwners.Where(o => !formats.Owners.ContainsKey(o.Key)).OrderBy(o => o.Key, StringComparer.Ordinal))
            formatList.Add(new PluginFormatDto(ext, owner.FormatId, owner.PluginId, owner.PluginName, false, []));

        var restart = pending.Count > 0 || !disabled.SetEquals(catalog.DisabledAtStartup);
        return new PluginStatusDto(_plugins.Enabled, _plugins.DevMode, await AllowUnsignedAsync(), catalog.Plugins, await PluginSettingsAsync(formats, catalog),
            disabled.Order(StringComparer.OrdinalIgnoreCase).ToList(), pending, formatList, restart, _plugins.Enabled);
    }

    /// <summary>
    /// Activa o desactiva un plugin (también el incluido de cómics). Se aplica al reiniciar. Sus ajustes (claves de API) se
    /// conservan, y sus libros siguen en la biblioteca: las apps dicen qué plugin les falta en vez de abrirlos.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPut("plugins/{id}/enabled")]
    public async Task<ActionResult<PluginStatusDto>> SetPluginEnabled(string id, [FromBody] bool enabled, [FromServices] PluginCatalog catalog, [FromServices] BookFormatRegistry formats)
    {
        var known = catalog.Plugins.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        var setting = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == PluginStore.DisabledSettingKey);
        var disabled = PluginStore.ParseDisabled(setting?.Value);
        // Reactivar uno que ya no está en el catálogo (se quitó su carpeta) sí se permite: limpia la lista
        if (!known && enabled == false) return NotFound();
        if (enabled) disabled.Remove(id); else disabled.Add(id);

        var json = PluginStore.SerializeDisabled(disabled);
        if (setting == null) _dbContext.SystemSettings.Add(new SystemSetting { Key = PluginStore.DisabledSettingKey, Value = json });
        else setting.Value = json;
        await _dbContext.SaveChangesAsync();
        _logger.LogWarning("Plugin {Id} {State} por {User} (se aplica al reiniciar)", id, enabled ? "activado" : "desactivado", User.Identity?.Name);
        return Ok(await BuildStatusAsync(catalog, formats));
    }

    /// <summary>
    /// Instala o actualiza un plugin externo desde un .zip (plugin.json y sus .dll). Se valida y se deja preparado; se
    /// carga al reiniciar, con las mismas condiciones que cualquier plugin externo (hoy: sin firmar, modo desarrollo).
    /// Con el id de un incluido y una versión mayor, lo sustituye: así se actualiza el oficial sin publicar el servidor.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("plugins/install")]
    [RequestSizeLimit(PluginStore.MaxPackageBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = PluginStore.MaxPackageBytes + 1024 * 1024)]
    public async Task<ActionResult<PluginStatusDto>> InstallPlugin(IFormFile? file, [FromServices] PluginCatalog catalog, [FromServices] BookFormatRegistry formats)
    {
        if (!_plugins.Enabled)
            return Conflict(new { Error = "Hace falta QUIMERA_PLUGINS=true en el servidor para instalar plugins." });
        if (file == null || file.Length == 0) return BadRequest(new { Error = "Falta el archivo .zip del plugin." });
        if (file.Length > PluginStore.MaxPackageBytes) return BadRequest(new { Error = "El paquete es demasiado grande." });
        if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return BadRequest(new { Error = "El plugin tiene que ser un .zip." });

        PluginStore.StageResult result;
        await using (var stream = new MemoryStream())
        {
            await file.CopyToAsync(stream);
            stream.Position = 0;
            result = PluginStore.Stage(stream, catalog.Directory);
        }
        if (result.Error != null) return BadRequest(new { Error = result.Error });

        var manifest = result.Manifest!;
        var current = catalog.Plugins.FirstOrDefault(p => p.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase) && p.Loaded);
        _logger.LogWarning("Plugin {Id} {Version} preparado para instalar por {User} (actual: {Current})", manifest.Id, manifest.Version,
            User.Identity?.Name, current?.Version ?? "ninguno");
        return Ok(await BuildStatusAsync(catalog, formats));
    }

    /// <summary>
    /// Un plugin del catálogo. <paramref name="InstalledVersion"/>: la de este servidor, si está. <paramref name="Problem"/>:
    /// por qué no se puede instalar aquí (contrato, sin sha256…).
    /// </summary>
    public sealed record PluginCatalogItemDto(string Id, string Name, string Version, string? Author, string? Description, string? Homepage,
        bool Official, string? InstalledVersion, bool UpdateAvailable, string? Problem);

    public sealed record PluginCatalogDto(bool Available, IReadOnlyList<PluginCatalogItemDto> Plugins);

    /// <summary>Plugins que se pueden descargar. Sin QUIMERA_PLUGINS no se consulta nada fuera del servidor.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("plugins/catalog")]
    public async Task<ActionResult<PluginCatalogDto>> GetPluginCatalog([FromServices] PluginCatalog catalog, [FromServices] PluginRepository repository)
    {
        var entries = _plugins.Enabled ? await repository.ListAsync(HttpContext.RequestAborted) : null;
        if (entries == null) return Ok(new PluginCatalogDto(false, []));
        return Ok(new PluginCatalogDto(true, entries.Select(e =>
        {
            var all = catalog.Plugins.Where(p => p.Id.Equals(e.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var installed = (all.FirstOrDefault(p => p.Loaded) ?? all.FirstOrDefault())?.Version;
            return new PluginCatalogItemDto(e.Id, e.Name, e.Version, e.Author, e.Description, e.Homepage, e.Official, installed,
                installed != null && PluginLoader.IsNewer(e.Version, installed), PluginRepository.Problem(e));
        }).ToList()));
    }

    /// <summary>Descarga e instala (o actualiza) un plugin del catálogo; se aplica al reiniciar.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("plugins/catalog/{id}/install")]
    public async Task<ActionResult<PluginStatusDto>> InstallFromCatalog(string id, [FromServices] PluginCatalog catalog,
        [FromServices] BookFormatRegistry formats, [FromServices] PluginRepository repository)
    {
        if (!_plugins.Enabled)
            return Conflict(new { Error = "Hace falta QUIMERA_PLUGINS=true en el servidor para instalar plugins." });
        var entry = (await repository.ListAsync(HttpContext.RequestAborted))?.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return NotFound(new { Error = "Ese plugin no está en el catálogo o el catálogo no responde." });
        var result = await repository.StageAsync(entry, catalog.Directory, HttpContext.RequestAborted);
        if (result.Error != null) return BadRequest(new { Error = result.Error });
        _logger.LogWarning("Plugin {Id} {Version} descargado del catálogo por {User}", entry.Id, entry.Version, User.Identity?.Name);
        return Ok(await BuildStatusAsync(catalog, formats));
    }

    /// <summary>Desinstala un plugin externo al reiniciar. Los incluidos no se desinstalan: se desactivan.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpDelete("plugins/{id}")]
    public async Task<ActionResult<PluginStatusDto>> UninstallPlugin(string id, [FromServices] PluginCatalog catalog, [FromServices] BookFormatRegistry formats)
    {
        if (!PluginStore.MarkForRemoval(catalog.Directory, id))
        {
            if (PluginLoader.BundledPlugins().Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                return Conflict(new { Error = "Los plugins incluidos no se desinstalan: desactívalo." });
            return NotFound();
        }
        _logger.LogWarning("Plugin {Id} marcado para desinstalar por {User}", id, User.Identity?.Name);
        return Ok(await BuildStatusAsync(catalog, formats));
    }

    /// <summary>Deshace una instalación o desinstalación pendiente.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("plugins/{id}/cancel")]
    public async Task<ActionResult<PluginStatusDto>> CancelPendingPlugin(string id, [FromServices] PluginCatalog catalog, [FromServices] BookFormatRegistry formats)
    {
        if (!PluginStore.CancelPending(catalog.Directory, id)) return NotFound();
        return Ok(await BuildStatusAsync(catalog, formats));
    }
    // Fuera del modo desarrollo el valor guardado no cuenta: desactivar la variable cierra la puerta aunque el ajuste siga en true
    private async Task<bool> AllowUnsignedAsync()
    {
        if (!_plugins.DevMode) return false;
        var value = await _dbContext.SystemSettings.Where(s => s.Key == PluginOptions.AllowUnsignedSettingKey).Select(s => s.Value).FirstOrDefaultAsync();
        return bool.TryParse(value, out var allow) && allow;
    }


    [Authorize(Policy = Policies.Admin)]
    [HttpPost("whisper/download")]
    public async Task<IActionResult> DownloadWhisperModel([FromServices] QuimeraReader.Infrastructure.Services.AudioAlignmentQueue queue)
    {
        string modelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";

        var settingsDict = await _dbContext.SystemSettings.ToDictionaryAsync(s => s.Key, s => s.Value);
        settingsDict.TryGetValue("LibraryRootPath", out var libraryRoot);
        if (string.IsNullOrWhiteSpace(libraryRoot)) libraryRoot = QuimeraReader.Application.Common.LibraryPathUtils.DefaultLibraryRoot;
        
        System.IO.Directory.CreateDirectory(libraryRoot);
        string targetPath = Path.Combine(libraryRoot, "ggml-base.bin");

        // Un modelo de menos de 1 MB es un resto de una descarga fallida de versiones anteriores
        if (System.IO.File.Exists(targetPath) && new FileInfo(targetPath).Length < 1024 * 1024)
        {
            System.IO.File.Delete(targetPath);
        }

        bool wasAlreadyDownloaded = System.IO.File.Exists(targetPath);

        if (!wasAlreadyDownloaded)
        {
            // Descarga atómica: se escribe en un .part y solo se renombra si se completó entera
            string partPath = targetPath + ".part";
            try
            {
                // El modelo pesa ~150 MB: el timeout por defecto de 100 s no basta en conexiones lentas
                using var httpClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                using var response = await httpClient.GetAsync(modelUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);
                response.EnsureSuccessStatusCode();
                long? expectedLength = response.Content.Headers.ContentLength;

                await using (var stream = await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted))
                await using (var fileStream = new System.IO.FileStream(partPath, System.IO.FileMode.Create))
                {
                    await stream.CopyToAsync(fileStream, HttpContext.RequestAborted);
                }

                if (expectedLength.HasValue && new FileInfo(partPath).Length != expectedLength.Value)
                {
                    throw new IOException("La descarga del modelo quedó incompleta.");
                }

                System.IO.File.Move(partPath, targetPath, true);
            }
            catch (System.Exception ex)
            {
                try { if (System.IO.File.Exists(partPath)) System.IO.File.Delete(partPath); } catch (Exception cleanupEx) { _logger.LogWarning(cleanupEx, "No se pudo borrar la descarga parcial {Path}", partPath); }
                _logger.LogError(ex, "Error al descargar el modelo Whisper");
                return StatusCode(500, new { Message = "Error al descargar el modelo: " + ex.Message });
            }
        }

        var modelPathSetting = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == "WhisperModelPath");
        if (modelPathSetting == null)
        {
            _dbContext.SystemSettings.Add(new QuimeraReader.Domain.Entities.SystemSetting { Key = "WhisperModelPath", Value = targetPath });
        }
        else
        {
            modelPathSetting.Value = targetPath;
        }

        // Auto-requeue any ERROR books
        var failedBooks = _dbContext.Books.Where(b => b.ProcessingStatus == "ERROR").ToList();
        foreach (var book in failedBooks)
        {
            book.ProcessingStatus = "PENDING_SYNC";
            await queue.EnqueueAsync(book.Id);
        }
        await _dbContext.SaveChangesAsync();

        return Ok(new { Message = "Modelo descargado con éxito y trabajos reanudados." });
    }

    /// <summary>Estado de alineación de un libro. <paramref name="Code"/> (ver TranscriptionErrors) y <paramref name="Message"/>: por qué falló.</summary>
    public sealed record AlignmentStatusDto(int BookId, string Title, string Status, string? Code, string? Message);

    /// <summary>Libros cuya alineación está en cola, en marcha o falló.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpGet("whisper/books")]
    public async Task<ActionResult<IReadOnlyList<AlignmentStatusDto>>> GetAlignmentStatus([FromQuery] int? bookId)
    {
        var books = await _dbContext.Books.AsNoTracking()
            .Where(b => b.ProcessingStatus == "ERROR" || b.ProcessingStatus == "PROCESSING" || b.ProcessingStatus == "PENDING_SYNC")
            .Where(b => bookId == null || b.Id == bookId)
            .OrderBy(b => b.Title)
            .Select(b => new { b.Id, b.Title, b.ProcessingStatus })
            .ToListAsync();
        var errors = await _dbContext.SystemSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith(AlignmentErrorStore.KeyPrefix))
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        return Ok(books.Select(b =>
        {
            var error = b.ProcessingStatus == "ERROR" ? AlignmentErrorStore.Parse(errors.GetValueOrDefault(AlignmentErrorStore.KeyOf(b.Id))) : null;
            return new AlignmentStatusDto(b.Id, b.Title, b.ProcessingStatus!, error?.Code, error?.Message);
        }).ToList());
    }

    /// <summary>Vuelve a encolar los libros cuya alineación falló: uno o, sin bookId, todos.</summary>
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("whisper/retry")]
    public async Task<IActionResult> RetryAlignment([FromQuery] int? bookId, [FromServices] AudioAlignmentQueue queue)
    {
        var failed = await _dbContext.Books.Where(b => b.ProcessingStatus == "ERROR" && (bookId == null || b.Id == bookId)).ToListAsync();
        foreach (var book in failed) book.ProcessingStatus = "PENDING_SYNC";
        await _dbContext.SaveChangesAsync();
        foreach (var book in failed) await queue.EnqueueAsync(book.Id);
        return Ok(new { Queued = failed.Count });
    }

    [Authorize(Policy = Policies.Admin)]
    [HttpGet("whisper/status")]
    public async Task<IActionResult> GetWhisperStatus()
    {
        var settings = await _dbContext.SystemSettings.FirstOrDefaultAsync(s => s.Key == "WhisperModelPath");
        bool isDownloaded = false;
        
        if (settings != null && !string.IsNullOrEmpty(settings.Value))
        {
            isDownloaded = System.IO.File.Exists(settings.Value);
        }
        else
        {
            isDownloaded = System.IO.File.Exists("ggml-base.bin");
        }
        
        return Ok(new { IsDownloaded = isDownloaded });
    }
    [Authorize(Policy = Policies.Admin)]
[HttpPost("restart")]
    public IActionResult RestartServer([FromServices] Microsoft.Extensions.Hosting.IHostApplicationLifetime appLifetime)
    {
        _logger.LogWarning("Se recibió comando de REINICIO desde los ajustes. Deteniendo la aplicación...");
        
        // Ejecutamos en un hilo separado para permitir que la respuesta HTTP termine y llegue al cliente
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000);
            appLifetime.StopApplication();
        });

        return Ok(new { Message = "Reiniciando servidor..." });
    }
    [Authorize(Policy = Policies.Admin)]
    [HttpPost("update-container")]
    public IActionResult UpdateContainer([FromServices] Microsoft.Extensions.Hosting.IHostApplicationLifetime appLifetime, [FromServices] IConfiguration configuration)
    {
        _logger.LogWarning("Se recibió comando de ACTUALIZACIÓN de contenedor desde los ajustes.");

        // Token de la API HTTP de Watchtower (--http-api-token). "quimera" se mantiene solo por compatibilidad con el compose antiguo.
        var watchtowerToken = configuration["WATCHTOWER_TOKEN"];
        if (string.IsNullOrWhiteSpace(watchtowerToken))
        {
            _logger.LogWarning("WATCHTOWER_TOKEN no está definida; se usa el token por defecto. Defínela en docker-compose.yml.");
            watchtowerToken = "quimera";
        }
        var watchtowerUrl = configuration["WATCHTOWER_URL"] ?? "http://watchtower:8080";

        // Ejecutamos en un hilo separado para que la respuesta HTTP llegue al cliente antes del reinicio
        _ = Task.Run(async () =>
        {
            bool watchtowerTriggered = false;
            try
            {
                using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", watchtowerToken);
                var response = await httpClient.PostAsync($"{watchtowerUrl.TrimEnd('/')}/v1/update", null);
                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Actualización solicitada con éxito a Watchtower HTTP API.");
                    watchtowerTriggered = true;
                }
                else
                {
                    _logger.LogWarning("Watchtower respondió {Status} a la petición de actualización.", response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation("No se detectó servicio Watchtower HTTP API ({Message}).", ex.Message);
            }

            if (!watchtowerTriggered)
            {
                await Task.Delay(1000);
                appLifetime.StopApplication(); // Detiene el contenedor; restart: unless-stopped lo vuelve a levantar
            }
        });

        return Ok(new { Message = "Iniciando proceso de actualización y reinicio..." });
    }
}
