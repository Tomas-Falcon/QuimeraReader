using QuimeraReader.Plugins;
using QuimeraReader.Plugins.Comics.Metadata;
using Xunit.Abstractions;

namespace QuimeraReader.Tests.Plugins;

/// <summary>
/// Contra Comic Vine de verdad: solo corre con QUIMERA_COMICVINE_KEY y una lista de archivos en
/// QUIMERA_COMICVINE_FILES (separados por "|"). Sirve para revisar a mano cómo se emparejan los archivos reales.
/// </summary>
public class ComicVineLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task MatchesRealFiles()
    {
        var key = Environment.GetEnvironmentVariable("QUIMERA_COMICVINE_KEY");
        var files = Environment.GetEnvironmentVariable("QUIMERA_COMICVINE_FILES");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(files)) return;

        var provider = new ComicVineProvider();
        foreach (var file in files.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var results = await provider.SearchAsync(new MetadataQuery
            {
                Text = Path.GetFileNameWithoutExtension(file),
                FileName = file,
                Settings = new Dictionary<string, string> { [ComicVineProvider.ApiKeySetting] = key },
            });
            var r = results.FirstOrDefault();
            output.WriteLine(r == null
                ? $"{file} => (nada)"
                : $"{file} => {r.Title} | {string.Join(", ", r.Authors)} | {r.Universe} | {r.SourceUrl} | {r.Description?[..Math.Min(70, r.Description.Length)]}");
        }
    }
}
