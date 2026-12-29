using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Infrastructure.Services.Transcription;

namespace QuimeraReader.Tests.Common;

/// <summary>Servidor HTTP local que hace de API de transcripción: guarda lo que recibe y responde lo que diga el test.</summary>
public sealed class FakeTranscriptionServer : IDisposable
{
    private readonly HttpListener _listener;
    private int _count;

    public sealed record Received(string Path, string? Authorization, string Fields, byte[] Wav);
    public ConcurrentQueue<Received> Requests { get; } = new();
    /// <summary>Respuesta a la petición n (desde 0).</summary>
    public Func<int, (int Status, string Body)> Respond { get; set; } = _ => (200, """{"text":""}""");
    public TimeSpan Delay { get; set; }
    public string Url { get; }

    public FakeTranscriptionServer()
    {
        for (int attempt = 0; ; attempt++)
        {
            Url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}/v1/";
            // Un HttpListener que no pudo arrancar (puerto ocupado) queda inservible
            _listener = new HttpListener();
            _listener.Prefixes.Add(Url);
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 20) { }
        }
        _ = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                using var memory = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(memory);
                var body = memory.ToArray();
                int wavStart = body.AsSpan().IndexOf("RIFF"u8);
                int wavLength = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(wavStart + 4)) + 8;
                var fields = Encoding.UTF8.GetString(body, 0, wavStart) + Encoding.UTF8.GetString(body, wavStart + wavLength, body.Length - wavStart - wavLength);
                Requests.Enqueue(new Received(context.Request.Url!.AbsolutePath, context.Request.Headers["Authorization"], fields, body[wavStart..(wavStart + wavLength)]));

                var (status, answer) = Respond(_count++);
                await Task.Delay(Delay);
                context.Response.StatusCode = status;
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                context.Response.Close();
            }
            catch (Exception) when (!_listener.IsListening) { return; }
            catch (HttpListenerException) { }
        }
    }

    public void Dispose() => _listener.Close();
}

public sealed class TranscriptionTests : IDisposable
{
    private const string Key = "sk-test-not-real";
    private readonly FakeTranscriptionServer _server = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("qr-stt-").FullName;

