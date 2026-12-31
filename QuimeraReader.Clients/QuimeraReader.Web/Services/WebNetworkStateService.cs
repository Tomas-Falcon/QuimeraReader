using System.Threading.Tasks;
using Microsoft.JSInterop;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Web.Services
{
    public class WebNetworkStateService : ReachabilityNetworkState
    {
        private readonly IJSRuntime _jsRuntime;
        private bool _initialized;
        private const string ForceOfflineKey = "quimera_force_offline";

        public WebNetworkStateService(IJSRuntime jsRuntime, ServerReachability reachability) : base(reachability)
        {
            _jsRuntime = jsRuntime;
            try { IsForceOffline = (_jsRuntime as IJSInProcessRuntime)?.Invoke<string?>("localStorage.getItem", ForceOfflineKey) == "1"; }
            catch (JSException ex) { QuimeraReader.Shared.ClientLog.Swallowed(ex, "Leer el modo sin conexión"); }
        }

        public override async Task InitializeAsync()
        {
            if (_initialized) return;
            _initialized = true;

            if (!await _jsRuntime.InvokeAsync<bool>("window.quimeraNetwork.startedOnline")) Reachability.MarkDown();
            await _jsRuntime.InvokeVoidAsync("window.quimeraNetwork.registerListener", DotNetObjectReference.Create(this));
        }

        [JSInvokable]
        public void OnNetworkStateChangedJS(bool isOnline) => DeviceNetworkChanged(isOnline);

        protected override void SaveForceOffline(bool forceOffline)
        {
            var js = _jsRuntime as IJSInProcessRuntime;
            try
            {
                if (forceOffline) js?.InvokeVoid("localStorage.setItem", ForceOfflineKey, "1");
                else js?.InvokeVoid("localStorage.removeItem", ForceOfflineKey);
            }
            catch (JSException ex) { QuimeraReader.Shared.ClientLog.Swallowed(ex, "Guardar el modo sin conexión"); }
        }
    }
}
