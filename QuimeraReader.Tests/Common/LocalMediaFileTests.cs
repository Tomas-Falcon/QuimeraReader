using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Common;

public class LocalMediaFileTests
{
    private const long Length = 90_088_820;

    [Fact]
    public void ParseRange_OpenEnded_ReachesEndOfFileWithoutChunkLimit()
    {
        // Antes se recortaba a 2 MB y el WebView de Android, que aplica él mismo el Range, se quedaba sin datos
        var range = LocalMediaFile.ParseRange("bytes=2097152-", Length);

        range.Should().NotBeNull();
        range!.Satisfiable.Should().BeTrue();
        range.Start.Should().Be(2_097_152);
        range.End.Should().Be(Length - 1);
        range.Length.Should().Be(Length - 2_097_152);
        range.ContentRange(Length).Should().Be($"bytes 2097152-{Length - 1}/{Length}");
    }

    [Fact]
    public void ParseRange_WithMaxChunk_LimitsLength()
    {
        var range = LocalMediaFile.ParseRange("bytes=100-", Length, maxChunk: 1000);

        range!.Start.Should().Be(100);
        range.End.Should().Be(1099);
    }

    [Theory]
    [InlineData("bytes=0-99", 0, 99)]
    [InlineData("bytes=10-", 10, 999)]
    [InlineData("bytes=-100", 900, 999)]
    [InlineData("bytes=-5000", 0, 999)]
    [InlineData("bytes=500-99999", 500, 999)]
    [InlineData("BYTES= 5 - 9 ", 5, 9)]
    public void ParseRange_ValidSingleRanges(string header, long start, long end)
    {
        var range = LocalMediaFile.ParseRange(header, 1000);

        range.Should().NotBeNull();
        range!.Satisfiable.Should().BeTrue();
        range.Start.Should().Be(start);
        range.End.Should().Be(end);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("items=0-1")]
    [InlineData("bytes=0-1,5-9")]
    [InlineData("bytes=abc-")]
    [InlineData("bytes=9-5")]
    [InlineData("bytes=-0")]
    public void ParseRange_InvalidHeader_ReturnsNullForFullResponse(string? header)
    {
        LocalMediaFile.ParseRange(header, 1000).Should().BeNull();
    }

    [Fact]
    public void ParseRange_StartBeyondLength_IsNotSatisfiable()
    {
        var range = LocalMediaFile.ParseRange("bytes=1000-", 1000);

        range!.Satisfiable.Should().BeFalse();
        range.ContentRange(1000).Should().Be("bytes */1000");
    }

    [Theory]
    [InlineData("bytes 0-2097151/90088820", 0, 2_097_151, 90_088_820L)]
    [InlineData("bytes 50331648-93413059/93413060", 50_331_648, 93_413_059, 93_413_060L)]
    [InlineData("bytes 10-19/*", 10, 19, null)]
    public void ParseContentRange_ReadsServedRange(string header, long start, long end, long? total)
    {
        var info = LocalMediaFile.ParseContentRange(header);

        info.Should().NotBeNull();
        info!.Start.Should().Be(start);
        info.End.Should().Be(end);
        info.Total.Should().Be(total);
        info.Length.Should().Be(end - start + 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bytes */1000")]
    [InlineData("bytes 20-10/1000")]
    [InlineData("bytes 0-999/999")]
    [InlineData("items 0-1/2")]
    public void ParseContentRange_Invalid_ReturnsNull(string? header)
    {
        LocalMediaFile.ParseContentRange(header).Should().BeNull();
    }

    [Theory]
    [InlineData("audio_15.mp3", "audio/mpeg")]
    [InlineData("libro.EPUB", "application/epub+zip")]
    [InlineData("cover.jpg", "image/jpeg")]
    [InlineData("track.m4b", "audio/mp4")]
    public void ContentType_ByExtension(string name, string expected)
    {
        LocalMediaFile.ContentType(name).Should().Be(expected);
    }
}
