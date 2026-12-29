using System.IO.Compression;
using QuimeraReader.Domain.Entities;
using QuimeraReader.Infrastructure.Services;

namespace QuimeraReader.Tests.Api;

public class MediaPackagerServiceTests
{
    [Fact]
    public async Task Package_IsBuiltInATempFile_ThatDisappearsWhenClosed()
    {
        var audio = Path.Combine(Path.GetTempPath(), $"qr-pack-{Guid.NewGuid():N}.mp3");
        await File.WriteAllTextAsync(audio, "audio");
        try
        {
            var book = new Book { Title = "Libro" };
            book.AudioTracks.Add(new BookAudioTrack { FilePath = audio, TrackNumber = 1 });

            var stream = await new MediaPackagerService().CreateAudiobookPackageAsync(book);
            var path = stream.Should().BeOfType<FileStream>().Subject.Name;
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(Path.GetFileName(audio), "manifest.json");
                using var reader = new StreamReader(zip.GetEntry(Path.GetFileName(audio))!.Open());
                (await reader.ReadToEndAsync()).Should().Be("audio");
            }
            File.Exists(path).Should().BeFalse();
        }
        finally { File.Delete(audio); }
    }
}
