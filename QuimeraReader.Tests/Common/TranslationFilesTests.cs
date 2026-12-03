using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuimeraReader.Tests.Common;

/// <summary>
/// Los archivos de traducción del cliente deben tener exactamente las mismas claves:
/// una clave que falta en un idioma aparece en pantalla en español (o como nombre de clave).
/// </summary>
public class TranslationFilesTests
{
    private static readonly string TranslationsDir = Path.Combine(
        FindRepoRoot(), "QuimeraReader.Clients", "QuimeraReader.Shared", "wwwroot", "Translations");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "QuimeraReader.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("No se encontró la raíz del repositorio (QuimeraReader.slnx)");
    }

    private static Dictionary<string, string> Load(string lang)
    {
        var json = File.ReadAllText(Path.Combine(TranslationsDir, $"{lang}.json"));
        return JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
    }

    public static IEnumerable<object[]> OtherLanguages() =>
        Directory.GetFiles(TranslationsDir, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(l => l != "es")
            .Select(l => new object[] { l! });

    [Theory]
    [MemberData(nameof(OtherLanguages))]
    public void Language_HasSameKeysAsSpanish(string lang)
    {
        var es = Load("es").Keys.ToHashSet();
        var other = Load(lang).Keys.ToHashSet();

        es.Except(other).Should().BeEmpty($"{lang}.json debe traducir todas las claves de es.json");
        other.Except(es).Should().BeEmpty($"{lang}.json no debe tener claves que no estén en es.json");
    }

    [Theory]
    [MemberData(nameof(OtherLanguages))]
    public void Language_KeepsTheSameFormatPlaceholders(string lang)
    {
        var es = Load("es");
        var other = Load(lang);
        var placeholder = new Regex(@"\{\d+\}");

        foreach (var (key, value) in es)
        {
            if (!other.TryGetValue(key, out var translated)) continue;
            var expected = placeholder.Matches(value).Select(m => m.Value).Distinct().OrderBy(x => x);
            var actual = placeholder.Matches(translated).Select(m => m.Value).Distinct().OrderBy(x => x);
            actual.Should().Equal(expected, $"'{key}' en {lang}.json debe usar los mismos marcadores que en es.json");
        }
    }

    [Fact]
    public void PluralKeys_ComeInPairs()
    {
        var keys = Load("es").Keys.ToHashSet();
        foreach (var one in keys.Where(k => k.EndsWith("_One")))
            keys.Should().Contain(one[..^"_One".Length] + "_Other");
    }
}
