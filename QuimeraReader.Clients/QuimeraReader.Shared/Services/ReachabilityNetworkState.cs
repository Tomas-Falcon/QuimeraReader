using QuimeraReader.Shared.Interfaces;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Base común del estado de conexión: se está sin conexión si el usuario lo pidió o si el servidor no responde.
/// Cada plataforma solo avisa de los cambios de red del dispositivo y guarda la preferencia.
/// </summary>
public abstract class ReachabilityNetworkState : INetworkStateService
{
    protected ServerReachability Reachability { get; }

    protected ReachabilityNetworkState(ServerReachability reachability)
    {
        Reachability = reachability;
        // Con "Trabajar sin conexión" puesto, que el servidor vaya o venga no cambia nada
        Reachability.Changed += () => { if (!IsForceOffline) OnNetworkStateChanged?.Invoke(); };
    }

    public bool IsOffline => IsForceOffline || Reachability.IsDown;
    public bool IsForceOffline { get; protected set; }
    public event Action? OnNetworkStateChanged;

    public abstract Task InitializeAsync();
    protected abstract void SaveForceOffline(bool forceOffline);

    public void SetForceOffline(bool forceOffline)
    {
        IsForceOffline = forceOffline;
        SaveForceOffline(forceOffline);
        OnNetworkStateChanged?.Invoke();
    }

    /// <summary>
    /// El dispositivo cambió de red. Sin red se pasa a lo guardado al momento; con red se pregunta al servidor antes de
    /// darlo por vuelto (la VPN tarda en reconectar).
    /// </summary>
    protected void DeviceNetworkChanged(bool hasNetwork)
    {
        if (hasNetwork) _ = Reachability.CheckAsync();
        else Reachability.MarkDown();
    }
}
