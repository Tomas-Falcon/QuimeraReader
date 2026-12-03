using Microsoft.AspNetCore.Components;
using QuimeraReader.Shared.Interfaces;

namespace QuimeraReader.Shared.Components;

/// <summary>
/// Base de las páginas (ver Components/Pages/_Imports.razor) y de los componentes sin parámetros:
/// re-renderiza al cambiar de idioma. Sin esto, un cambio en la cabecera solo repintaba el layout,
/// porque Blazor no vuelve a renderizar hijos cuyos parámetros no cambiaron.
/// Para liberar recursos propios, sobrescribir <see cref="Dispose(bool)"/> en lugar de implementar IDisposable.
/// </summary>
public abstract class LocalizedComponentBase : ComponentBase, IDisposable
{
    [Inject] protected ITranslationService LocalizationSource { get; set; } = default!;

    private bool _subscribed;

    public override Task SetParametersAsync(ParameterView parameters)
    {
        // Aquí y no en OnInitialized: las páginas sobrescriben OnInitialized sin llamar a base
        if (!_subscribed)
        {
            LocalizationSource.OnLanguageChanged += HandleLanguageChanged;
            _subscribed = true;
        }
        return base.SetParametersAsync(parameters);
    }

    private void HandleLanguageChanged() => _ = InvokeAsync(StateHasChanged);

    void IDisposable.Dispose()
    {
        if (_subscribed)
        {
            LocalizationSource.OnLanguageChanged -= HandleLanguageChanged;
            _subscribed = false;
        }
        Dispose(true);
    }

    protected virtual void Dispose(bool disposing) { }
}
