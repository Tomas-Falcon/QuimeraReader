using QuimeraReader.Clients.Common;
using static QuimeraReader.Clients.Common.AudioPlaybackRules;

namespace QuimeraReader.Tests.Common;

public class AudioPlaybackRulesTests
{
    // ---------- Variantes ----------

    [Theory]
    [InlineData("Project2_voice.mp3", "project2", true)]
    [InlineData("Project2_mix.mp3", "project2", true)]
    [InlineData("Project2 (alt).m4b", "project2", true)]
    [InlineData("Libro - version 2.mp3", "libro version 2", false)]
    [InlineData("Libro_track1.mp3", "libro track1", false)]
    [InlineData("mix.mp3", "mix", false)]
    [InlineData("Chapter_Remix.mp3", "chapter remix", false)]
    public void SplitVariantName_StripsOnlyVariantSuffixes(string fileName, string expectedBase, bool expectedSuffix)
    {
        var (baseName, hasSuffix) = SplitVariantName(fileName);

        baseName.Should().Be(expectedBase);
        hasSuffix.Should().Be(expectedSuffix);
    }

    [Fact]
    public void GroupTracks_VoiceAndMixOfSameAudio_AreOneGroup()
    {
        var groups = GroupTracks(new[]
        {
            new TrackInfo(1, "Project2_voice.mp3", 3600),
            new TrackInfo(2, "Project2_mix.mp3", 3602),
        });

        groups.Should().ContainSingle();
        groups[0].Primary.Should().Be(1);
        groups[0].Members.Should().Equal(1, 2);
    }

    [Fact]
    public void GroupTracks_UnknownDurations_GroupsByNameOnly()
    {
        var groups = GroupTracks(new[]
        {
            new TrackInfo(1, "Project2_voice.mp3", null),
            new TrackInfo(2, "Project2_mix.mp3", null),
        });

        groups.Should().ContainSingle();
    }

    [Fact]
    public void GroupTracks_SameNameButVeryDifferentDuration_AreSeparateParts()
    {
        var groups = GroupTracks(new[]
        {
            new TrackInfo(1, "Project2_voice.mp3", 3600),
            new TrackInfo(2, "Project2_mix.mp3", 1200),
        });

        groups.Should().HaveCount(2);
    }

    [Fact]
    public void GroupTracks_ConsecutiveParts_AreNotVariants()
    {
        var groups = GroupTracks(new[]
        {
            new TrackInfo(1, "Libro_parte1.mp3", 3600),
            new TrackInfo(2, "Libro_parte2.mp3", 3600),
            new TrackInfo(3, "", null),
            new TrackInfo(4, null, null),
        });

        groups.Select(g => g.Primary).Should().Equal(1, 2, 3, 4);
        groups.Should().OnlyContain(g => !g.HasVariants);
    }

    [Fact]
    public void GroupTracks_SameBaseWithoutAnySuffix_AreNotVariants()
    {
        // Dos archivos con el mismo nombre (p. ej. subidos dos veces) no son variantes si ninguno lo indica
        var groups = GroupTracks(new[]
        {
            new TrackInfo(1, "Libro.mp3", 3600),
            new TrackInfo(2, "Libro.mp3", 3600),
        });

        groups.Should().HaveCount(2);
    }

    [Fact]
    public void GroupTracks_PartsWithVariants_KeepPartOrder()
    {
        var groups = GroupTracks(new[]
        {
            new TrackInfo(1, "Parte1_voice.mp3", 100),
            new TrackInfo(2, "Parte2_voice.mp3", 200),
            new TrackInfo(3, "Parte1_mix.mp3", 101),
            new TrackInfo(4, "Parte2_mix.mp3", 199),
        });

        groups.Should().HaveCount(2);
        groups[0].Members.Should().Equal(1, 3);
        groups[1].Members.Should().Equal(2, 4);
    }

    // ---------- Marca "Seguir escuchando aquí" frente a la última posición ----------

    private static readonly DateTime MarkerAt = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ListenMarker_NewerThanLastRead_IsApplied()
    {
        ShouldApplyListenMarker(MarkerAt, 18.86, 1, MarkerAt.AddMinutes(-5), 46.02, 1).Should().BeTrue();
    }

    [Fact]
    public void ListenMarker_OlderAndAudioMovedSince_IsStale()
    {
        // Caso de la auditoría: la marca (18,86 s) es anterior a lo último guardado (46,02 s)
        ShouldApplyListenMarker(MarkerAt, 18.86, 1, MarkerAt.AddHours(1), 46.02, 1).Should().BeFalse();
    }

    [Fact]
    public void ListenMarker_OlderButAudioStillAtMarker_IsApplied()
    {
        // Después de fijarla solo se pasaron páginas: la posición de audio sigue siendo la de la marca
        ShouldApplyListenMarker(MarkerAt, 18.86, 1, MarkerAt.AddHours(1), 18.86, 1).Should().BeTrue();
    }

    [Fact]
    public void ListenMarker_OlderAndOtherTrack_IsStale()
    {
        ShouldApplyListenMarker(MarkerAt, 18.86, 1, MarkerAt.AddHours(1), 18.86, 2).Should().BeFalse();
    }

    [Fact]
    public void ListenMarker_WithoutLastRead_IsApplied()
    {
        ShouldApplyListenMarker(MarkerAt, 18.86, 1, null, null, null).Should().BeTrue();
    }

    // ---------- Guardar página sin rebobinar el audio ----------

    [Theory]
    [InlineData(false, false, true, true)]   // el usuario pasó de página con el audio parado
    [InlineData(false, false, false, false)] // salto programático (sincronizar EPUB con el audio): no rebobina
    [InlineData(true, false, true, false)]   // sonando: manda el audio
    [InlineData(false, true, true, false)]   // hay marca de escucha: manda la marca
    public void ShouldDeriveAudioFromPage_OnlyAfterUserPageMove(bool playing, bool marker, bool userMoved, bool expected)
    {
        ShouldDeriveAudioFromPage(playing, marker, userMoved).Should().Be(expected);
    }
}