    public void Dispose()
    {
        _server.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static string Segments(params (double Start, double End, string Text)[] segments) => JsonSerializer.Serialize(new
    {
        text = string.Join(' ', segments.Select(s => s.Text)),
        segments = segments.Select(s => new { start = s.Start, end = s.End, text = s.Text })
    });

    /// <summary>WAV mono de 16 bits a 1 kHz con ruido constante, salvo donde silentAt dice que hay silencio.</summary>
    private string Wav(double seconds, Func<double, bool>? silentAt = null)
    {
        const int rate = 1000;
        int samples = (int)(seconds * rate);
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        writer.Write("RIFF"u8); writer.Write(46 + samples * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        // FFmpeg escribe un bloque LIST antes de los datos
        writer.Write("LIST"u8); writer.Write(2); writer.Write((short)0);
        writer.Write("data"u8); writer.Write(samples * 2);
        for (int i = 0; i < samples; i++) writer.Write((short)(silentAt?.Invoke(i / (double)rate) == true ? 0 : 5000));
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(path, memory.ToArray());
        return path;
    }

    private OpenAiCompatibleProvider Provider(TimeSpan? timeout = null) =>
        new(new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(10) },
            TranscriptionProviderFactory.ReadExternal(_server.Url, Key, "test-model") with
            {
                PieceDuration = TimeSpan.FromSeconds(10), CutSearchWindow = TimeSpan.FromSeconds(4), RetryDelay = TimeSpan.FromMilliseconds(1)
            });

    private static async Task<List<TranscriptSegment>> Run(ITranscriptionProvider provider, string wav)
    {
        var result = new List<TranscriptSegment>();
        using (provider)
            await foreach (var segment in provider.TranscribeAsync(wav)) result.Add(segment);
        return result;
    }

    private async Task<TranscriptionException> Fails(TimeSpan? timeout = null)
    {
        var wav = Wav(1);
        return (await FluentActions.Awaiting(() => Run(Provider(timeout), wav)).Should().ThrowAsync<TranscriptionException>()).Which;
    }

    [Fact]
    public async Task Pieces_are_cut_in_silence_and_their_times_are_shifted()
    {
        _server.Respond = n => (200, Segments((0.5, 1.5, $" frase {n} ")));

        var segments = await Run(Provider(), Wav(17, t => t is >= 7 and < 8));

        var requests = _server.Requests.ToArray();
        requests.Should().HaveCount(2);
        double cut = (requests[0].Wav.Length - 44) / 2000.0;
        cut.Should().BeInRange(7, 8);
        requests.Sum(r => r.Wav.Length - 44).Should().Be(17 * 2000, "no se pierde ni se repite audio");
        segments[0].Should().Be(new TranscriptSegment(0.5, 1.5, "frase 0"));
        segments[1].Start.Should().BeApproximately(cut + 0.5, 0.001);
        segments[1].End.Should().BeApproximately(cut + 1.5, 0.001);
    }

    [Fact]
    public async Task Request_follows_the_openai_format()
    {
        await Run(Provider(), Wav(1));

        var request = _server.Requests.Should().ContainSingle().Subject;
        request.Path.Should().Be("/v1/audio/transcriptions");
        request.Authorization.Should().Be("Bearer " + Key);
        request.Fields.Should().Contain("test-model").And.Contain("verbose_json").And.Contain("response_format");
    }

    [Fact]
    public async Task Segments_past_the_end_of_a_piece_do_not_overlap_the_next_one()
    {
        _server.Respond = n => (200, Segments((0, 60, "larga")));
        var segments = await Run(Provider(), Wav(15));
        segments[0].End.Should().BeLessThanOrEqualTo(segments[1].Start);
        segments[1].End.Should().Be(15);
    }

    [Theory]
    [InlineData(401, TranscriptionErrors.Unauthorized, 1)]
    [InlineData(404, TranscriptionErrors.NotFound, 1)]
    [InlineData(413, TranscriptionErrors.TooLarge, 1)]
    [InlineData(400, TranscriptionErrors.Rejected, 1)]
    [InlineData(429, TranscriptionErrors.RateLimited, 4)]
    [InlineData(503, TranscriptionErrors.Server, 4)]
    public async Task Http_errors_have_a_clear_reason_and_never_show_the_key(int status, string code, int attempts)
    {
        _server.Respond = _ => (status, $$$"""{"error":{"message":"Incorrect API key provided: {{{Key}}}"}}""");
        var error = await Fails();
        error.Code.Should().Be(code);
        error.Message.Should().Contain(status.ToString()).And.Contain("Incorrect API key").And.NotContain(Key);
        _server.Requests.Should().HaveCount(attempts);
    }

    [Fact]
    public async Task No_credit_is_not_retried()
    {
        _server.Respond = _ => (429, """{"error":{"message":"No credit","code":"insufficient_quota"}}""");
        (await Fails()).Code.Should().Be(TranscriptionErrors.RateLimited);
        _server.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_temporary_error_recovers_without_failing_the_book()
    {
        _server.Respond = n => n == 0 ? (429, "slow down") : (200, Segments((0, 1, "hola")));
        (await Run(Provider(), Wav(1))).Should().ContainSingle();
    }

    [Fact]
    public async Task A_silent_server_is_reported_as_a_timeout()
    {
        _server.Delay = TimeSpan.FromSeconds(2);
        (await Fails(TimeSpan.FromMilliseconds(200))).Code.Should().Be(TranscriptionErrors.Timeout);
    }

    [Fact]
    public async Task A_closed_server_is_reported_as_unreachable()
    {
        _server.Dispose();
        (await Fails()).Code.Should().Be(TranscriptionErrors.Unreachable);
    }

    [Theory]
    [InlineData("""{"text":"hola"}""", TranscriptionErrors.NoTimestamps)]
    [InlineData("""{"text":"hola","segments":[{"text":"hola"}]}""", TranscriptionErrors.NoTimestamps)]
    [InlineData("""{"text":"hola","segments":[{"text":"hola","start":0,"end":0}]}""", TranscriptionErrors.NoTimestamps)]
    [InlineData("<html>login</html>", TranscriptionErrors.InvalidResponse)]
    [InlineData("{}", TranscriptionErrors.InvalidResponse)]
    public async Task Answers_without_times_are_an_error_not_an_empty_map(string body, string code)
    {
        _server.Respond = _ => (200, body);
        (await Fails()).Code.Should().Be(code);
    }

    [Theory]
    [InlineData("http://nas:8000/v1", "http://nas:8000/v1/audio/transcriptions")]
    [InlineData("http://nas:8000/v1/", "http://nas:8000/v1/audio/transcriptions")]
    [InlineData("http://nas:8000/v1/audio/transcriptions", "http://nas:8000/v1/audio/transcriptions")]
    public void Base_url_is_accepted_with_or_without_the_path(string typed, string expected) =>
        TranscriptionProviderFactory.ReadExternal(typed, "", "m").TranscriptionsUrl.ToString().Should().Be(expected);

    [Theory]
    [InlineData("", "k", "m")]
    [InlineData("ftp://x/", "k", "m")]
    [InlineData("http://x/", "k", "")]
    [InlineData("http://x/", "k\nz", "m")]
    public void Incomplete_settings_are_reported(string url, string key, string model) =>
        FluentActions.Invoking(() => TranscriptionProviderFactory.ReadExternal(url, key, model))
            .Should().Throw<TranscriptionException>().Which.Code.Should().Be(TranscriptionErrors.NotConfigured);

    private sealed class PlainHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    // El audio de estos tests ya es WAV: no hace falta FFmpeg
    private sealed class CopyConverter : AudioConverter
    {
        public override Task ToWavAsync(string source, string wavPath, TimeSpan? maxDuration = null, CancellationToken cancellationToken = default)
        {
            File.Copy(source, wavPath);
            return Task.CompletedTask;
        }
    }

    private static AppDbContext Db(params (string Key, string Value)[] settings)
    {
        var db = TestDbContextFactory.CreateInMemoryDbContext();
        foreach (var (key, value) in settings)
        {
            if (db.SystemSettings.Find(key) is { } row) row.Value = value;
            else db.SystemSettings.Add(new SystemSetting { Key = key, Value = value });
        }
        db.SaveChanges();
        return db;
    }

    [Fact]
    public async Task The_mode_in_settings_chooses_the_provider()
    {
        var model = Path.Combine(_dir, "ggml.bin");
        File.WriteAllText(model, "x");

        using var local = Db(("WhisperModelPath", model), ("OpenAIEndpoint", _server.Url), ("OpenAITranscriptionModel", "m"));
        (await new TranscriptionProviderFactory(local, new PlainHttp()).CreateAsync()).Should().BeOfType<LocalWhisperProvider>();

        using var external = Db(("WhisperMode", "ExternalApi"), ("OpenAIEndpoint", _server.Url), ("OpenAITranscriptionModel", "m"));
        (await new TranscriptionProviderFactory(external, new PlainHttp()).CreateAsync()).Should().BeOfType<OpenAiCompatibleProvider>();

        using var missing = Db(("WhisperModelPath", Path.Combine(_dir, "no.bin")));
        (await new TranscriptionProviderFactory(missing, new PlainHttp()).Awaiting(f => f.CreateAsync()).Should().ThrowAsync<TranscriptionException>())
            .Which.Code.Should().Be(TranscriptionErrors.ModelMissing);
    }

    [Fact]
    public async Task Alignment_with_the_external_api_writes_the_usual_sync_map()
    {
        _server.Respond = n => (200, Segments((1, 2, n == 0 ? "el viejo faro brillaba en la noche" : "la barca llegó al puerto de madrugada")));
        using var db = Db(("WhisperMode", "ExternalApi"), ("OpenAIEndpoint", _server.Url), ("OpenAITranscriptionModel", "m"));
        var service = new AudioAlignmentService(new TranscriptionProviderFactory(db, new PlainHttp()), new CopyConverter());
        EpubSpineChapter[] chapters =
        [
            new() { SpineIndex = 0, ChapterHref = "c1.xhtml", PlainText = "El viejo faro brillaba en la noche." },
            new() { SpineIndex = 1, ChapterHref = "c2.xhtml", PlainText = "La barca llegó al puerto de madrugada." }
        ];

        var result = await service.GenerateMultiTrackSyncMapAsync([(1, Wav(3)), (2, Wav(3))], string.Join(' ', chapters.Select(c => c.PlainText)), chapters);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Coverage.Should().Be(1);
        result.SyncMapJson.Should().Contain("\"trackNumber\"").And.Contain("\"chapterHref\"");
        JsonSerializer.Deserialize<List<SyncSegment>>(result.SyncMapJson!)!.Select(s => (s.TrackNumber, s.SpineIndex, s.ChapterHref, s.Start, s.End))
            .Should().Equal((1, 0, "c1.xhtml", 1d, 2d), (2, 1, "c2.xhtml", 1d, 2d));
    }
}
