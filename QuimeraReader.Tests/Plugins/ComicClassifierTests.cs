using System.IO.Compression;
using System.Text;
using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;
using QuimeraReader.Plugins.Comics.Metadata;

namespace QuimeraReader.Tests.Plugins;

/// <summary>Tipo de obra y tomo o capítulo, sacados solo del archivo (sin internet).</summary>
public sealed class ComicClassifierTests : IDisposable
{
    private static readonly (int, int)[] Pages = [(1000, 1450), (1000, 1450), (2000, 1450)];
    private static readonly (int, int)[] Strips = [(800, 12000), (800, 9000), (800, 1200)];
    private readonly string _root = ComicTestFiles.TempDir("qr-classify-");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ComicClass Classify(string fields, string file = "x.cbz", int pages = 100, (int, int)[]? sizes = null) =>
        ComicClassifier.Classify(fields.Length == 0 ? null : ComicInfo.Parse($"<ComicInfo>{fields}</ComicInfo>"), file, pages, sizes ?? Pages);

    [Theory]
    [InlineData("<Manga>YesAndRightToLeft</Manga>", ComicKind.Manga)]
    [InlineData("<Genre>Acción, manga</Genre>", ComicKind.Manga)]
    [InlineData("<Genre>Manhwa</Genre><Manga>Yes</Manga>", ComicKind.Manhwa)]      // muchos editores marcan todo como manga
    [InlineData("<Tags>Manhua</Tags>", ComicKind.Manhua)]
    [InlineData("<Publisher>Shueisha</Publisher>", ComicKind.Manga)]
    [InlineData("<Publisher>DC Comics</Publisher>", ComicKind.Comic)]
    [InlineData("<Publisher>Image Comics, Inc.</Publisher>", ComicKind.Comic)]
    [InlineData("<Publisher>D&amp;C Media</Publisher>", ComicKind.Manhwa)]
    [InlineData("<Publisher>VIZ Media</Publisher><Genre>Seinen</Genre>", ComicKind.Manga)] // dos pistas débiles
    [InlineData("<Publisher>VIZ Media</Publisher>", ComicKind.Unknown)]                     // una sola no basta
    [InlineData("<Publisher>Dark Horse Comics</Publisher>", ComicKind.Unknown)]             // publica de todo
    [InlineData("<Publisher>Shueisha</Publisher><Manga>No</Manga>", ComicKind.Unknown)]
    [InlineData("<Series>Algo</Series>", ComicKind.Unknown)]
    public void Kind_FromComicInfo(string fields, ComicKind expected) => Classify(fields).Kind.Should().Be(expected);

    [Theory]
    [InlineData("Berserk v05 (Manga).cbz", ComicKind.Manga)]
    [InlineData("[Manhwa] Solo Leveling c120.cbz", ComicKind.Manhwa)]
    [InlineData("Historia del manga 1.cbz", ComicKind.Unknown)] // parte del título, no una etiqueta
    [InlineData("Invincible #51.cbr", ComicKind.Unknown)]
    public void Kind_FromTheFileName(string file, ComicKind expected) => Classify("", file).Kind.Should().Be(expected);

    [Fact]
    public void TallPages_AreAWebtoon_WithoutGuessingTheCountry()
    {
        var found = Classify("", "Solo Leveling 12.cbz", 40, Strips);

        found.Kind.Should().Be(ComicKind.Unknown);
        found.Categories.Should().Equal("Webtoon");
        found.Unit.Should().Be(SeriesNumberUnit.Chapter);
        ComicClassifier.IsVertical([(1000, 1450), (1000, 1450), (800, 9000)]).Should().BeFalse("una página alta suelta es un desplegable");
        ComicClassifier.IsVertical([]).Should().BeFalse();
    }

    [Fact]
    public void WeakHints_DoNotMakeAMangaOfAVerticalStrip() =>
        Classify("<Publisher>VIZ Media</Publisher><Genre>Seinen</Genre>", sizes: Strips).Kind.Should().Be(ComicKind.Unknown);

    [Fact]
    public void AWesternOrUnknownComic_GetsNoCategory()
    {
        Classify("<Publisher>Marvel</Publisher>").Categories.Should().BeEmpty();
        Classify("", "Mortadelo 12.cbz").Categories.Should().BeEmpty();
    }

