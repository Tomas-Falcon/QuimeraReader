using System.Text;
using FluentAssertions;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

/// <summary>Lo que otra app comparte no se pierde ni escapa de su carpeta, y se sube una sola vez.</summary>
public sealed class SharedFileInboxTests : IDisposable
{
    private const string Target = "http://server/#1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qr-inbox-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private SharedFileInbox Inbox(long max = 1000, long free = long.MaxValue) => new(_root, max, () => free);

    private static Task<SharedFile?> Add(SharedFileInbox inbox, string? name = "libro.epub", int bytes = 10, long? declared = null) =>
        inbox.AddAsync(name, "application/epub+zip", declared, () => new MemoryStream(new byte[bytes]));

    [Theory]
    [InlineData("../../databases/x.epub", null, "x.epub")]
    [InlineData("C:\\Windows\\x.epub", null, "x.epub")]
    [InlineData("a\u202Ebupe.\n.epub", null, "abupe..epub")]
    [InlineData("que: tal?.epub", null, "que_ tal_.epub")]
    [InlineData("Vol. 2 de la saga", "application/epub+zip", "Vol. 2 de la saga.epub")]
    [InlineData("..", "audio/mpeg", "QuimeraReader.mp3")]
    [InlineData(null, null, "QuimeraReader")]
    public void Names_from_other_apps_are_cleaned(string? given, string? mime, string expected) =>
        SharedFileInbox.SafeName(given, mime).Should().Be(expected);

    [Fact]
    public void Long_names_keep_their_extension()
    {
        var name = SharedFileInbox.SafeName(new string('a', 400) + ".epub", null);
        name.Should().HaveLength(SharedFileInbox.MaxNameLength).And.EndWith(".epub");
    }

    [Fact]
    public async Task Content_stays_inside_the_inbox()
    {
        var inbox = Inbox();
        var file = await inbox.AddAsync("../../fuera.epub", null, null, () => new MemoryStream(Encoding.UTF8.GetBytes("hola")));

        file!.Name.Should().Be("fuera.epub");
        Path.GetFullPath(inbox.PathOf(file)).Should().StartWith(Path.GetFullPath(_root) + Path.DirectorySeparatorChar);
        File.ReadAllText(inbox.PathOf(file)).Should().Be("hola");
    }

    [Theory]
    [InlineData(5, 2000L, long.MaxValue, ShareRejection.TooLarge)]  // lo dice la otra app
    [InlineData(2000, 5L, long.MaxValue, ShareRejection.TooLarge)]  // la otra app miente
    [InlineData(500, 500L, 100L, ShareRejection.NoSpace)]
    [InlineData(0, null, long.MaxValue, ShareRejection.Unreadable)]
    public async Task What_cannot_be_kept_is_reported_and_leaves_nothing_behind(int bytes, long? declared, long free, ShareRejection reason)
    {
        var inbox = Inbox(free: free);
        (await Add(inbox, bytes: bytes, declared: declared)).Should().BeNull();

        inbox.TakeRejected().Should().Equal(("libro.epub", reason));
        inbox.TakeRejected().Should().BeEmpty();
        if (Directory.Exists(_root)) Directory.GetDirectories(_root).Should().BeEmpty();
        inbox.IsReceiving.Should().BeFalse();
    }

    [Fact]
    public async Task A_source_that_fails_is_reported()
    {
        var inbox = Inbox();
        (await inbox.AddAsync("a.epub", null, null, () => throw new UnauthorizedAccessException())).Should().BeNull();
        inbox.TakeRejected().Should().Equal(("a.epub", ShareRejection.Unreadable));
    }

    [Fact]
    public async Task Confirmed_files_survive_a_restart_and_half_copies_do_not()
    {
        var inbox = Inbox();
        var kept = await Add(inbox);
        await Add(inbox, "otro.epub");
        inbox.Confirm([kept!], Target);
        Directory.CreateDirectory(Path.Combine(_root, "a-medias"));

        var reopened = Inbox();
        reopened.Waiting(Target).Select(f => f.Name).Should().Equal("libro.epub");
        reopened.Unconfirmed(Target).Select(f => f.Name).Should().Equal("otro.epub");
        Directory.Exists(Path.Combine(_root, "a-medias")).Should().BeFalse();
    }

    [Fact]
    public async Task Another_user_or_server_is_asked_again()
    {
        var inbox = Inbox();
        inbox.Confirm([(await Add(inbox))!], Target);

        inbox.TakeForUpload("http://otro/#1").Should().BeEmpty();
        inbox.Unconfirmed("http://otro/#1").Should().HaveCount(1);
    }

    [Fact]
    public async Task A_file_is_uploaded_once_and_waits_after_a_connection_failure()
    {
        var inbox = Inbox();
        var file = (await Add(inbox))!;
        inbox.TakeForUpload(Target).Should().BeEmpty("no se ha confirmado");
        inbox.Confirm([file], Target);

        inbox.TakeForUpload(Target).Should().HaveCount(1);
        inbox.TakeForUpload(Target).Should().BeEmpty("ya se está subiendo");

        inbox.Release(file.Id);
        inbox.TakeForUpload(Target).Should().BeEmpty("espera a la conexión");
        inbox.Waiting(Target).Should().HaveCount(1);

        inbox.RetryHeld();
        inbox.TakeForUpload(Target).Should().HaveCount(1);
        inbox.Remove(file.Id);
        inbox.Files.Should().BeEmpty();
        Directory.GetDirectories(_root).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, false, SharedFilesStep.Wait)]
    [InlineData(false, true, SharedFilesStep.NoPermission)]
    [InlineData(true, true, SharedFilesStep.Offline)]
    [InlineData(true, false, SharedFilesStep.Ready)]
    public void The_next_step_depends_on_session_and_connection(bool? isAdmin, bool offline, SharedFilesStep expected) =>
        SharedFileInbox.NextStep(isAdmin, offline).Should().Be(expected);
}
