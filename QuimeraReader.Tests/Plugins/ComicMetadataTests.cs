using System.Net;
using System.Text;
using FluentAssertions;
using QuimeraReader.Domain.Interfaces;
using QuimeraReader.Infrastructure.Providers;
using QuimeraReader.Infrastructure.Services;
using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics;
using QuimeraReader.Plugins.Comics.Metadata;

namespace QuimeraReader.Tests.Plugins;

/// <summary>Búsqueda de metadatos del plugin de cómics: nombre de archivo, parecido de títulos y proveedores (sin red).</summary>
public sealed class ComicMetadataTests
{
    [Theory]
    [InlineData("Invencible #14-19.cbr", "Invencible", 14d, 19d, null)]
    [InlineData("Invincible #101.cbr", "Invincible", 101d, null, null)]
    [InlineData("Batman 012 (2016) (Digital).cbz", "Batman", 12d, null, 2016)]
    [InlineData("Akira v03.cbz", "Akira", 3d, null, null)]
    [InlineData("Berserk Tomo 5.cbr", "Berserk", 5d, null, null)]
    [InlineData("One Piece - Chapter 1050.cbz", "One Piece", 1050d, null, null)]
    [InlineData("[Grupo] Solo_Leveling c120.cbz", "Solo Leveling", 120d, null, null)]
    public void FileName_IsParsed(string file, string series, double? number, double? end, int? year)
    {
        var parsed = ComicFileName.Parse(file);
        parsed.Should().NotBeNull();
        parsed!.Series.Should().Be(series);
        parsed.Number.Should().Be(number);
        parsed.NumberEnd.Should().Be(end);
        parsed.Year.Should().Be(year);
    }

    [Fact]
    public void FileName_WithoutNumber_KeepsTheSeries()
    {
        var parsed = ComicFileName.Parse("Invincible Especial Navidad.cbr");
        parsed!.Number.Should().BeNull();
        parsed.Series.Should().Be("Invincible Especial Navidad");
        ComicFileName.Parse("  ").Should().BeNull();
    }

    [Fact]
    public void Similarity_FoldsAccentsAndArticles()
    {
        ComicText.Similarity("Ataque a los Titanes", "Ataque a los titanes").Should().Be(1);
        ComicText.Similarity("The Walking Dead", "Walking Dead").Should().BeGreaterThanOrEqualTo(ComicText.MinTitleSimilarity);
        ComicText.Similarity("Invincible", "Invincible Iron Man").Should().BeLessThan(ComicText.MinTitleSimilarity);
        ComicText.KindFromOrigin("KR").Should().Be("Manhwa");
        ComicText.KindFromOrigin("JP").Should().Be("Manga");
    }

    [Fact]
    public void Target_PrefersSeriesThenTextThenFileName()
    {
        ComicMetadataProvider.Target(new MetadataQuery { Text = "x", SeriesName = "Akira", SeriesNumber = 2 }).Should().Be(("Akira", 2d));
        ComicMetadataProvider.Target(new MetadataQuery { Text = "Berserk Tomo 5" }).Should().Be(("Berserk", 5d));
    }

    [Fact]
    public async Task AniList_MapsAndFiltersBySimilarity()
    {
        var http = Fake(_ => Json("""
            {"data":{"Page":{"media":[
              {"title":{"english":"Berserk","romaji":"Berserk"},"countryOfOrigin":"JP","genres":["Action"],
               "description":"Guts <br>swordsman","averageScore":90,"stats":{"scoreDistribution":[{"amount":10},{"amount":5}]},
               "coverImage":{"extraLarge":"http://img/b.jpg"},
               "staff":{"edges":[{"role":"Story & Art","node":{"name":{"full":"Kentarou Miura"}}},{"role":"Translator","node":{"name":{"full":"Nobody"}}}]}},
              {"title":{"english":"Berserk of Gluttony"},"staff":{"edges":[]}}
            ]}}}
            """));
        var results = await new AniListProvider(http).SearchAsync(new MetadataQuery { Text = "Berserk Tomo 5", Interactive = true });

        results.Should().ContainSingle();
        var r = results[0];
        r.Title.Should().Be("Berserk");
        r.Authors.Should().Equal("Kentarou Miura");
        r.Categories.Should().Equal("Manga", "Action");
        r.SeriesNumber.Should().Be(5);
        r.Rating.Should().Be(4.5);
        r.RatingsCount.Should().Be(15);
        r.CoverImageUrl.Should().Be("https://img/b.jpg");
    }