    [Theory]
    [InlineData("", "Akira v03.cbz", 180, SeriesNumberUnit.Volume)]
    [InlineData("", "Solo Leveling c120.cbz", 40, SeriesNumberUnit.Chapter)]
    [InlineData("", "Invincible #51.cbr", 24, SeriesNumberUnit.Issue)]
    [InlineData("", "Batman 012.cbz", 24, SeriesNumberUnit.Unspecified)]
    [InlineData("<Series>Naruto</Series><Number>12</Number><Volume>2</Volume><Manga>Yes</Manga>", "x.cbz", 20, SeriesNumberUnit.Chapter)]
    [InlineData("<Series>Naruto</Series><Volume>2</Volume><Manga>Yes</Manga>", "x.cbz", 190, SeriesNumberUnit.Volume)]
    [InlineData("<Series>Naruto</Series><Number>2</Number><Manga>Yes</Manga>", "x.cbz", 190, SeriesNumberUnit.Volume)]
    [InlineData("<Series>Naruto</Series><Number>2</Number><Manga>Yes</Manga>", "x.cbz", 20, SeriesNumberUnit.Chapter)]
    [InlineData("<Series>Naruto</Series><Number>2</Number><Manga>Yes</Manga>", "x.cbz", 100, SeriesNumberUnit.Unspecified)]
    [InlineData("<Series>Naruto</Series><Number>2</Number><Manga>Yes</Manga>", "Naruto v02.cbz", 100, SeriesNumberUnit.Volume)]
    [InlineData("<Series>Batman</Series><Number>5</Number><Volume>2016</Volume><Publisher>DC Comics</Publisher>", "x.cbz", 24, SeriesNumberUnit.Issue)]
    [InlineData("<Series>Saga</Series><Number>3</Number><Format>TPB</Format><Publisher>Image</Publisher>", "x.cbz", 150, SeriesNumberUnit.Volume)]
    public void Unit_IsVolumeIssueOrChapter(string fields, string file, int pages, SeriesNumberUnit expected) =>
        Classify(fields, file, pages).Unit.Should().Be(expected);

    [Theory]
    [InlineData("Naruto v03 c021.cbz", "Naruto", 21d, 3d, SeriesNumberUnit.Chapter)]
    [InlineData("Berserk Vol. 5 Ch. 42.5.cbz", "Berserk", 42.5, 5d, SeriesNumberUnit.Chapter)]
    [InlineData("Bleach Tomo 2 - Capítulo 11.cbz", "Bleach", 11d, 2d, SeriesNumberUnit.Chapter)]
    [InlineData("Tower of God Ep. 15.cbz", "Tower of God", 15d, null, SeriesNumberUnit.Chapter)]
    [InlineData("Berserk Tomo 5.cbr", "Berserk", 5d, null, SeriesNumberUnit.Volume)]
    [InlineData("Batman Vol. 2 #5.cbz", "Batman Vol. 2", 5d, null, SeriesNumberUnit.Issue)]
    [InlineData("Marvel Team-Up 14 - Spider-Man Conoce a Invencible.cbr", "Marvel Team-Up", 14d, null, SeriesNumberUnit.Unspecified)]
    public void FileName_KeepsVolumeAndChapterApart(string file, string series, double number, double? volume, SeriesNumberUnit unit) =>
        ComicFileName.Parse(file).Should().Be(new ComicFileName(series, number, null, null, unit, volume));

    [Fact]
    public async Task Chapters_StayInTheSameSeries_WithDistinctTitles()
    {
        async Task<BookFileMetadata> Read(string name, string fields) => await new ComicBookFormatHandler(_root).ReadMetadataAsync(
            ComicTestFiles.CreateCbz(Path.Combine(_root, name), Enumerable.Range(1, 20).Select(i => $"{i}.png"), $"<ComicInfo><Series>Naruto</Series><Manga>Yes</Manga>{fields}</ComicInfo>"));

        var chapter = await Read("a.cbz", "<Number>12</Number><Volume>2</Volume>");
        var volume2 = await Read("b.cbz", "<Volume>2</Volume>");
        var volume3 = await Read("c.cbz", "<Volume>3</Volume><LanguageISO>es</LanguageISO>");

        new[] { chapter, volume2, volume3 }.Select(m => m.SeriesName).Should().AllBe("Naruto");
        chapter.Title.Should().Be("Naruto Ch. 12");
        chapter.SeriesNumberUnit.Should().Be(SeriesNumberUnit.Chapter);
        // Con el mismo título, el escáner tomaba el segundo por un duplicado del primero y no lo importaba
        volume2.Title.Should().Be("Naruto Vol. 2");
        volume3.Title.Should().Be("Naruto Vol. 3");
        volume3.SeriesVolume.Should().Be(3);
    }

