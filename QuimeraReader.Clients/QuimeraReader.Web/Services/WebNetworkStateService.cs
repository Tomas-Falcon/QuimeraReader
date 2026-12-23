using System.Threading.Tasks;
using Microsoft.JSInterop;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Web.Services
{
    public class WebNetworkStateService : ReachabilityNetworkState
    {
        private readonly IJSRuntime _jsRuntime;
        private bool _initialized;

        public WebNetworkStateService(IJSRuntime jsRuntime, ServerReachability reachability) : base(reachability)
        {
            _jsRuntime = jsRuntime;
        }

        public override async Task InitializeAsync()
        {
            if (_initialized) return;
            _initialized = true;

            if (!await _jsRuntime.InvokeAsync<bool>("window.quimeraNetwork.isOnline")) Reachability.MarkDown();
            await _jsRuntime.InvokeVoidAsync("window.quimeraNetwork.registerListener", DotNetObjectReference.Create(this));
        }

        [JSInvokable]
        public void OnNetworkStateChangedJS(bool isOnline) => DeviceNetworkChanged(isOnline);

        // En la web dura lo que la pestaña
        protected override void SaveForceOffline(bool forceOffline) { }
    }
}
