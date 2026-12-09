using QuimeraReader.Shared.Components.Reader;

namespace QuimeraReader.Tests.Common;

public class PageReaderModelTests
{
    [Theory]
    [InlineData("page:1", 0)]
    [InlineData("page:42", 41)]
    [InlineData("page:0", null)]
    [InlineData("page:-3", null)]
    [InlineData("page:x", null)]
    [InlineData("epubcfi(/6/4!/4/2/1:0)", null)]
    [InlineData(null, null)]
    public void Parse(string? location, int? expected) => PageLocation.Parse(location).Should().Be(expected);

    [Fact]
    public void Format_RoundTrips() => PageLocation.Parse(PageLocation.Format(9)).Should().Be(9);

    [Fact]
    public void Resolve_PrefersTheSavedPage_AndStaysInsideTheBook()
    {
        PageLocation.Resolve("page:5", 90, 20).Should().Be(4);
        PageLocation.Resolve("page:99", null, 20).Should().Be(19);
    }

    [Fact]
    public void Resolve_FallsBackToThePercentage_ThenToTheStart()
    {
        PageLocation.Resolve(null, 50, 20).Should().Be(9);
        PageLocation.Resolve("epubcfi(/6/2)", 100, 20).Should().Be(19);
        PageLocation.Resolve(null, null, 20).Should().Be(0);
        PageLocation.Resolve(null, null, 0).Should().Be(0);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(20)]
    [InlineData(183)]
    public void Resolve_FromPercentage_IsTheInverseOfPercentage(int count)
    {
        // Sin "page:N" (p. ej. progreso de otra versión) se vuelve a la última página leída, ni una más ni una menos
        for (var last = 0; last < count; last++)
            PageLocation.Resolve(null, PageLocation.Percentage(last, count), count).Should().Be(last);
    }

    [Fact]
    public void Percentage_ReachesOneHundred_OnTheLastPage()
    {
        PageLocation.Percentage(19, 20).Should().Be(100);
        PageLocation.Percentage(0, 20).Should().Be(5);
        PageLocation.Percentage(0, 0).Should().Be(0);
    }

    private static int[][] Pages(IReadOnlyList<Spread> spreads) => spreads.Select(s => s.Pages.ToArray()).ToArray();

    [Fact]
    public void SinglePage_IsOnePagePerSpread()
    {
        Pages(SpreadLayout.Build(3, doublePage: false)).Should().BeEquivalentTo(new[] { new[] { 0 }, new[] { 1 }, new[] { 2 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public void DoublePage_KeepsTheCoverAlone_AndPairsTheRest()
    {
        Pages(SpreadLayout.Build(6, doublePage: true)).Should().BeEquivalentTo(
            new[] { new[] { 0 }, new[] { 1, 2 }, new[] { 3, 4 }, new[] { 5 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public void DoublePage_ShowsWidePagesAlone()
    {
        // La 3 es una doble página escaneada: va sola y la 2 no se empareja con ella
        Pages(SpreadLayout.Build(7, doublePage: true, new HashSet<int> { 3 })).Should().BeEquivalentTo(
            new[] { new[] { 0 }, new[] { 1, 2 }, new[] { 3 }, new[] { 4, 5 }, new[] { 6 } }, o => o.WithStrictOrdering());
        Pages(SpreadLayout.Build(5, doublePage: true, new HashSet<int> { 2 })).Should().BeEquivalentTo(
            new[] { new[] { 0 }, new[] { 1 }, new[] { 2 }, new[] { 3, 4 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public void IndexOf_FindsTheSpreadOfAPage()
    {
        var spreads = SpreadLayout.Build(6, doublePage: true);
        SpreadLayout.IndexOf(spreads, 4).Should().Be(2);
        SpreadLayout.IndexOf(spreads, 0).Should().Be(0);
        SpreadLayout.IndexOf(spreads, 50).Should().Be(3);
    }

    [Theory]
    [InlineData(1280, 800, true)]
    [InlineData(800, 1280, false)]  // tableta en vertical
    [InlineData(390, 844, false)]   // teléfono
    [InlineData(844, 390, false)]   // teléfono apaisado: demasiado estrecho para dos páginas
    public void Auto_DoublePage_OnlyOnWideLandscapeScreens(double w, double h, bool expected) =>
        SpreadLayout.ShouldUseDoublePage(w, h).Should().Be(expected);

    [Theory]
    [InlineData(0.9, false, 1)]
    [InlineData(0.1, false, -1)]
    [InlineData(0.9, true, -1)]  // manga: el borde derecho vuelve atrás
    [InlineData(0.1, true, 1)]   // manga: el borde izquierdo avanza
    [InlineData(0.5, false, 0)]  // centro: controles
    [InlineData(0.5, true, 0)]
    public void Tap(double x, bool rtl, int expected) => PageGestures.Tap(x, rtl).Should().Be(expected);

    [Theory]
    [InlineData(-120, false, 1)]
    [InlineData(120, false, -1)]
    [InlineData(120, true, 1)]
    [InlineData(-120, true, -1)]
    public void Swipe(double dx, bool rtl, int expected) => PageGestures.Swipe(dx, rtl).Should().Be(expected);

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, -1)]
    [InlineData(true, true, -1)]
    [InlineData(false, true, 1)]
    public void Arrow(bool right, bool rtl, int expected) => PageGestures.Arrow(right, rtl).Should().Be(expected);

    [Theory]
    [InlineData("paged", "continuous", "cascade", ReadingMode.Paged)]      // lo que eligió para este libro gana
    [InlineData(null, "continuous", "paged", ReadingMode.Cascade)]         // si no, lo que dice el archivo (webtoon)
    [InlineData(null, "paged", "cascade", ReadingMode.Paged)]
    [InlineData(null, null, "cascade", ReadingMode.Cascade)]               // si el archivo no dice nada, su última elección
    [InlineData(null, null, null, ReadingMode.Paged)]                      // y si no, página a página
    [InlineData("rara", null, "otra", ReadingMode.Paged)]
    public void ReadingMode_Resolve(string? book, string? file, string? last, ReadingMode expected) =>
        ReadingModes.Resolve(book, file, last).Should().Be(expected);

    [Fact]
    public void ReadingMode_KeysRoundTrip()
    {
        ReadingModes.FromKey(ReadingModes.ToKey(ReadingMode.Cascade)).Should().Be(ReadingMode.Cascade);
        ReadingModes.FromKey(ReadingModes.ToKey(ReadingMode.Paged)).Should().Be(ReadingMode.Paged);
    }

    [Theory]
    [InlineData(800, 6000, true)]   // tira de webtoon
    [InlineData(800, 1200, false)]  // página de cómic
    [InlineData(1600, 1200, false)] // doble página
    [InlineData(0, 1200, false)]
    public void TallPage(double width, double height, bool expected) => ReadingModes.IsTallPage(width, height).Should().Be(expected);
}