    [Fact]
    public async Task Strips_AreMeasuredFromTheRealArchive()
    {
        var path = Path.Combine(_root, "Torre 7.cbz");
        using (var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
            for (var i = 0; i < 8; i++)
            {
                using var output = zip.CreateEntry($"{i}.png").Open();
                output.Write(PngHeader(800, i is 0 or 7 ? 1100 : 10000)); // portada y créditos con forma de página normal
            }

        var meta = await new ComicBookFormatHandler(_root).ReadMetadataAsync(path);

        meta.Categories.Should().Equal("Webtoon");
        meta.SeriesName.Should().Be("Torre");
        meta.SeriesNumberUnit.Should().Be(SeriesNumberUnit.Chapter);
    }

    [Theory]
    [InlineData("Yes", "Manhwa", ReadingDirection.LeftToRight)]
    [InlineData("YesAndRightToLeft", "Manhwa", ReadingDirection.RightToLeft)]
    [InlineData("Yes", "Drama", ReadingDirection.RightToLeft)]
    public void Manhwa_MarkedAsManga_IsReadLeftToRight(string manga, string genre, ReadingDirection expected) =>
        ComicInfo.Parse($"<ComicInfo><Manga>{manga}</Manga><Genre>{genre}</Genre></ComicInfo>")!.ToMetadata().Direction.Should().Be(expected);

    [Fact]
    public void Samples_SkipCoverAndCredits()
    {
        ComicArchive.SampleIndexes(0).Should().BeEmpty();
        ComicArchive.SampleIndexes(1).Should().Equal(0);
        ComicArchive.SampleIndexes(4).Should().Equal(1, 2);
        ComicArchive.SampleIndexes(200).Should().HaveCount(6).And.StartWith(1).And.EndWith(198).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void ImageSizes_AreReadFromTheHeader()
    {
        ImageSize.Read(ComicTestFiles.TinyPng).Should().Be((1, 1));
        ImageSize.Read(PngHeader(800, 12000)).Should().Be((800, 12000));
        ImageSize.Read([.. "GIF89a"u8, 0x20, 0x03, 0xB0, 0x04]).Should().Be((800, 1200));
        // JPEG: APP0 (se salta) y SOF2 con alto y ancho
        ImageSize.Read([0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 0, 0, 0xFF, 0xC2, 0, 11, 8, 0x2E, 0xE0, 0x03, 0x20, 1, 0, 0, 0]).Should().Be((800, 12000));
        // WebP extendido: ancho-1 y alto-1 en 24 bits
        ImageSize.Read([.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 0x1F, 0x03, 0, 0xDF, 0x2E, 0]).Should().Be((800, 12000));
        ImageSize.Read("no es una imagen, solo texto suelto"u8).Should().BeNull();
        ImageSize.Read([0xFF, 0xD8, 0xFF]).Should().BeNull();
        ImageSize.Read([]).Should().BeNull();
    }

    [Fact]
    public void Query_KnowsTheUnitAndTheVolumeOfAChapter()
    {
        var chapter = new MetadataQuery { Text = "Naruto v03 c021" };
        ComicMetadataProvider.Unit(chapter).Should().Be(SeriesNumberUnit.Chapter);
        ComicMetadataProvider.VolumeNumber(chapter).Should().Be(3);
        ComicMetadataProvider.VolumeNumber(new MetadataQuery { Text = "Naruto c021" }).Should().BeNull("el capítulo 21 no es el tomo 21");
        ComicMetadataProvider.VolumeNumber(new MetadataQuery { Text = "Naruto v21" }).Should().Be(21);
        // Lo que sabe el servidor manda sobre el nombre
        ComicMetadataProvider.Unit(new MetadataQuery { Text = "Naruto 21", SeriesNumber = 21, SeriesNumberUnit = SeriesNumberUnit.Volume }).Should().Be(SeriesNumberUnit.Volume);
    }

    private static byte[] PngHeader(int width, int height)
    {
        var png = ComicTestFiles.TinyPng.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), height);
        return png;
    }
}
