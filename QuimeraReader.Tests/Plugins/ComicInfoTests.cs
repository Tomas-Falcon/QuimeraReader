using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;

namespace QuimeraReader.Tests.Plugins;

public class ComicInfoTests
{
    [Fact]
    public void WithoutTitle_UsesSeriesAndNumber()
    {
        var meta = ComicInfo.Parse("<ComicInfo><Series>Watchmen</Series><Number>4</Number></ComicInfo>")!.ToMetadata();

        meta.Title.Should().Be("Watchmen #4");
        meta.SeriesName.Should().Be("Watchmen");
        meta.SeriesVolume.Should().Be(4);
    }

    [Fact]
    public void Volume_IsUsed_WhenNumberIsNotNumeric()
    {
        var meta = ComicInfo.Parse("<ComicInfo><Series>One Piece</Series><Number>Especial</Number><Volume>12</Volume></ComicInfo>")!.ToMetadata();

        meta.SeriesVolume.Should().Be(12);
    }

    [Fact]
    public void DecimalNumbers_AreKept()
    {
        ComicInfo.Parse("<ComicInfo><Series>X</Series><Number>3.5</Number></ComicInfo>")!.ToMetadata().SeriesVolume.Should().Be(3.5);
    }

    [Theory]
    [InlineData("YesAndRightToLeft", ReadingDirection.RightToLeft, true)]
    [InlineData("Yes", ReadingDirection.RightToLeft, true)]
    [InlineData("No", ReadingDirection.LeftToRight, false)]
    [InlineData("Unknown", ReadingDirection.LeftToRight, false)]
    public void Manga_SetsDirectionAndCategory(string manga, ReadingDirection direction, bool mangaCategory)
    {
        var meta = ComicInfo.Parse($"<ComicInfo><Manga>{manga}</Manga></ComicInfo>")!.ToMetadata();

        meta.Direction.Should().Be(direction);
        meta.Categories.Contains("Manga").Should().Be(mangaCategory);
    }

    [Theory]
    [InlineData("<Format>Webtoon</Format>", true)]
    [InlineData("<Format>Digital Webtoon</Format>", true)]
    [InlineData("<Genre>Romance, Webtoon</Genre>", true)]
    [InlineData("<Format>TPB</Format>", false)]
    [InlineData("", false)]
    public void Webtoon_IsDetectedFromFormatOrGenre(string fields, bool expected) =>
        ComicInfo.Parse($"<ComicInfo>{fields}</ComicInfo>")!.IsWebtoon.Should().Be(expected);

    [Fact]
    public void Creators_AreSplitAndDeduplicated_WriterFirst()
    {
        var meta = ComicInfo.Parse("""
            <ComicInfo>
              <Penciller>Dave Gibbons</Penciller>
              <Writer>Alan Moore; Dave Gibbons</Writer>
              <Letterer>  </Letterer>
            </ComicInfo>
            """)!.ToMetadata();

        meta.Authors.Should().Equal("Alan Moore", "Dave Gibbons");
    }

    [Theory]
    [InlineData("9788411122334", "9788411122334")]
    [InlineData("84-1112-233-X", null)] // ISBN-10 con X: no es un GTIN válido de 10 dígitos
    [InlineData("123", null)]
    public void Gtin_BecomesIsbn_OnlyWhenItLooksLikeOne(string gtin, string? isbn)
    {
        var meta = ComicInfo.Parse($"<ComicInfo><GTIN>{gtin}</GTIN></ComicInfo>")!.ToMetadata();

        if (isbn == null) meta.Isbns.Should().BeEmpty();
        else meta.Isbns.Should().Equal(isbn);
    }

    [Fact]
    public void InvalidXml_IsIgnored() => ComicInfo.Parse("<ComicInfo><Title>sin cerrar").Should().BeNull();

    [Fact]
    public void Dtd_IsNotProcessed()
    {
        // Sin DTD no hay entidades externas (XXE): el documento se rechaza en vez de resolverlas
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE ComicInfo [ <!ENTITY xxe SYSTEM "file:///etc/passwd"> ]>
            <ComicInfo><Title>&xxe;</Title></ComicInfo>
            """;

        ComicInfo.Parse(xml).Should().BeNull();
    }

    [Fact]
    public void ElementNames_AreCaseInsensitive()
    {
        ComicInfo.Parse("<ComicInfo><title>Minúsculas</title></ComicInfo>")!.Title.Should().Be("Minúsculas");
    }
}
