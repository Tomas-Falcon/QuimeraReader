using Microsoft.Maui.Networking;
using Microsoft.Maui.Storage;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Mobile.Services;

/// <summary>
/// Android y Windows. Lo que dice el sistema no basta: con una VPN (Tailscale) sigue viendo red aunque no haya wifi,
/// así que quien decide es <see cref="ServerReachability"/>.
/// </summary>
public class MauiNetworkStateService : ReachabilityNetworkState
{
    private const string ForceOfflineKey = "ForceOffline";

    public MauiNetworkStateService(ServerReachability reachability) : base(reachability)
    {
        Connectivity.Current.ConnectivityChanged += (_, e) => DeviceNetworkChanged(HasNetwork(e.NetworkAccess));
        if (!HasNetwork(Connectivity.Current.NetworkAccess)) reachability.MarkDown();
    }

    private static bool HasNetwork(NetworkAccess access) =>
        access is NetworkAccess.Internet or NetworkAccess.Local or NetworkAccess.ConstrainedInternet;

    public override Task InitializeAsync()
    {
        IsForceOffline = Preferences.Default.Get(ForceOfflineKey, false);
        return Task.CompletedTask;
    }

    protected override void SaveForceOffline(bool forceOffline) => Preferences.Default.Set(ForceOfflineKey, forceOffline);
}
