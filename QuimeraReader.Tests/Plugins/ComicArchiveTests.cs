using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace QuimeraReader.Tests.Plugins;

public sealed class ComicArchiveTests : IDisposable
{
    private readonly string _dir = ComicTestFiles.TempDir("qr-comics-");
    private string Cache => Path.Combine(_dir, "cache");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string ReadPage(IPageSource source, int index, out string contentType)
    {
        var (content, type) = source.OpenPage(index);
        using (content)
        {
            contentType = type;
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray()[ComicTestFiles.TinyPng.Length..]);
        }
    }

    [Fact]
    public void Pages_AreTheImagesInNaturalOrder_WithoutHiddenOrMacFiles()
    {
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "a.cbz"),
            ["p10.jpg", "p2.png", "p1.webp", "notas.txt", "__MACOSX/._p1.webp", ".thumbs/p1.jpg", "cap2/01.jpg", "cap1/01.jpg"]);

        using var archive = ComicArchive.Open(path, Cache);

        archive.PageNames.Should().Equal("cap1/01.jpg", "cap2/01.jpg", "p1.webp", "p2.png", "p10.jpg");
        ReadPage(archive, 3, out var type).Should().Be("p2.png");
        type.Should().Be("image/png");
        ReadPage(archive, 2, out type).Should().Be("p1.webp");
        type.Should().Be("image/webp");
    }

    [Fact]
    public void OpenPage_OutOfRange_Throws()
    {
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "a.cbz"), ["1.jpg"]);
        using var archive = ComicArchive.Open(path, Cache);

        var act = () => archive.OpenPage(1);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Metadata_ComesFromComicInfo_WithFirstPageAsCover()
    {
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "akira-03.cbz"), ["002.jpg", "001.jpg", "003.jpg"], ComicTestFiles.MangaComicInfo);
        var handler = new ComicBookFormatHandler(Cache);

        var meta = await handler.ReadMetadataAsync(path);

        meta.Title.Should().Be("El despertar");
        meta.Authors.Should().Equal("Katsuhiro Otomo", "Steve Oliff");
        meta.SeriesName.Should().Be("Akira");
        meta.SeriesVolume.Should().Be(3);
        meta.Description.Should().Be("Neo-Tokio, 2019.");
        meta.Categories.Should().Equal("Ciencia ficción", "Acción", "Manga");
        meta.Isbns.Should().Equal("9788411122334");
        meta.Language.Should().Be("es");
        meta.Direction.Should().Be(ReadingDirection.RightToLeft);
        meta.PageCount.Should().Be(3);
        meta.CoverImage.Should().Equal(ComicTestFiles.PageBytes("001.jpg"));
    }

    [Fact]
    public async Task Metadata_WithoutComicInfo_OnlyHasPagesAndCover()
    {
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "suelto.cbz"), ["b.jpg", "a.jpg"]);

        var meta = await new ComicBookFormatHandler(Cache).ReadMetadataAsync(path);

        meta.Title.Should().BeNull("el escáner usa entonces el nombre del archivo");
        meta.Authors.Should().BeEmpty();
        meta.Direction.Should().Be(ReadingDirection.LeftToRight);
        meta.PageCount.Should().Be(2);
        meta.CoverImage.Should().Equal(ComicTestFiles.PageBytes("a.jpg"));
    }

    [Fact]
    public async Task Cover_CanBeAnotherPage_WhenComicInfoMarksIt()
    {
        const string xml = """
            <ComicInfo><Pages><Page Image="0" Type="Credits" /><Page Image="1" Type="FrontCover" /></Pages></ComicInfo>
            """;
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "c.cbz"), ["0.jpg", "1.jpg"], xml);

        var meta = await new ComicBookFormatHandler(Cache).ReadMetadataAsync(path);

        meta.CoverImage.Should().Equal(ComicTestFiles.PageBytes("1.jpg"));
    }

    [Fact]
    public async Task ArchiveWithoutImages_IsRejected()
    {
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "vacio.cbz"), ["leeme.txt"]);

        var act = () => new ComicBookFormatHandler(Cache).ReadMetadataAsync(path);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public void FileThatIsNotAnArchive_Throws()
    {
        var path = Path.Combine(_dir, "roto.cbz");
        File.WriteAllText(path, "esto no es un zip");

        var act = () => new ComicBookFormatHandler(Cache).OpenPages(path);

        act.Should().Throw<Exception>();
    }

    [Fact]
    public void TypeIsDetectedByContent_NotByExtension()
    {
        // Muchos .cbr son en realidad zips renombrados
        var path = ComicTestFiles.CreateCbz(Path.Combine(_dir, "renombrado.cbr"), ["1.jpg", "2.jpg"]);

        using var pages = new ComicBookFormatHandler(Cache).OpenPages(path);

        pages.PageCount.Should().Be(2);
    }

    [Fact]
    public void Direction_IsReadFromComicInfo()
    {
        var manga = ComicTestFiles.CreateCbz(Path.Combine(_dir, "m.cbz"), ["1.jpg"], ComicTestFiles.MangaComicInfo);
        var western = ComicTestFiles.CreateCbz(Path.Combine(_dir, "w.cbz"), ["1.jpg"], "<ComicInfo><Manga>No</Manga></ComicInfo>");
        var handler = new ComicBookFormatHandler(Cache);

        using (var pages = handler.OpenPages(manga)) pages.Direction.Should().Be(ReadingDirection.RightToLeft);
        using (var pages = handler.OpenPages(western)) pages.Direction.Should().Be(ReadingDirection.LeftToRight);
    }

    [Fact]
    public void Flow_IsContinuous_ForWebtoons_AndUnspecifiedOtherwise()
    {
        var webtoon = ComicTestFiles.CreateCbz(Path.Combine(_dir, "wt.cbz"), ["1.jpg"], "<ComicInfo><Format>Webtoon</Format></ComicInfo>");
        var plain = ComicTestFiles.CreateCbz(Path.Combine(_dir, "p.cbz"), ["1.jpg"]);
        var handler = new ComicBookFormatHandler(Cache);

        using (var pages = handler.OpenPages(webtoon)) pages.Flow.Should().Be(PageFlow.Continuous);
        using (var pages = handler.OpenPages(plain)) pages.Flow.Should().Be(PageFlow.Unspecified);
    }

    [Fact]
    public async Task SolidArchive_Cb7_IsExtractedOnceToTheCache_AndServesEveryPage()
    {
        // Un 7z es sólido: leer una página suelta obliga a descomprimir lo anterior, así que se extrae una vez
        var path = Path.Combine(_dir, "solido.cb7");
        var source = Path.Combine(_dir, "src");
        Directory.CreateDirectory(source);
        foreach (var name in new[] { "01.jpg", "02.jpg", "03.jpg" })
            await File.WriteAllBytesAsync(Path.Combine(source, name), ComicTestFiles.PageBytes(name));
        await File.WriteAllTextAsync(Path.Combine(source, "ComicInfo.xml"), ComicTestFiles.MangaComicInfo);
        try
        {
            using var output = File.Create(path);
            using var writer = WriterFactory.OpenWriter(output, ArchiveType.SevenZip, new WriterOptions(CompressionType.LZMA));
            writer.WriteAll(source, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // Esta versión de SharpCompress no escribe 7z: se prueba con CBZ el resto del comportamiento
            return;
        }

        var handler = new ComicBookFormatHandler(Cache);
        var meta = await handler.ReadMetadataAsync(path);
        meta.Title.Should().Be("El despertar");
        meta.CoverImage.Should().Equal(ComicTestFiles.PageBytes("01.jpg"));
        Directory.Exists(Cache).Should().BeFalse("importar no deja una copia completa en la caché");

        using var pages = handler.OpenPages(path);
        ReadPage(pages, 2, out _).Should().Be("03.jpg");
        ReadPage(pages, 0, out _).Should().Be("01.jpg");
        pages.Direction.Should().Be(ReadingDirection.RightToLeft);

        // Solo un archivo sólido deja su copia descomprimida (una sola, aunque se lean varias páginas)
        bool solid;
        using (var raw = SharpCompress.Archives.ArchiveFactory.OpenArchive(path, new SharpCompress.Readers.ReaderOptions())) solid = raw.IsSolid;
        if (solid) Directory.GetDirectories(Cache).Should().ContainSingle();
        else Directory.Exists(Cache).Should().BeFalse();
    }

    [Fact]
    public void PruneCache_DeletesOnlyOldCopies()
    {
        var old = Directory.CreateDirectory(Path.Combine(Cache, "viejo")).FullName;
        var recent = Directory.CreateDirectory(Path.Combine(Cache, "nuevo")).FullName;
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow - ComicArchive.CacheLifetime - TimeSpan.FromDays(1));

        ComicArchive.PruneCache(Cache);

        Directory.Exists(old).Should().BeFalse();
        Directory.Exists(recent).Should().BeTrue();
    }

    [Theory]
    [InlineData("p1.jpg", true)]
    [InlineData("dir/p1.JPEG", true)]
    [InlineData("p1.avif", true)]
    [InlineData("ComicInfo.xml", false)]
    [InlineData("__MACOSX/p1.jpg", false)]
    [InlineData(".hidden/p1.jpg", false)]
    [InlineData("._p1.jpg", false)]
    [InlineData("p1.psd", false)]
    public void IsPage(string entry, bool expected) => ComicArchive.IsPage(entry).Should().Be(expected);
}
