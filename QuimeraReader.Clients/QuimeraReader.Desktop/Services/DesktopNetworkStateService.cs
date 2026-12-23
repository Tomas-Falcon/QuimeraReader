using System.Net.NetworkInformation;
using System.Threading.Tasks;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Desktop.Services;

/// <summary>Los cambios de red del equipo solo provocan una comprobación: el servidor puede estar en este mismo equipo.</summary>
public class DesktopNetworkStateService : ReachabilityNetworkState
{
    private const string ForceOfflineKey = "ForceOffline";

    public DesktopNetworkStateService(ServerReachability reachability) : base(reachability)
    {
        NetworkChange.NetworkAddressChanged += (_, _) => DeviceNetworkChanged(hasNetwork: true);
        NetworkChange.NetworkAvailabilityChanged += (_, _) => DeviceNetworkChanged(hasNetwork: true);
    }

    public override Task InitializeAsync()
    {
        IsForceOffline = DesktopPreferences.Get(ForceOfflineKey, false);
        return Task.CompletedTask;
    }

    protected override void SaveForceOffline(bool forceOffline) => DesktopPreferences.Set(ForceOfflineKey, forceOffline);
}
