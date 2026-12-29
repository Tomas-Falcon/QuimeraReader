using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using QuimeraReader.Shared.Interfaces;
using QuimeraReader.Shared.Models;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

/// <summary>Lo hecho en modo avión llega entero, en orden y sin duplicados al volver la conexión.</summary>
// El turno de envío es uno por proceso: estas dos clases no pueden ir a la vez
[Collection("PendingReadingSender")]
public class PendingChangesTests
{
    private static readonly PendingOwner Me = new("http://server/", 1);
    private static readonly DateTime At = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Network : INetworkStateService
    {
        public bool IsOffline { get; set; }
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

    /// <summary>Un servidor con un libro y sus marcas.</summary>
    private sealed class Server : HttpMessageHandler
    {
        public Book Book = new() { Id = 7 };
        public List<AnnotationDto> Annotations = [];
        public List<string> Writes = [];
        public bool LoseNextAnswer;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(token);
            if (request.Method != HttpMethod.Get) Writes.Add($"{request.Method} {path}");
            object answer = new { };
            if (path.EndsWith("/positions"))
            {
                var sent = JsonSerializer.Deserialize<UpdatePositionRequest>(body, JsonSerializerOptions.Web)!;
                (Book.CurrentEpubCfi, Book.PercentageCompleted, Book.LastReadAt) = (sent.CurrentEpubCfi, sent.PercentageCompleted, sent.ReadAt);
            }
            else if (path.EndsWith("/status")) Book.ReadingStatus = JsonSerializer.Deserialize<BulkStatusUpdateRequest>(body, JsonSerializerOptions.Web)!.Status;
            else if (path.Contains("/annotations"))
            {
                var sent = body == "" ? null : JsonSerializer.Deserialize<AnnotationDto>(body, JsonSerializerOptions.Web)!;
                int.TryParse(path.Split('/')[^1], out var id);
                if (request.Method == HttpMethod.Get) answer = Annotations;
                else if (request.Method == HttpMethod.Post)
                {
                    sent!.Id = Annotations.Count + 100;
                    Annotations.Add(sent);
                    answer = sent;
                }
                else if (request.Method == HttpMethod.Put) Annotations.Single(a => a.Id == id).Note = sent!.Note;
                else Annotations.RemoveAll(a => a.Id == id);
            }
            else if (request.Method == HttpMethod.Get) answer = Book;
            if (LoseNextAnswer && request.Method != HttpMethod.Get)
            {
                LoseNextAnswer = false;
                throw new IOException("lost");
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer, JsonSerializerOptions.Web), Encoding.UTF8, "application/json") };
        }
    }

    private readonly Server _server = new();
    private readonly Network _network = new() { IsOffline = true };
    private readonly PendingReading _pending = new(null);

    private PendingReadingSender Sender(string address = "http://server/") =>
        new(new HttpClient(_server) { BaseAddress = new Uri(address) }, _pending, _network, new Config(),
            new ServerReachability(_ => Task.FromResult(true), new() { MinProbeGap = TimeSpan.Zero, Backoff = [TimeSpan.FromMilliseconds(30)] }),
            new ServiceCollection().BuildServiceProvider(), NullLogger<PendingReadingSender>.Instance);

    private static AnnotationDto Mark(int id = 0, string note = "") => new() { Id = id, CfiRange = "cfi", SelectedText = "texto", Note = note, ColorHex = "", CreatedAt = At };
    private static UpdatePositionRequest Page(string cfi, double percentage, DateTime at) => new() { CurrentEpubCfi = cfi, PercentageCompleted = percentage, ReadAt = at };

    // El envío es exclusivo en todo el proceso: si otra prueba lo tiene, este sale sin hacer nada
    private static async Task FlushAsync(PendingReadingSender sender, Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
        {
            await sender.FlushAsync();
            if (!done()) await Task.Delay(20);
        }
        done().Should().BeTrue();
    }

    [Fact]
    public async Task Everything_done_offline_arrives_in_order_and_the_counter_returns_to_zero()
    {
        var sender = Sender();
        var synced = 0;
        _pending.Synced += count => synced = count;
        await sender.SavePositionAsync(7, Page("a", 10, At), sendNow: false, DateTime.MinValue);
        _pending.SetStatus(Me, [7], "NextToRead", At.AddMinutes(2));
        _pending.AddAnnotation(Me, 7, Mark());
        _pending.AddAnnotation(Me, 7, new AnnotationDto { CfiRange = "x", Kind = AnnotationDto.ListenKind, AudioPosition = 5, CreatedAt = At.AddMinutes(1) });
        sender.WaitingCount.Should().Be(4);

        _network.IsOffline = false;
        await FlushAsync(sender, () => synced > 0);

        synced.Should().Be(4);
        sender.WaitingCount.Should().Be(0);
        _server.Writes.Should().Equal("POST /api/Books/7/positions", "POST /api/Books/7/annotations", "POST /api/Books/7/annotations", "PUT /api/Books/bulk/status");
        _server.Annotations.Should().HaveCount(2);
    }

    [Fact]
    public void Creating_editing_and_deleting_an_unsent_mark_leaves_nothing()
    {
        var added = _pending.AddAnnotation(Me, 7, Mark());
        _pending.EditAnnotation(Me, 7, Mark(added.Id, "nota"), At);
        _pending.Changes(Me).Should().ContainSingle().Which.Annotation!.Note.Should().Be("nota");
        _pending.DeleteAnnotation(Me, 7, Mark(added.Id), At);
        _pending.Changes(Me).Should().BeEmpty();
    }

    [Fact]
    public async Task An_offline_edit_changes_the_mark_of_the_server_instead_of_adding_another()
    {
        _server.Annotations.Add(Mark(100));
        _pending.EditAnnotation(Me, 7, Mark(100, "editada"), At);
        _network.IsOffline = false;
        await FlushAsync(Sender(), () => _pending.Changes(Me).Count == 0);
        _server.Annotations.Should().ContainSingle().Which.Note.Should().Be("editada");
    }

    [Fact]
    public async Task A_mark_whose_answer_was_lost_is_not_duplicated()
    {
        _pending.AddAnnotation(Me, 7, Mark());
        _server.LoseNextAnswer = true;
        _network.IsOffline = false;
        await FlushAsync(Sender(), () => _pending.Changes(Me).Count == 0);
        _server.Annotations.Should().ContainSingle();
    }

    [Fact]
    public void A_mark_deleted_while_it_was_being_sent_is_deleted_on_the_server_too()
    {
        var added = _pending.AddAnnotation(Me, 7, Mark());
        var sending = _pending.Changes(Me).Single();
        _pending.DeleteAnnotation(Me, 7, added, At);
        _pending.CompleteCreate(Me, sending, 100);
        var change = _pending.Changes(Me).Should().ContainSingle().Subject;
        (change.Kind, change.Annotation!.Id).Should().Be((PendingChangeKind.DeleteAnnotation, 100));
    }

    [Fact]
    public async Task What_was_read_on_one_server_is_never_sent_to_another()
    {
        await Sender().SavePositionAsync(7, Page("a", 10, At), sendNow: false, DateTime.MinValue);
        _network.IsOffline = false;
        var other = Sender("http://other/");
        await other.FlushAsync();
        other.WaitingCount.Should().Be(0);
        _server.Writes.Should().BeEmpty();
        _pending.Positions(Me).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, "aqui")]
    [InlineData(false, "alli")]
    public async Task Reading_far_apart_on_two_devices_waits_for_the_answer(bool keepHere, string expected)
    {
        var sender = Sender();
        await sender.SavePositionAsync(7, Page("aqui", 30, At), sendNow: false, At.AddDays(-1));
        _server.Book = new Book { Id = 7, CurrentEpubCfi = "alli", PercentageCompleted = 80, LastReadAt = At.AddHours(-2) };
        _network.IsOffline = false;

        await FlushAsync(sender, () => _pending.Positions(Me).Single().Held);
        _server.Writes.Should().BeEmpty();

        var conflict = sender.Reconcile(_server.Book)!;
        (conflict.Here.Percentage, conflict.There.Percentage).Should().Be((30d, 80d));
        await sender.ResolveConflictAsync(conflict, keepHere);
        await FlushAsync(sender, () => _pending.Positions(Me).Count == 0);
        _server.Book.CurrentEpubCfi.Should().Be(expected);
    }
}
