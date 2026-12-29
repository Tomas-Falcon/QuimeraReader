using FluentAssertions;
using QuimeraReader.Shared.Components.Reader;

namespace QuimeraReader.Tests.Common;

public class AudioTextMatcherTests
{
    private static SyncSegment Seg(string text, double start, int track = 1, int? spine = null) =>
        new() { Text = text, Start = start, End = start + 5, TrackNumber = track, SpineIndex = spine };

    [Fact]
    public void Normalize_IgnoresAccentsCaseAndPunctuation() =>
        AudioTextMatcher.Normalize("¡Él, también!").Should().Be("eltambien");

    [Fact]
    public void FindBest_PrefersTheChapterBeingRead()
    {
        var segments = new List<SyncSegment>
        {
            Seg("Cerró la puerta y se marchó.", 10, spine: 2),
            Seg("Otra frase cualquiera del libro.", 20, spine: 3),
            Seg("Cerró la puerta y se marchó.", 30, spine: 7),
        };
        AudioTextMatcher.FindBest(segments, "Cerró la puerta y se marchó", spineIndex: 7).Should().BeSameAs(segments[2]);
    }

    [Fact]
    public void FindBest_HintCountsAllParts_NotOnlySecondsOfOnePart()
    {
        // La parte 2 vuelve a empezar en 0: por segundos, el final del libro parecía el principio
        var segments = new List<SyncSegment> { Seg("Dijo que volvería mañana.", 0, 1) };
        for (int i = 1; i < 50; i++) segments.Add(Seg($"Relleno número {i} de la primera parte", i * 100, 1));
        for (int i = 0; i < 49; i++) segments.Add(Seg($"Relleno número {i} de la segunda parte", i, 2));
        segments.Add(Seg("Dijo que volvería mañana.", 50, 2));
        AudioTextMatcher.FindBest(segments, "Dijo que volvería mañana", 99).Should().BeSameAs(segments[^1]);
    }

    [Fact]
    public void WithPageOpening_StepsBackToThePhraseThatContainsTheFirstWords()
    {
        var segments = new List<SyncSegment>
        {
            Seg("Nadie lo esperaba cuando llegó la noche", 0),
            Seg("y todos se fueron a dormir muy temprano.", 5),
        };
        AudioTextMatcher.WithPageOpening(segments, segments[1], "cuando llegó la noche y todos se fueron a dormir muy temprano.")
            .Should().BeSameAs(segments[0]);
    }

    [Fact]
    public void FindNear_TakesTheFirstMatchFromThePage_AndStaysInTheTrack()
    {
        var segments = new List<SyncSegment>
        {
            Seg("el control del barco", 0), Seg("uno", 5), Seg("dos", 10), Seg("perdió el control otra vez", 15), Seg("control", 0, 2),
        };
        AudioTextMatcher.FindNear(segments, "control", segments[2]).Should().BeSameAs(segments[3]);
        AudioTextMatcher.FindNear(segments, "inexistente", segments[2]).Should().BeNull();
    }
}
