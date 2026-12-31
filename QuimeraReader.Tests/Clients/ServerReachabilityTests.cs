using System.Diagnostics;
using System.Net;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

/// <summary>Wifi que va y viene: las pantallas no pueden quedarse esperando a un servidor que no está.</summary>
public class ServerReachabilityTests
{
    private static readonly ReachabilityTimings Fast = new()
    {
        SlowAfter = TimeSpan.FromMilliseconds(30),
        RecheckPending = TimeSpan.FromMilliseconds(30),
        MinProbeGap = TimeSpan.Zero,
        Backoff = [TimeSpan.FromMilliseconds(30)],
    };

    private static async Task<HttpResponseMessage> NeverAnswers(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        throw new InvalidOperationException();
    }

    private static async Task Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        condition().Should().BeTrue();
    }

    [Fact]
    public async Task A_hanging_request_is_cut_as_soon_as_the_probe_fails()
    {
        using var server = new ServerReachability(_ => Task.FromResult(false), Fast);
        var clock = Stopwatch.StartNew();

        await FluentActions.Awaiting(() => server.GuardAsync(NeverAnswers)).Should().ThrowAsync<ServerUnreachableException>();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        server.IsDown.Should().BeTrue();
    }

    [Fact]
    public async Task A_request_cut_because_the_server_was_given_up_does_not_wait_for_another_probe()
    {
        // La red del dispositivo se fue mientras se comprobaba el servidor: la comprobación aún tardaría
        using var server = new ServerReachability(async token => { await Task.Delay(Timeout.Infinite, token); return true; }, Fast);
        var request = server.GuardAsync(NeverAnswers);
        server.MarkDown();

        await FluentActions.Awaiting(() => request.WaitAsync(TimeSpan.FromSeconds(3))).Should().ThrowAsync<ServerUnreachableException>();
    }

    [Fact]
    public async Task While_down_requests_do_not_even_go_out()
    {
        using var server = new ServerReachability(_ => Task.FromResult(false), Fast);
        server.MarkDown();
        var sent = false;

        await FluentActions.Awaiting(() => server.GuardAsync(_ => { sent = true; return Task.FromResult(1); })).Should().ThrowAsync<ServerUnreachableException>();

        sent.Should().BeFalse();
    }

    [Fact]
    public async Task It_notices_the_server_is_back_and_says_so_once()
    {
        var up = false;
        using var server = new ServerReachability(_ => Task.FromResult(up), Fast);
        var changes = new List<bool>();
        server.Changed += () => { lock (changes) changes.Add(server.IsDown); };

        server.MarkDown();
        up = true;
        await Until(() => !server.IsDown);

        lock (changes) changes.Should().Equal(true, false);
        (await server.GuardAsync(_ => Task.FromResult(7))).Should().Be(7);
    }

    [Fact]
    public async Task In_the_background_it_does_not_ask()
    {
        var probes = 0;
        using var server = new ServerReachability(_ => { probes++; return Task.FromResult(true); }, Fast) { Paused = true };
        server.MarkDown();
        await Task.Delay(200);
        probes.Should().Be(0);

        server.Paused = false;
        await Until(() => !server.IsDown);
    }

    [Fact]
    public async Task A_micro_cut_is_retried_once()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var attempts = 0;

        var result = await server.GuardAsync(_ => ++attempts == 1 ? throw new HttpRequestException("reset") : Task.FromResult("ok"));

        result.Should().Be("ok");
        attempts.Should().Be(2);
        server.IsDown.Should().BeFalse();
    }

    [Fact]
    public async Task A_slow_but_alive_server_is_not_cut()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        var result = await server.GuardAsync(async token => { await Task.Delay(300, token); return "slow"; });
        result.Should().Be("slow");
    }

    [Fact]
    public async Task Leaving_the_page_is_not_a_server_failure()
    {
        using var server = new ServerReachability(_ => Task.FromResult(true), Fast);
        using var page = new CancellationTokenSource(50);

        await FluentActions.Awaiting(() => server.GuardAsync(NeverAnswers, page.Token)).Should().ThrowAsync<OperationCanceledException>();

        server.IsDown.Should().BeFalse();
    }

    [Theory]
    [InlineData(200, "text/plain", true)]
    [InlineData(401, "application/json", true)]
    [InlineData(200, "text/html", false)] // portal de un wifi público
    [InlineData(502, "text/plain", false)]
    public void Only_a_real_answer_counts(int status, string type, bool alive)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("x", null, type) };
        ServerProbe.IsAlive(response).Should().Be(alive);
    }

    private sealed class Server(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return answer(request, cancellationToken);
        }
    }

    private static HttpClient Client(Server server, ServerReachability reachability, bool forcedOffline = false) =>
        new(new AuthHeaderHandler(() => null, server, reachability, () => forcedOffline || reachability.IsDown)) { BaseAddress = new Uri("http://server/") };

    [Fact]
    public async Task While_down_the_session_check_still_goes_out_and_brings_the_app_back()
    {
        var server = new Server((_, _) => Task.FromResult(new HttpResponseMessage { Content = new StringContent("{}") }));
        using var reachability = new ServerReachability(_ => Task.FromResult(false), Fast with { Backoff = [TimeSpan.FromMinutes(1)] });
        reachability.MarkDown();
        var http = Client(server, reachability);

        await FluentActions.Awaiting(() => http.GetAsync("api/Books")).Should().ThrowAsync<HttpRequestException>();
        await http.GetAsync("api/auth/status");

        server.Requests.Should().Equal("GET /api/auth/status");
        reachability.IsDown.Should().BeFalse();
    }

    [Fact]
    public async Task Working_offline_on_purpose_keeps_reads_on_the_device()
    {
        var server = new Server((_, _) => Task.FromResult(new HttpResponseMessage()));
        using var reachability = new ServerReachability(_ => Task.FromResult(true), Fast);

        await FluentActions.Awaiting(() => Client(server, reachability, forcedOffline: true).GetAsync("api/series")).Should().ThrowAsync<ServerUnreachableException>();

        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Downloads_and_uploads_are_never_cut()
    {
        var server = new Server(async (_, token) => { await Task.Delay(300, token); return new HttpResponseMessage(); });
        using var reachability = new ServerReachability(_ => Task.FromResult(false), Fast);
        var http = Client(server, reachability);

        (await http.GetAsync("api/media/books/1/file.epub")).IsSuccessStatusCode.Should().BeTrue();
        (await http.PostAsync("api/Books/upload", new StringContent("x"))).IsSuccessStatusCode.Should().BeTrue();
    }
}
