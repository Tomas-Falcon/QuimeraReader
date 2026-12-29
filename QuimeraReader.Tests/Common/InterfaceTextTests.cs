using System.Text.Json;
using System.Text.RegularExpressions;

namespace QuimeraReader.Tests.Common;

/// <summary>
/// Todo lo que ve el usuario sale de es.json: ni texto fijo en los componentes ni claves que no existan.
/// </summary>
public class InterfaceTextTests
{
    // Textos que no se traducen. Añadir aquí solo nombres propios, siglas y ejemplos técnicos.
    private static readonly HashSet<string> Allowed =
    [
        "QuimeraReader", "EPUB", "ISBN:",
        "title=\" (Esc)\"", // nombre de tecla
        "Google Books", "Open Library", "Hardcover", "Goodreads", "StoryGraph",
        "contraseña", // PasswordStrength: lista de contraseñas comunes, no se muestra
    ];

    private static readonly string ClientsDir = Path.Combine(FindRepoRoot(), "QuimeraReader.Clients");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "QuimeraReader.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("No se encontró la raíz del repositorio (QuimeraReader.slnx)");
    }

    private static IEnumerable<(string Name, string Source)> ClientFiles(string pattern) =>
        Directory.EnumerateFiles(ClientsDir, pattern, SearchOption.AllDirectories)
            .Select(path => (Path: path, Name: Path.GetRelativePath(ClientsDir, path).Replace('\\', '/')))
            .Where(f => !Regex.IsMatch(f.Name, "(^|/)(bin|obj)/"))
            .Select(f => (f.Name, File.ReadAllText(f.Path)));

    private static HashSet<string> SpanishKeys() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(ClientsDir, "QuimeraReader.Shared", "wwwroot", "Translations", "es.json")))!.Keys.ToHashSet();

    [Fact]
    public void Components_HaveNoFixedText()
    {
        var found = ClientFiles("*.razor").SelectMany(f => RazorTextScanner.ScanRazor(f.Source).Select(x => (f.Name, x.Line, x.Text)))
            .Concat(ClientFiles("*.razor.cs").SelectMany(f => RazorTextScanner.ScanCode(f.Source).Select(x => (f.Name, x.Line, x.Text))))
            .Where(x => !Allowed.Contains(x.Text))
            .Select(x => $"{x.Name}:{x.Line}: {x.Text}")
            .ToList();

        Assert.True(found.Count == 0, "Textos fijos; pásalos a es.json y en.json:\n" + string.Join("\n", found));
    }

    [Fact]
    public void KeysUsedInCode_ExistInSpanish()
    {
        var keys = SpanishKeys();
        var missing = ClientFiles("*.razor").Concat(ClientFiles("*.cs"))
            .SelectMany(f => MissingKeys(f.Source, keys).Select(k => $"{f.Name}: {k}"))
            .Distinct().ToList();

        Assert.True(missing.Count == 0, "Claves que no existen en es.json:\n" + string.Join("\n", missing));
    }

    private static IEnumerable<string> MissingKeys(string source, HashSet<string> keys)
    {
        // T["Clave"], T[condición ? "A" : "B"], T[$"Prefijo_{x}"], T.Format("Clave", …), T.Count(n, "Clave")
        foreach (Match use in Regex.Matches(source, @"\b(T|[Tt]ranslation|_?[Tt]ranslationService|LocalizationSource|t)\s*(\[|\.Format\(|\.Count\()"))
        {
            var open = use.Index + use.Length - 1;
            var literals = RazorTextScanner.Literals(source, open, RazorTextScanner.Balanced(source, open))
                .Where(l => l.Enclosing.Count == 1 && Regex.IsMatch(l.Text, @"^[A-Z][\w\0]*$"));
            if (use.Value.EndsWith(".Format(")) literals = literals.Take(1);
            foreach (var literal in literals)
            {
                if (Regex.IsMatch(source[open..literal.Start], @"(==|!=|\bis|\bor)\s*$")) continue;
                if (use.Value.EndsWith(".Count("))
                {
                    if (!Exists(literal.Text + "_One", keys) || !Exists(literal.Text + "_Other", keys)) yield return literal.Text + "_One/_Other";
                }
                else if (!Exists(literal.Text, keys)) yield return literal.Text.Replace(RazorTextScanner.Hole, '*');
            }
        }

        // Claves guardadas o devueltas para traducirlas después: "Auth_Error" en cualquier parte del código
        var areas = keys.Where(k => k.Contains('_')).Select(k => k[..k.IndexOf('_')]).ToHashSet();
        foreach (Match m in Regex.Matches(source, @"(?<!\$)""([A-Z][A-Za-z0-9]*)(_[A-Za-z0-9]+)+"""))
        {
            var key = m.Value.Trim('"');
            if (areas.Contains(m.Groups[1].Value) && !keys.Contains(key) && !keys.Contains(key + "_Other")) yield return key;
        }
    }

    private static bool Exists(string key, HashSet<string> keys) =>
        key.Contains(RazorTextScanner.Hole)
            ? keys.Any(k => Regex.IsMatch(k, "^" + string.Join(@"\w+", key.Split(RazorTextScanner.Hole).Select(Regex.Escape)) + "$"))
            : keys.Contains(key);

    [Theory]
    [InlineData("<p>Hola mundo</p>", "Hola mundo")]
    [InlineData("<div>@if (a < b && c > d) { <b>Guardar</b> } else { var x = 1; <i>@x</i> }</div>", "Guardar")]
    [InlineData("<button title=\"Cerrar\"></button>", "title=\"Cerrar\"")]
    [InlineData("<img alt=\"@(x ? \"Portada\" : T[\"A_B\"])\">", "Portada")]
    [InlineData("<input placeholder=\"@T[\"A_B\"]\" aria-label=\"Buscar\" /><p>@T[\"A_B\"]</p>", "aria-label=\"Buscar\"")]
    [InlineData("<EmptyState Message=\"Sin libros\" />", "Message=\"Sin libros\"")]
    [InlineData("@code { void F() { ToastService.ShowError($\"Error: {ex.Message}\"); } }", "Error: …")]
    [InlineData("@code { string _error = \"\"; void F() { _error = \"Falló\"; } }", "Falló")]
    [InlineData("@code { RenderFragment R => __builder => { <p title=\"@T[\"A_B\"]\">Dentro</p> }; }", "Dentro")]
    [InlineData("<p>@b.Series@(b.Volume > 0 ? \" Tomo\" : \"\")</p>", "Tomo")]
    [InlineData("@foreach (var b in l)\n{\n    @if (b.X)\n    {\n        @:Leído\n    }\n}", "Leído")]
    public void Scanner_FindsFixedText(string source, string expected) =>
        RazorTextScanner.ScanRazor(source).Select(f => f.Text).Should().Equal(expected);

    [Theory]
    [InlineData("<p class=\"Big Text\">@T[\"A_B\"] · @b.Title (@b.Year)</p>")]
    [InlineData("@page \"/x\"\n@using A.B\n@* Nota *@\n<!-- Otra nota -->\n<br><p>@(b.Date.ToString(\"dd MMM\"))</p>")]
    [InlineData("<a title=\"@T.Format(\"A_B\", x)\" @onclick=\"() => Go(\"Dos cosas\".Length)\">&nbsp;×</a>")]
    [InlineData("<i class=\"@(x == \"Epub\" ? \"on\" : \"off\")\"></i>")]
    [InlineData("@code { void F() { Logger.LogError(ex, \"No se pudo abrir\"); // Un comentario\n var c = '\"'; ToastService.ShowInfo(T[\"A_B\"]); } }")]
    public void Scanner_IgnoresTranslatedTextAndCode(string source) =>
        RazorTextScanner.ScanRazor(source).Should().BeEmpty();

    [Fact]
    public void MissingKeys_FindsDirectConditionalAndStoredKeys()
    {
        HashSet<string> keys = ["Nav_Home", "Count_Books_One", "Count_Books_Other", "Status_Read"];

        MissingKeys("T[\"Nav_Home\"] T[$\"Status_{x}\"] T.Count(2, \"Count_Books\") var k = \"Nav_Home\";", keys).Should().BeEmpty();
        MissingKeys("T[a ? \"Nav_Home\" : \"Foo\"]", keys).Should().Equal("Foo");
        MissingKeys("T[$\"Theme_{x}\"]", keys).Should().Equal("Theme_*");
        MissingKeys("var k = \"Nav_Gone\";", keys).Should().Equal("Nav_Gone");
    }
}
