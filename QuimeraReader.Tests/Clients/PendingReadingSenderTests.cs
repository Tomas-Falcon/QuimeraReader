using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

/// <summary>El progreso tiene que llegar al servidor solo, sin esperar a que se pase otra página.</summary>
// El turno de envío es uno por proceso: estas dos clases no pueden ir a la vez
[Collection("PendingReadingSender")]
public class PendingReadingSenderTests
{
    private static readonly PendingOwner User = new("http://server/", 1);
    private static readonly ReachabilityTimings Fast = new() { MinProbeGap = TimeSpan.Zero, Backoff = [TimeSpan.FromMilliseconds(30)] };

    private sealed class Network(ServerReachability server) : INetworkStateService
    {
        public bool IsOffline => server.IsDown;
        public bool IsForceOffline => false;
        public event Action OnNetworkStateChanged { add { } remove { } }
        public Task InitializeAsync() => Task.CompletedTask;
        public void SetForceOffline(bool forceOffline) { }
    }

    private sealed class Config : IServerConfigService
    {
        public bool NeedsConfiguration => false;
        public string? ServerUrl => "http://server/";
        public void SaveServerUrl(string url) { }
        public bool UsesBearerToken => true;
        public string? AuthToken => null;
        public void SaveAuthToken(string? token) { }
        public bool UseNativeMediaProxy => false;
        public string? CachedUserJson => """{"Id":1}""";
    }