    [Fact]
    public async Task MangaDex_UsesTheVolumeCoverAndOnlyMetadataEndpoints()
    {
        var urls = new List<string>();
        var http = Fake(req =>
        {
            var url = req.RequestUri!.ToString();
            urls.Add(url);
            if (url.Contains("/manga?")) return Json("""
                {"data":[{"id":"m1","attributes":{"title":{"en":"Akira"},"altTitles":[],"originalLanguage":"ja",
                  "description":{"en":"Neo Tokyo\n---\nlinks"},"tags":[]},
                  "relationships":[{"type":"author","attributes":{"name":"Otomo Katsuhiro"}},{"type":"cover_art","attributes":{"fileName":"c1.jpg"}}]}]}
                """);
            if (url.Contains("/cover?")) return Json("""{"data":[{"attributes":{"fileName":"vol3.jpg"}}]}""");
            if (url.Contains("/statistics/")) return Json("""{"statistics":{"m1":{"rating":{"average":8.6,"distribution":{"1":1,"10":3}}}}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var results = await new MangaDexProvider(http).SearchAsync(new MetadataQuery { Text = "Akira v03.cbz", Categories = ["Manga"], Interactive = true });

        results.Should().ContainSingle();
        results[0].CoverImageUrl.Should().Be("https://uploads.mangadex.org/covers/m1/vol3.jpg");
        results[0].Description.Should().Be("Neo Tokyo");
        results[0].Rating.Should().Be(4.3);
        results[0].RatingsCount.Should().Be(4);
        urls.Should().NotContain(u => u.Contains("/chapter") || u.Contains("at-home"));

        // Al importar, sin portada: la del archivo es la de la edición que tienes
        var imported = await new MangaDexProvider(http).SearchAsync(new MetadataQuery { Text = "Akira v03.cbz", Categories = ["Manga"] });
        imported.Should().ContainSingle().Which.CoverImageUrl.Should().BeNull();
        imported[0].Description.Should().Be("Neo Tokyo");
    }

    [Fact]
    public async Task AsianCatalogs_DoNotAutoApply_ToAnUnknownWesternComic()
    {
        // "Invincible" (Image Comics) sin ComicInfo ni autor: AniList tiene un manhwa con el mismo título
        var called = false;
        var http = Fake(_ => { called = true; return Json("""{"data":{"Page":{"media":[{"title":{"english":"Invincible"}}]}}}"""); });
        var auto = new MetadataQuery { Text = "Invincible #101", FileName = "Invincible #101.cbr" };

        (await new AniListProvider(http).SearchAsync(auto)).Should().BeEmpty();
        (await new MangaDexProvider(http).SearchAsync(auto)).Should().BeEmpty();
        called.Should().BeFalse();

        ComicMetadataProvider.MayMatchAsianCatalog(auto with { Interactive = true }).Should().BeTrue();
        ComicMetadataProvider.MayMatchAsianCatalog(auto with { Authors = ["Robert Kirkman"] }).Should().BeTrue();
        ComicMetadataProvider.MayMatchAsianCatalog(auto with { Categories = ["Acción", "manhwa"] }).Should().BeTrue();
    }

    [Fact]
    public async Task ComicVine_WithoutKey_DoesNotSearch()
    {
        var called = false;
        var http = Fake(_ => { called = true; return Json("{}"); });
        var results = await new ComicVineProvider(http, new ComicVineLimiter(delay: (_, _) => Task.CompletedTask)).SearchAsync(new MetadataQuery { Text = "Invencible #14-19.cbr" });
        results.Should().BeEmpty();
        called.Should().BeFalse();
    }

    [Fact]
    public async Task PluginAdapter_PassesOnlyItsOwnSettings_AndRejectsOtherAuthors()
    {
        var fake = new FakeProvider([
            new MetadataResult { Title = "Invincible", Authors = ["Someone Else"], CoverImageUrl = "https://x/1.jpg" },
            new MetadataResult { Title = "Invincible", Authors = ["Robert Kirkman"], SeriesName = "Invincible", CoverImageUrl = "https://x/2.jpg" },
        ]);
        var adapter = new PluginMetadataProvider(fake, new PluginMetadataContext("Invencible #14-19", "Invencible", 14, "Invencible #14-19.cbr"));
        var all = new Dictionary<string, string>
        {
            [PluginMetadataProvider.SettingKey(fake.Id, "ApiKey")] = "mine",
            [PluginMetadataProvider.SettingKey("other.provider", "ApiKey")] = "theirs",
            ["GoogleBooksApiKey"] = "core",
        };

        var metadata = await adapter.GetMetadataAsync("Invencible #14-19", settings: all, authorHint: "Robert Kirkman");

        metadata!.CoverImageUri.Should().Be("https://x/2.jpg");
        metadata.SeriesName.Should().BeNull("la saga del archivo manda");
        metadata.Source.Should().Be("Fake");
        fake.LastQuery!.Settings.Should().Equal(new Dictionary<string, string> { ["ApiKey"] = "mine" });
        fake.LastQuery.SeriesName.Should().Be("Invencible");
        fake.LastQuery.SeriesNumber.Should().Be(14);
    }

    [Theory]
    [InlineData("Collects Invincible #9-13. Introduction by Tom Brevoort.", 5, true)]
    [InlineData("Translates Invincible #97-102.", 20, true)]
    [InlineData("Recopila Invencible #5 y 6.", 5, false)]
    [InlineData("Mark Grayson es como cualquier chico de su edad.", 1, false)]
    [InlineData(null, 3, false)]
    public void ComicVine_RecognisesCollectionsOfOtherIssues(string? description, double number, bool other) =>
        ComicVineProvider.CollectsOtherIssues(description, number).Should().Be(other);

    [Theory]
    [InlineData("Akira v03", "issue 903")]   // el tomo 3, no el número 3 de la serie periódica
    [InlineData("Akira #3", "issue 803")]
    [InlineData("Akira c003", null)]         // Comic Vine no tiene capítulos: el "3" sería otra cosa
    public async Task ComicVine_DoesNotMixVolumesIssuesAndChapters(string text, string? description)
    {
        var http = Fake(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/search/")) return Json("""{"status_code":1,"results":[{"id":80,"name":"Akira","count_of_issues":38},{"id":90,"name":"Akira","count_of_issues":6}]}""");
            if (url.Contains("filter=volume:80")) return Json("""{"status_code":1,"number_of_total_results":1,"results":[{"issue_number":"3","name":"Number 41","api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-803/"}]}""");
            if (url.Contains("filter=volume:90")) return Json("""{"status_code":1,"number_of_total_results":1,"results":[{"issue_number":"3","name":"Volume 3","api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-903/"}]}""");
            var id = url.Split("/issue/4000-")[1].Split('/')[0];
            return Json("{\"status_code\":1,\"results\":{\"name\":\"x\",\"description\":\"issue " + id + "\"}}");
        });
        var results = await new ComicVineProvider(http, new ComicVineLimiter(delay: (_, _) => Task.CompletedTask)).SearchAsync(new MetadataQuery
        {
            Text = text, Settings = new Dictionary<string, string> { [ComicVineProvider.ApiKeySetting] = "k" },
        });

        results.Select(r => r.Description).Should().Equal(description == null ? [] : [description]);
    }

    [Fact]
    public async Task ComicVine_OnImport_NeverAppliesTheSeriesDataToAnIssueItCouldNotFind()
    {
        // La serie existe pero no ese número: al importar no se aplica la descripción de la serie entera
        var http = Fake(req => Json(req.RequestUri!.AbsolutePath.Contains("/search/")
            ? """{"status_code":1,"results":[{"id":1,"name":"Invencible","count_of_issues":24,"deck":"The Invincible series translated into Spanish.","site_detail_url":"https://comicvine.gamespot.com/invencible/4050-1/"}]}"""
            : """{"status_code":1,"results":[]}"""));
        var provider = new ComicVineProvider(http, new ComicVineLimiter(delay: (_, _) => Task.CompletedTask));
        var query = new MetadataQuery { Text = "Invencible #51", Settings = new Dictionary<string, string> { [ComicVineProvider.ApiKeySetting] = "k" } };

        (await provider.SearchAsync(query)).Should().BeEmpty();
        (await provider.SearchAsync(query with { Interactive = true })).Should().ContainSingle("en el buscador el usuario elige");
    }

    // Comic Vine como lo devuelve para la edición española de Invincible (Aleta) y la original (Image)
    private static HttpClient InvencibleComicVine() => Fake(req =>
    {
        var url = req.RequestUri!.ToString();
        if (url.Contains("/search/") && url.Contains("Marvel"))
            return Json("""{"status_code":1,"results":[ {"id":2576,"name":"Marvel Team-Up","count_of_issues":150,"publisher":{"name":"Marvel"}}, {"id":18024,"name":"Marvel Team-Up","count_of_issues":25,"publisher":{"name":"Marvel"}}]}""");
        if (url.Contains("/search/"))
            return Json("""{"status_code":1,"results":[{"id":48532,"name":"Invencible","count_of_issues":20,"publisher":{"name":"Aleta Ediciones"}, "deck":"The Invincible series translated into Spanish.", "description":"<p>Spanish language collected editions of <a data-ref-id=\"4050-17993\" href=\"/invincible/4050-17993/\">Invincible</a>.</p>"}]}""");
        if (url.Contains("/volume/4050-17993/"))
            return Json("""{"status_code":1,"results":{"id":17993,"name":"Invincible","publisher":{"name":"Image"}}}""");
        if (url.Contains("filter=volume:48532"))
            return Json("""{"status_code":1,"number_of_total_results":2,"results":[ {"issue_number":"1","name":"Cosas de Casa","description":"Mark Grayson es como cualquier chico.","api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-1/"}, {"issue_number":"5","name":"Auténticos Desconocidos","description":"Collects Invincible #9-13.","api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-5/"}]}""");
        if (url.Contains("filter=volume:17993"))
            return Json("""{"status_code":1,"number_of_total_results":2,"results":[ {"issue_number":"5","name":null,"api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-105/"}, {"issue_number":"51","name":null,"api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-151/"}]}""");
        if (url.Contains("filter=volume:2576"))
            return Json("""{"status_code":1,"number_of_total_results":1,"results":[ {"issue_number":"14","name":"Mayhem is... The Men-Fish!","description":"Spider-Man and Namor.","api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-714/"}]}""");
        if (url.Contains("filter=volume:18024"))
            return Json("""{"status_code":1,"number_of_total_results":1,"results":[ {"issue_number":"14","name":"Spider-Man Meets Invincible","api_detail_url":"https://comicvine.gamespot.com/api/issue/4000-814/"}]}""");
        var id = url.Split("/issue/4000-")[1].Split('/')[0];
        var (name, writer) = id switch
        {
            "5" => ("Auténticos Desconocidos", "Robert Kirkman"),
            "105" => ("", "Robert Kirkman"),
            "151" => ("", "Robert Kirkman"),
            "714" => ("Mayhem is... The Men-Fish!", "Len Wein"),
            _ => ("Spider-Man Meets Invincible", "Robert Kirkman"),
        };
        return Json("{\"status_code\":1,\"results\":{\"name\":\"" + name + "\",\"description\":\"issue " + id + "\",\"person_credits\":[{\"name\":\"" + writer + "\",\"role\":\"writer\"}],\"site_detail_url\":\"https://comicvine.gamespot.com/x/4000-" + id + "/\"}}");
    });

    [Theory]
    [InlineData("Invencible #9-13.cbr", "issue 5", "Image")]   // el tomo de Aleta que recopila exactamente #9-13
    [InlineData("Invencible #5-6.cbr", "issue 105", "Image")]  // ningún tomo lo dice: el #5 de la original
    [InlineData("Invencible #51.cbr", "issue 151", "Image")]   // número suelto: la original, que la búsqueda no encuentra
    [InlineData("Marvel Team-Up 14 - Spider-Man Conoce a Invencible.cbr", "issue 814", "Marvel")] // la que comparte el título
    public async Task ComicVine_PicksTheRightIssueOfTranslationsAndRepeatedSeries(string file, string description, string universe)
    {
        var provider = new ComicVineProvider(InvencibleComicVine(), new ComicVineLimiter(delay: (_, _) => Task.CompletedTask));

        var results = await provider.SearchAsync(new MetadataQuery
        {
            Text = Path.GetFileNameWithoutExtension(file), FileName = file,
            Settings = new Dictionary<string, string> { [ComicVineProvider.ApiKeySetting] = "k" },
        });

        var result = results.Should().ContainSingle().Subject;
        result.Description.Should().Be(description);
        result.Universe.Should().Be(universe, "el universo es el de la historia, no el de quien la traduce");
        result.Authors.Should().Equal("Robert Kirkman");
    }

    [Theory]
    [InlineData("Collects Invincible #7 &amp; 8.", 7, 8)]
    [InlineData("Collects Invincible #54-59 & The Astounding Wolf-Man #11.", 54, 59)]
    [InlineData("Translates Invincible #70 and Invincible Returns.", 70, 70)]
    public void ComicVine_ReadsTheRangeAnEditionCollects(string text, double start, double end) =>
        ComicVineProvider.CollectedRange(System.Net.WebUtility.HtmlDecode(text)).Should().Be((start, end));

    [Theory]
    [InlineData("Collects Invincible #9-13. Introduction by Tom Brevoort.", "Mark meets Allen.", "Mark meets Allen.")]
    [InlineData("Mark Grayson es como cualquier chico.", "Mark meets Allen.", "Mark Grayson es como cualquier chico.")]
    [InlineData("Collects Invincible #9-13.", null, "Collects Invincible #9-13.")]
    [InlineData(null, "Mark meets Allen.", "Mark meets Allen.")]
    public void ComicVine_ReplacesACollectsOnlyNoteWithARealSynopsis(string? text, string? fallback, string expected) =>
        ComicVineProvider.OnlyCollectsNote(text, fallback).Should().Be(expected);

    [Fact]
    public void ComicVine_FindsTheOriginalOfATranslation()
    {
        ComicVineProvider.OriginalOf("""<p>Spanish language collected editions of <a data-ref-id="4050-17993" href="/invincible/4050-17993/">Invincible</a></p>""", null)
            .Should().Be(17993);
        ComicVineProvider.OriginalOf("""<p>Peter meets <a data-ref-id="4050-2127" href="/x/">Namor</a>.</p>""", null)
            .Should().BeNull("un enlace cualquiera no hace de una serie una traducción");
    }

    [Fact]
    public void Registry_UsesPluginProvidersForComics_AndCoreForEpub()
    {
        var core = new List<IMetadataProvider> { new CoreProvider() };
        var registry = new BookFormatRegistry([new ComicBookFormatHandler()], [new FakeProvider([])]);
        var ctx = new PluginMetadataContext("t", null, null, null);

        registry.ProvidersFor("/x/a.cbr", ctx, core).Select(p => p.ProviderName).Should().Equal("Fake");
        registry.ProvidersFor("/x/a.epub", ctx, core).Select(p => p.ProviderName).Should().Equal("Core");
    }

    [Fact]
    public async Task Handler_TakesSeriesAndNumberFromTheOriginalFileName()
    {
        var dir = ComicTestFiles.TempDir("qr-comic-name-");
        try
        {
            var path = Path.Combine(dir, "upload.tmp.cbz");
            ComicTestFiles.CreateCbz(path, ["001.png", "002.png"]);
            var metadata = await new ComicBookFormatHandler().ReadMetadataAsync(path, "Invencible #14-19.cbz");
            metadata.SeriesName.Should().Be("Invencible");
            metadata.SeriesVolume.Should().Be(14);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static HttpClient Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new Handler(respond));

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakeProvider(IReadOnlyList<MetadataResult> results) : IBookMetadataProvider
    {
        public MetadataQuery? LastQuery { get; private set; }
        public string Id => "test.fake";
        public string Name => "Fake";
        public IReadOnlyCollection<string> FormatIds => ["comic"];
        public IReadOnlyList<PluginSetting> Settings => [new PluginSetting("ApiKey", new PluginText("Key"), Secret: true)];

        public Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            return Task.FromResult(results);
        }
    }

    private sealed class CoreProvider : IMetadataProvider
    {
        public string ProviderName => "Core";
        public Task<BookMetadata?> GetMetadataAsync(string query, IEnumerable<string>? isbns = null, Dictionary<string, string>? settings = null, string? authorHint = null) =>
            Task.FromResult<BookMetadata?>(null);
        public Task<List<CoverCandidate>> SearchCoversAsync(string title, string? author, Dictionary<string, string>? settings = null) =>
            Task.FromResult(new List<CoverCandidate>());
    }
}

public sealed class LibraryFileIndexTests
{
    [Fact]
    public void BuildFileIndex_IncludesPluginExtensions_WhenGiven()
    {
        var dir = ComicTestFiles.TempDir("qr-audit-ext-");
        try
        {
            foreach (var name in new[] { "a.epub", "b.cbr", "c.jpg", "d.txt" }) File.WriteAllText(Path.Combine(dir, name), "x");
            QuimeraReader.Infrastructure.Services.LibraryFileAudit.BuildFileIndex([dir]).Keys
                .Should().BeEquivalentTo("a.epub", "c.jpg");
            QuimeraReader.Infrastructure.Services.LibraryFileAudit.BuildFileIndex([dir], bookExtensions: [".epub", ".cbr"]).Keys
                .Should().BeEquivalentTo("a.epub", "b.cbr", "c.jpg");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}

/// <summary>Universo → serie → números: lo que el plugin saca del archivo y el núcleo aplica tal cual.</summary>
public sealed class ComicSeriesTests
{
    [Fact]
    public void ComicInfo_GivesSeriesNumberRangeAndUniverse()
    {
        var meta = ComicInfo.Parse("""
            <ComicInfo><Series>Flash</Series><Number>14-19</Number><Publisher>DC Comics</Publisher><Imprint>DC Black Label</Imprint></ComicInfo>
            """)!.ToMetadata();
        meta.SeriesName.Should().Be("Flash");
        meta.SeriesVolume.Should().Be(14);
        meta.SeriesVolumeEnd.Should().Be(19);
        meta.Universe.Should().Be("DC");
        meta.Publisher.Should().Be("DC Comics");
    }

    [Theory]
    [InlineData("<Series>Batman</Series><Number>12</Number><Volume>2016</Volume>", "Batman (2016)", 12d)]   // otra etapa, otra serie
    [InlineData("<Series>Batman</Series><Number>12</Number><Volume>3</Volume>", "Batman Vol. 3", 12d)]
    [InlineData("<Series>Batman</Series><Number>12</Number><Volume>1</Volume>", "Batman", 12d)]
    [InlineData("<Series>Berserk</Series><Volume>5</Volume>", "Berserk", 5d)]                              // manga: el tomo
    [InlineData("<AlternateSeries>Crisis on Infinite Earths</AlternateSeries><Number>2</Number>", "Crisis on Infinite Earths", 2d)]
    public void ComicInfo_SeriesName(string fields, string series, double number)
    {
        var meta = ComicInfo.Parse($"<ComicInfo>{fields}</ComicInfo>")!.ToMetadata();
        meta.SeriesName.Should().Be(series);
        meta.SeriesVolume.Should().Be(number);
    }

    [Theory]
    [InlineData("DC Comics", "DC")]
    [InlineData("Marvel Comics", "Marvel")]
    [InlineData("Image Comics, Inc.", "Image")]
    [InlineData("Dark Horse Comics", "Dark Horse")]
    [InlineData("Shueisha", "Shueisha")]
    public void Universe_FromPublisher(string publisher, string universe) =>
        ComicText.UniverseName(publisher).Should().Be(universe);

    [Fact]
    public void Universe_FallsBackToImprintThenSeriesGroup()
    {
        ComicInfo.Parse("<ComicInfo><Series>X</Series><Imprint>Vertigo</Imprint></ComicInfo>")!.Universe.Should().Be("Vertigo");
        ComicInfo.Parse("<ComicInfo><Series>X</Series><SeriesGroup>Batman Family</SeriesGroup></ComicInfo>")!.Universe.Should().Be("Batman Family");
    }

    [Theory]
    [InlineData("Marvel Team-Up 14 - Spider-Man Conoce a Invencible.cbr", "Marvel Team-Up", 14d, null)]
    [InlineData("Invencible #1-2.cbr", "Invencible", 1d, 2d)]
    [InlineData("Saga Vol. 3.cbz", "Saga", 3d, null)]
    [InlineData("Naruto Cap 12.cbz", "Naruto", 12d, null)]
    [InlineData("Solo Leveling c012.cbz", "Solo Leveling", 12d, null)]
    [InlineData("Berserk Tomo 4.cbr", "Berserk", 4d, null)]
    [InlineData("Flash - Earth-X 3.cbz", "Flash - Earth-X", 3d, null)]
    public void FileName_MoreForms(string file, string series, double number, double? end)
    {
        var parsed = ComicFileName.Parse(file)!;
        parsed.Series.Should().Be(series);
        parsed.Number.Should().Be(number);
        parsed.NumberEnd.Should().Be(end);
    }

    [Fact]
    public void FileName_Numbers_SortNumerically()
    {
        var files = new[] { "Invencible #14-19.cbr", "Invencible #5-6.cbr", "Invencible #1-2.cbr", "Invencible #101.cbr", "Invencible #20-24.cbr" };
        files.OrderBy(f => ComicFileName.Parse(f)!.Number).Should()
            .Equal("Invencible #1-2.cbr", "Invencible #5-6.cbr", "Invencible #14-19.cbr", "Invencible #20-24.cbr", "Invencible #101.cbr");
    }

    [Fact]
    public async Task Handler_FileNameGivesTheIssueRange()
    {
        var dir = ComicTestFiles.TempDir("qr-comic-range-");
        try
        {
            var path = Path.Combine(dir, "x.cbz");
            ComicTestFiles.CreateCbz(path, ["001.png"]);
            var meta = await new ComicBookFormatHandler().ReadMetadataAsync(path, "Invencible #14-19.cbz");
            meta.SeriesVolume.Should().Be(14);
            meta.SeriesVolumeEnd.Should().Be(19);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
