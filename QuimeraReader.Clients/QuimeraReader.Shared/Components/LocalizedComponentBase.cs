using Microsoft.AspNetCore.Components;
using QuimeraReader.Shared.Interfaces;

namespace QuimeraReader.Shared.Components;

/// <summary>
/// Base de las páginas (ver Components/Pages/_Imports.razor) y de los componentes sin parámetros:
/// re-renderiza al cambiar de idioma y avisa de los cambios de conexión. Sin esto, un cambio en la cabecera solo repintaba el layout,
/// porque Blazor no vuelve a renderizar hijos cuyos parámetros no cambiaron.
/// Para liberar recursos propios, sobrescribir <see cref="Dispose(bool)"/> en lugar de implementar IDisposable.
/// </summary>
public abstract class LocalizedComponentBase : ComponentBase, IDisposable
{
    [Inject] protected ITranslationService LocalizationSource { get; set; } = default!;

    [Inject] protected INetworkStateService NetworkSource { get; set; } = default!;

    protected bool IsOffline => NetworkSource.IsOffline;

    private bool _subscribed;

    public override Task SetParametersAsync(ParameterView parameters)
    {
        // Aquí y no en OnInitialized: las páginas sobrescriben OnInitialized sin llamar a base
        if (!_subscribed)
        {
            LocalizationSource.OnLanguageChanged += HandleLanguageChanged;
            NetworkSource.OnNetworkStateChanged += HandleConnectionChanged;
            _subscribed = true;
        }
        return base.SetParametersAsync(parameters);
    }

    private void HandleLanguageChanged() => _ = InvokeAsync(StateHasChanged);

    /// <summary>
    /// Se fue o volvió la conexión: recargar aquí lo que enseña la página (sin conexión sale de lo guardado), para que
    /// el usuario no tenga que salir y volver a entrar.
    /// </summary>
    protected virtual Task OnConnectionChangedAsync() => Task.CompletedTask;

    private void HandleConnectionChanged() => _ = InvokeAsync(async () =>
    {
        try { await OnConnectionChangedAsync(); }
        catch (Exception ex) { Console.WriteLine($"[{GetType().Name}] Error al recargar tras el cambio de conexión: {ex.Message}"); }
        if (_subscribed) StateHasChanged();
    });

    void IDisposable.Dispose()
    {
        if (_subscribed)
        {
            LocalizationSource.OnLanguageChanged -= HandleLanguageChanged;
            NetworkSource.OnNetworkStateChanged -= HandleConnectionChanged;
            _subscribed = false;
        }
        Dispose(true);
    }

    protected virtual void Dispose(bool disposing) { }
}