    private sealed class Handler(Func<int, CancellationToken, Task<HttpStatusCode>> answer) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(await answer(Interlocked.Increment(ref Calls), cancellationToken));
    }

    private static async Task<HttpStatusCode> DeadConnection(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return HttpStatusCode.OK;
    }

    private static PendingReadingSender Sender(HttpMessageHandler handler, PendingReading pending, ServerReachability server) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://server/") }, pending, new Network(server), new Config(), server,
            new ServiceCollection().BuildServiceProvider(), NullLogger<PendingReadingSender>.Instance)
        { SendTimeout = TimeSpan.FromMilliseconds(100) };

    private static UpdatePositionRequest Page(double percentage) => new() { CurrentEpubCfi = "cfi", PercentageCompleted = percentage, ReadAt = DateTime.UtcNow };

    [Fact]
    public async Task A_send_stuck_on_a_dead_connection_is_repeated_when_the_server_is_there()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var pending = new PendingReading(null);
        var handler = new Handler((call, token) => call == 1 ? DeadConnection(token) : Task.FromResult(HttpStatusCode.OK));

        await Sender(handler, pending, server).SavePositionAsync(15, Page(8), sendNow: true).WaitAsync(TimeSpan.FromSeconds(5));

        handler.Calls.Should().Be(2);
        pending.Positions(User).Should().BeEmpty();
    }

    [Fact]
    public async Task What_was_read_offline_is_sent_after_closing_and_reopening_the_browser()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        string? stored = null;
        PendingReading Open() => new(() => stored, json => stored = json);
        var before = Open();
        before.SetKnown(User, 15, null);
        before.AddPosition(User, 15, Page(8));

        var reopened = Open();
        var handler = new Handler((_, _) => Task.FromResult(HttpStatusCode.OK));
        await Sender(handler, reopened, server).FlushAsync();

        reopened.Positions(User).Should().BeEmpty();
        handler.Calls.Should().Be(2, "se mira lo del servidor y luego se envía");
    }

    [Fact]
    public async Task Without_server_it_is_kept_and_the_connection_marked_as_down_so_its_return_sends_it()
    {
        var up = false;
        using var server = new ServerReachability(_ => Task.FromResult(up), Fast);
        var pending = new PendingReading(null);
        var handler = new Handler((_, token) => up ? Task.FromResult(HttpStatusCode.OK) : DeadConnection(token));
        var sender = Sender(handler, pending, server);
        var sent = new TaskCompletionSource();
        server.Changed += async () => { if (!server.IsDown) { await sender.FlushAsync(); sent.TrySetResult(); } };

        await sender.SavePositionAsync(15, Page(8), sendNow: true).WaitAsync(TimeSpan.FromSeconds(5));
        server.IsDown.Should().BeTrue();
        pending.Positions(User).Should().ContainSingle();

        up = true;
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pending.Positions(User).Should().BeEmpty();
    }

    [Fact]
    public async Task It_gives_up_after_a_few_tries_and_keeps_what_was_read()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var pending = new PendingReading(null);
        var handler = new Handler((_, token) => DeadConnection(token));

        await Sender(handler, pending, server).SavePositionAsync(15, Page(8), sendNow: true).WaitAsync(TimeSpan.FromSeconds(5));

        handler.Calls.Should().Be(3);
        pending.Positions(User).Should().ContainSingle();
    }

    [Fact]
    public async Task A_proxy_answering_503_during_a_restart_counts_as_a_drop()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var pending = new PendingReading(null);
        var handler = new Handler((call, _) => Task.FromResult(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));

        await Sender(handler, pending, server).SavePositionAsync(15, Page(8), sendNow: true).WaitAsync(TimeSpan.FromSeconds(5));

        handler.Calls.Should().Be(2);
        pending.Positions(User).Should().BeEmpty();
    }

    [Fact]
    public async Task A_server_error_is_not_repeated_right_away()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var pending = new PendingReading(null);
        var handler = new Handler((_, _) => Task.FromResult(HttpStatusCode.InternalServerError));

        await Sender(handler, pending, server).SavePositionAsync(15, Page(8), sendNow: true);

        handler.Calls.Should().Be(1);
        pending.Positions(User).Should().ContainSingle();
    }

    private sealed class WebConfig : IServerConfigService
    {
        public bool NeedsConfiguration => false;
        public string? ServerUrl => "http://server/";
        public void SaveServerUrl(string url) { }
        public bool UsesBearerToken => false;
        public string? AuthToken => null;
        public void SaveAuthToken(string? token) { }
        public bool UseNativeMediaProxy => false;
        public string? CachedUserJson => null;
    }

    [Fact]
    public async Task A_session_finished_after_the_login_expired_is_sent_when_the_user_comes_back()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var auth = new AuthStateService { User = new CurrentUser { Id = User.UserId } };
        var pending = new PendingReading(null);
        var answer = HttpStatusCode.Unauthorized;
        var handler = new Handler((_, _) => Task.FromResult(answer));
        var sender = new PendingReadingSender(new HttpClient(handler) { BaseAddress = new Uri("http://server/") }, pending, new Network(server), new WebConfig(), server,
            new ServiceCollection().AddSingleton(auth).BuildServiceProvider(), NullLogger<PendingReadingSender>.Instance);
        await sender.SavePositionAsync(15, Page(8), sendNow: true);
        auth.User = null; // el 401 cierra la sesión en el cliente

        var end = DateTime.UtcNow;
        await sender.SaveSessionAsync(new ReadingSessionDto(15, end.AddMinutes(-5), end, 300, 900, 7, 8));
        await sender.SavePositionAsync(15, Page(9), sendNow: true);
        pending.Sessions(User).Should().ContainSingle();
        pending.Positions(User).Single().Request.PercentageCompleted.Should().Be(9);

        answer = HttpStatusCode.NoContent;
        auth.User = new CurrentUser { Id = User.UserId };
        await sender.FlushAsync();
        pending.Sessions(User).Should().BeEmpty();
        pending.Positions(User).Should().BeEmpty();
    }

    [Fact]
    public async Task After_the_login_expires_reading_belongs_to_the_last_user_of_that_server_only()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var auth = new AuthStateService { User = new CurrentUser { Id = 1 } };
        var pending = new PendingReading(null);
        PendingReadingSender On(string address) => new(new HttpClient(new Handler((_, _) => Task.FromResult(HttpStatusCode.Unauthorized))) { BaseAddress = new Uri(address) },
            pending, new Network(server), new WebConfig(), server, new ServiceCollection().AddSingleton(auth).BuildServiceProvider(), NullLogger<PendingReadingSender>.Instance);
        var here = On("http://server/");
        await here.FlushAsync();
        auth.User = null;

        here.Owner.Should().Be(User);
        var other = On("http://other/");
        other.Owner.Should().BeNull();
        await other.SavePositionAsync(15, Page(8), sendNow: false);
        pending.Positions(User).Should().BeEmpty();

        auth.User = new CurrentUser { Id = 2 };
        await here.FlushAsync();
        auth.User = null;
        here.Owner.Should().Be(new PendingOwner("http://server/", 2));
    }
}
