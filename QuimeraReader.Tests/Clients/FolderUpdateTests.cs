using System.Formats.Tar;
using System.IO.Compression;
using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Clients;

public sealed class FolderUpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("qr-update-").FullName;
    private string Source => Path.Combine(_root, "new");
    private string Target => Path.Combine(_root, "app");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void Put(string folder, string file, string text)
    {
        var path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string file) => File.ReadAllText(Path.Combine(Target, file));

    [Fact]
    public void Replaces_the_app_and_leaves_other_files_alone()
    {
        Put(Target, "app.dll", "vieja");
        Put(Target, "wwwroot/app.css", "viejo");
        Put(Target, "fotos/vacaciones.jpg", "del usuario");
        Put(Source, "app.dll", "nueva");
        Put(Source, "wwwroot/app.css", "nuevo");
        Put(Source, "es/textos.dll", "añadido");

        FolderUpdate.Apply(Source, Target).Should().BeTrue();

        Read("app.dll").Should().Be("nueva");
        Read("wwwroot/app.css").Should().Be("nuevo");
        Read("es/textos.dll").Should().Be("añadido");
        Read("fotos/vacaciones.jpg").Should().Be("del usuario");
        Directory.EnumerateFileSystemEntries(Target).Should().HaveCount(4, "no queda la copia de seguridad");
    }

    [Fact]
    public void A_failure_halfway_leaves_the_installed_version_as_it_was()
    {
        Put(Target, "a.dll", "vieja");
        Put(Target, "c.dll/ocupado.txt", "una carpeta donde va un archivo");
        Put(Source, "a.dll", "nueva");
        Put(Source, "b.dll", "nueva");
        Put(Source, "c.dll", "nueva");

        FolderUpdate.Apply(Source, Target).Should().BeFalse();

        Read("a.dll").Should().Be("vieja");
        File.Exists(Path.Combine(Target, "b.dll")).Should().BeFalse();
        Read("c.dll/ocupado.txt").Should().Be("una carpeta donde va un archivo");
        Directory.EnumerateFileSystemEntries(Target).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("paquete.zip")]
    [InlineData("paquete.tar.gz")]
    public void Extracts_both_package_kinds(string name)
    {
        Put(Source, "wwwroot/app.css", "nuevo");
        var package = Path.Combine(_root, name);
        if (name.EndsWith(".zip")) ZipFile.CreateFromDirectory(Source, package);
        else
        {
            using var gzip = new GZipStream(File.Create(package), CompressionLevel.Fastest);
            TarFile.CreateFromDirectory(Source, gzip, includeBaseDirectory: false);
        }
        Put(Target, "resto.txt", "de un intento anterior");

        FolderUpdate.Extract(package, Target);

        Read("wwwroot/app.css").Should().Be("nuevo");
        File.Exists(Path.Combine(Target, "resto.txt")).Should().BeFalse();
    }

    [Fact]
    public void A_normal_start_is_not_an_update() => FolderUpdate.RunIfRequested([]).Should().BeFalse();

    [Fact]
    public void An_update_over_a_folder_without_the_app_does_nothing()
    {
        Put(Target, "documento.txt", "del usuario");
        FolderUpdate.RunIfRequested([FolderUpdate.Argument, Target, "0"]).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(Target).Should().ContainSingle();
    }
}
