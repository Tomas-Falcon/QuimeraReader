namespace QuimeraReader.Shared.Components;

/// <summary>Estado explícito de carga de una página de detalle (no confundir "cargando" con "no existe").</summary>
public enum LoadState
{
    Loading,
    Loaded,
    NotFound,
    Error
}
