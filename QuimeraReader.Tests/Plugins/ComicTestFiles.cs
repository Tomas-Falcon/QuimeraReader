using System.IO.Compression;
using System.Text;

namespace QuimeraReader.Tests.Plugins;

/// <summary>CBZ de prueba: un zip con "páginas" (bytes distintos por página) y, si se pide, ComicInfo.xml.</summary>
internal static class ComicTestFiles
{
    // PNG de 1×1 válido: suficiente para que cualquier visor o decodificador lo acepte
    public static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    /// <summary>Contenido reconocible de una página: el PNG seguido de su nombre.</summary>
    public static byte[] PageBytes(string name) => TinyPng.Concat(Encoding.UTF8.GetBytes(name)).ToArray();

    public static string CreateCbz(string path, IEnumerable<string> entries, string? comicInfoXml = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var name in entries)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
            using var output = entry.Open();
            var bytes = PageBytes(name);
            output.Write(bytes);
        }
        if (comicInfoXml != null)
        {
            var info = zip.CreateEntry("ComicInfo.xml");
            using var output = new StreamWriter(info.Open(), new UTF8Encoding(false));
            output.Write(comicInfoXml);
        }
        return path;
    }

    public const string MangaComicInfo = """
        <?xml version="1.0" encoding="utf-8"?>
        <ComicInfo xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
          <Title>El despertar</Title>
          <Series>Akira</Series>
          <Number>3</Number>
          <Summary>Neo-Tokio, 2019.</Summary>
          <Writer>Katsuhiro Otomo</Writer>
          <Penciller>Katsuhiro Otomo</Penciller>
          <Colorist>Steve Oliff</Colorist>
          <Genre>Ciencia ficción, Acción</Genre>
          <LanguageISO>es</LanguageISO>
          <GTIN>978-84-1112-233-4</GTIN>
          <Manga>YesAndRightToLeft</Manga>
        </ComicInfo>
        """;

    public static string TempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
