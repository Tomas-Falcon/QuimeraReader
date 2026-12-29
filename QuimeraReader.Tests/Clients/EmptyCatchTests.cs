using System.Text.RegularExpressions;

namespace QuimeraReader.Tests.Clients;

/// <summary>Un catch vacío en los clientes borra el rastro de un fallo: se registra o se explica (adr/0004).</summary>
public class EmptyCatchTests
{
    /// <summary>Pendientes de limpiar. No añadir archivos.</summary>
    private static readonly string[] Allowed = ["ReaderPlayer.razor"];

    private static readonly Regex EmptyCatch = new(
        @"\bcatch\b\s*(?:\([^{}]*?\)\s*)?(?:when\s*\([^{}]*\)\s*)?\{(?<body>(?:\s|//[^\n]*|/\*.*?\*/)*)\}", RegexOptions.Singleline);

    private static IEnumerable<int> FindUnexplained(string source) => EmptyCatch.Matches(source)
        .Where(m => !m.Groups["body"].Value.Any(char.IsLetter))
        .Select(m => source.AsSpan(0, m.Index).Count('\n') + 1);

    [Theory]
    [InlineData("try { A(); } catch { }", true)]
    [InlineData("try { A(); }\ncatch (Exception)\n{\n}", true)]
    [InlineData("try { A(); } catch (Exception ex) when (ex is IOException or JsonException) { }", true)]
    [InlineData("try { A(); } catch { // \n }", true)]
    [InlineData("try { A(); } catch { /* ya cerrado */ }", false)]
    [InlineData("try { A(); } catch (Exception ex) { ClientLog.Swallowed(ex, \"A\"); }", false)]
    [InlineData("try { A(); } catch { return null; }", false)]
    public void Detects_OnlyUnexplainedEmptyCatches(string source, bool expected) =>
        FindUnexplained(source).Any().Should().Be(expected);

    [Fact]
    public void Clients_HaveNoEmptyCatches()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "QuimeraReader.slnx"))) root = root.Parent;
        root.Should().NotBeNull("los tests se ejecutan dentro del repositorio");

        var clients = Path.Combine(root!.FullName, "QuimeraReader.Clients");
        var sep = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateFiles(clients, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs") || f.EndsWith(".razor"))
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"))
            .ToList();
        files.Should().NotBeEmpty();

        files.Where(f => !Allowed.Contains(Path.GetFileName(f)))
            .SelectMany(f => FindUnexplained(File.ReadAllText(f)).Select(line => $"{Path.GetRelativePath(root.FullName, f)}:{line}"))
            .Should().BeEmpty("cada excepción se registra con ClientLog.Swallowed o lleva una línea que explique por qué se ignora");
    }
}
