using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.Plugins;

namespace QuimeraReader.API.Plugins;

/// <summary>
/// Registra los servicios de un plugin sin que un fallo suyo afecte al servidor: si ConfigureServices lanza no queda nada
/// a medias, y si uno de sus formatos, proveedores o servicios en segundo plano falla al crearse o arrancar, se apunta el
/// error y el resto sigue.
/// </summary>
internal static class PluginServices
{
    public static void Configure(IServiceCollection services, IQuimeraPlugin plugin, Action<string, string>? onError)
    {
        // Sobre una copia de los del servidor, para que los TryAdd del plugin vean lo que ya hay
        IServiceCollection own = new ServiceCollection();
        foreach (var descriptor in services) own.Add(descriptor);
        var before = new HashSet<ServiceDescriptor>(services, ReferenceEqualityComparer.Instance);

        plugin.ConfigureServices(own);

        foreach (var descriptor in own.Where(d => !before.Contains(d)).ToList())
            services.Add(Guard(descriptor, message => onError?.Invoke(plugin.Id, message)));
    }

    private static ServiceDescriptor Guard(ServiceDescriptor d, Action<string> onError)
    {
        if (d.IsKeyedService) return d;
        if (d.ServiceType == typeof(IBookFormatHandler))
            return Wrap(d, onError, (IBookFormatHandler h) => Check(h), () => new BrokenFormat());
        if (d.ServiceType == typeof(IBookMetadataProvider))
            return Wrap(d, onError, (IBookMetadataProvider p) => Check(p), () => new BrokenProvider());
        if (d.ServiceType == typeof(IHostedService))
            return Wrap(d, onError, (IHostedService s) => new GuardedHostedService(s, onError), () => new GuardedHostedService(null, onError));
        return d;
    }

    private static ServiceDescriptor Wrap<T>(ServiceDescriptor d, Action<string> onError, Func<T, T> check, Func<T> broken) where T : class =>
        new(typeof(T), sp =>
        {
            try
            {
                return check((T)(d.ImplementationInstance ?? d.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, d.ImplementationType!)));
            }
            catch (Exception ex)
            {
                onError($"{d.ImplementationType?.Name ?? d.ImplementationInstance?.GetType().Name ?? typeof(T).Name}: {ex.Message}");
                return broken();
            }
        }, d.Lifetime);

    private static IBookFormatHandler Check(IBookFormatHandler handler)
    {
        if (string.IsNullOrWhiteSpace(handler.FormatId)) throw new InvalidOperationException("el formato no tiene FormatId");
        if (handler.Extensions is not { Count: > 0 } extensions || extensions.Any(e => string.IsNullOrWhiteSpace(e?.TrimStart('.'))))
            throw new InvalidOperationException($"el formato \"{handler.FormatId}\" no dice qué extensiones abre");
        if (extensions.Any(e => e.TrimStart('.').Equals("epub", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("los .epub los abre el servidor: un plugin no puede reclamarlos");
        return handler;
    }

    private static IBookMetadataProvider Check(IBookMetadataProvider provider)
    {
        if (string.IsNullOrWhiteSpace(provider.Id) || string.IsNullOrWhiteSpace(provider.Name)) throw new InvalidOperationException("el proveedor no tiene Id o Name");
        if (provider.FormatIds == null || provider.Settings == null) throw new InvalidOperationException($"el proveedor \"{provider.Id}\" devuelve null en FormatIds o Settings");
        return provider;
    }

    // Ocupan el lugar del que falló: no atienden ninguna extensión ni ningún formato
    private sealed class BrokenFormat : IBookFormatHandler
    {
        public string FormatId => "broken";
        public IReadOnlyCollection<string> Extensions => [];
        public ReaderKind ReaderKind => ReaderKind.Pages;
        public Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IPageSource OpenPages(string path) => throw new NotSupportedException();
    }

    private sealed class BrokenProvider : IBookMetadataProvider
    {
        public string Id => "broken";
        public string Name => "broken";
        public IReadOnlyCollection<string> FormatIds => [];
        public Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MetadataResult>>([]);
    }

    /// <summary>Un servicio en segundo plano de un plugin: su excepción no detiene el servidor.</summary>
    private sealed class GuardedHostedService(IHostedService? inner, Action<string> onError) : IHostedService, IAsyncDisposable, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => RunAsync(s => s.StartAsync(cancellationToken));
        public Task StopAsync(CancellationToken cancellationToken) => RunAsync(s => s.StopAsync(cancellationToken));

        private async Task RunAsync(Func<IHostedService, Task> action)
        {
            if (inner == null) return;
            try
            {
                await action(inner);
                if (inner is BackgroundService { ExecuteTask: { } running })
                    _ = running.ContinueWith(t => onError($"{inner.GetType().Name}: {t.Exception!.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex)
            {
                onError($"{inner.GetType().Name}: {ex.Message}");
            }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (inner is IAsyncDisposable a) await a.DisposeAsync();
                else (inner as IDisposable)?.Dispose();
            }
            catch (Exception ex) { onError($"{inner!.GetType().Name}: {ex.Message}"); }
        }
    }
}
