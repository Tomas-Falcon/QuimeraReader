using System.Text;
using System.Text.RegularExpressions;

namespace QuimeraReader.Tests.Common;

/// <summary>
/// Lector mínimo de .razor y C#: separa el marcado del código para encontrar textos fijos que ve el usuario.
/// No valida la sintaxis; supone archivos que compilan.
/// </summary>
internal sealed class RazorTextScanner
{
    internal sealed record Finding(int Line, string Text);

    /// <summary>Literal de C#. Los huecos de una cadena interpolada quedan como <see cref="Hole"/>.</summary>
    internal sealed record Literal(string Text, int Start, int End, IReadOnlyList<string> Enclosing);

    internal const char Hole = '\0';

    private static readonly HashSet<string> VoidElements =
        ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"];

    // Atributos HTML visibles o leídos por el lector de pantalla, y parámetros de componentes que acaban en pantalla
    private static readonly Regex VisibleAttribute = new(
        @"^(title|placeholder|alt|aria-label|aria-description|aria-valuetext|aria-roledescription|\w*(Title|Subtitle|Message|Text|Label|Placeholder|Description|Hint))$");

    private static readonly Regex VisibleTarget = new(
        @"(error|message|(?<!Reading)status|title|label|hint|tooltip|text)\w*\s*(=|\?\?=|=>)(?!=)[^=]*$", RegexOptions.IgnoreCase);

    private static readonly HashSet<string> NonDisplayCalls =
        ["ToString", "Format", "Count", "PluralKey", "Contains", "Equals", "StartsWith", "EndsWith", "Split", "Replace", "TrimStart", "TrimEnd", "nameof"];

    private static readonly Regex KeyShape = new(@"^[A-Z][A-Za-z0-9]*(_[A-Za-z0-9\0]+)+$");
    private static readonly Regex TwoLetters = new(@"\p{L}{2,}");
    private static readonly Regex Skipped = new(@"https?://\S*|&#?\w+;|^\[\w+\].*");
    private static readonly Regex Prose = new(@"[áéíóúñÁÉÍÓÚÑ¿¡]|^\W*\p{Lu}[\p{L}\0]*[,:]?\s+[\p{L}\0]");

    private readonly string _s;
    private readonly List<Finding> _findings = [];
    private int _i;

    private RazorTextScanner(string source) => _s = source;

    internal static List<Finding> ScanRazor(string source)
    {
        var scanner = new RazorTextScanner(Blank(source, @"@\*.*?\*@|<!--.*?-->|<(style|script)\b.*?</\1>"));
        scanner.Markup(insideElement: false);
        return scanner._findings;
    }

    internal static List<Finding> ScanCode(string source)
    {
        var scanner = new RazorTextScanner(source);
        scanner.CheckCode(0, source.Length);
        return scanner._findings;
    }

    private static string Blank(string source, string pattern) =>
        Regex.Replace(source, pattern, m => Regex.Replace(m.Value, @"[^\n]", " "), RegexOptions.Singleline);

    /// <summary>Tiene palabras, sin contar direcciones web de ejemplo, entidades HTML ni líneas de registro "[Origen] …".</summary>
    private static bool HasWords(string text) => TwoLetters.IsMatch(Skipped.Replace(text, " "));

    private void Report(int position, string text) =>
        _findings.Add(new Finding(_s.AsSpan(0, position).Count('\n') + 1, text.Replace(Hole, '…').Trim()));

    // ---- Marcado ----

    private void Markup(bool insideElement)
    {
        var text = new StringBuilder();
        var start = _i;
        void Flush()
        {
            var value = text.ToString();
            if (HasWords(value)) Report(start + text.ToString().TakeWhile(char.IsWhiteSpace).Count(), Regex.Replace(value.Trim(), @"\s+", " "));
            text.Clear();
        }

        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '<' && Peek(1) == '/')
            {
                Flush();
                _i = _s.IndexOf('>', _i) + 1;
                if (insideElement) return;
                start = _i;
            }
            else if (c == '<' && char.IsLetter(Peek(1)))
            {
                Flush();
                Element();
                start = _i;
            }
            else if (c == '@' && Peek(1) != '@' && (Peek(1) == '(' || _i == start || !char.IsLetterOrDigit(_s[_i - 1])))
            {
                Flush();
                Transition();
                start = _i;
            }
            else
            {
                text.Append(c);
                _i += c == '@' ? 2 : 1;
            }
        }
        Flush();
    }

    private void Transition()
    {
        _i++;
        if (Peek(0) == '(') { CheckRendered(_i, _i = Balanced(_s, _i)); return; }
        if (Peek(0) == '{') { CodeBlock(); return; }
        if (Peek(0) == ':') { _i++; return; }

        var word = Word(_i);
        switch (word)
        {
            case "code" or "functions":
                _i = _s.IndexOf('{', _i);
                CodeBlock();
                return;
            case "page" or "inject" or "inherits" or "implements" or "layout" or "attribute" or "namespace" or "typeparam" or "rendermode" or "preservewhitespace":
            case "using" when !Regex.IsMatch(Rest(20), @"^using\s*\("):
                var eol = _s.IndexOf('\n', _i);
                _i = eol < 0 ? _s.Length : eol;
                return;
            case "if" or "foreach" or "for" or "while" or "switch" or "lock" or "using" or "try" or "do":
                ControlStatement();
                return;
        }

        var from = _i;
        _i = ImplicitExpression(_i);
        CheckRendered(from, _i);
    }

    private void ControlStatement()
    {
        while (true)
        {
            while (_i < _s.Length && _s[_i] != '{') _i = _s[_i] == '(' ? Balanced(_s, _i) : _i + 1;
            CodeBlock();
            var next = Regex.Match(Rest(400), @"^\s*(else|catch|finally|while)\b");
            if (!next.Success) return;
            _i += next.Length;
        }
    }

    private void CodeBlock()
    {
        var from = ++_i;
        var statementStart = true;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '}') { CheckCode(from, _i); _i++; return; }
            if (c == '{') { CheckCode(from, _i); CodeBlock(); from = _i; statementStart = true; continue; }
            if (c == '<' && statementStart && char.IsLetter(Peek(1)))
            {
                CheckCode(from, _i);
                Element();
                from = _i;
                continue;
            }
            if (c == '@' && Peek(1) == '<' && char.IsLetter(Peek(2)))
            {
                CheckCode(from, _i++);
                Element();
                from = _i;
                continue;
            }
            if (c == '@' && statementStart && Peek(1) == ':')
            {
                CheckCode(from, _i);
                var eol = _s.IndexOf('\n', _i);
                var line = new RazorTextScanner(_s[..eol]) { _i = _i + 2 };
                line.Markup(insideElement: false);
                _findings.AddRange(line._findings);
                from = _i = eol;
                continue;
            }
            if (c == '@' && statementStart && Regex.IsMatch(Rest(12), @"^@(if|foreach|for|while|switch)\b"))
            {
                CheckCode(from, _i);
                Transition();
                from = _i;
                continue;
            }
            var next = SkipToken(_s, _i);
            if (!char.IsWhiteSpace(c) && !IsComment(_s, _i)) statementStart = c is ';' or ':' || (next == _i + 1 && c == ')');
            _i = c == '(' ? Balanced(_s, _i) : next;
            if (c == '(') statementStart = true;
        }
    }

    private void Element()
    {
        _i++;
        var name = Regex.Match(Rest(80), @"^[\w.:-]+").Value;
        _i += name.Length;
        while (_i < _s.Length)
        {
            var c = _s[_i];
            if (c == '>') { _i++; break; }
            if (c == '/' && Peek(1) == '>') { _i += 2; return; }
            if (c is '"' or '\'') { AttributeValue("", c); continue; }
            var attribute = Regex.Match(Rest(120), @"^(@?[\w:.-]+)\s*=\s*([""'])?");
            if (!attribute.Success) { _i++; continue; }
            _i += attribute.Length;
            if (attribute.Groups[2].Success) { _i--; AttributeValue(attribute.Groups[1].Value, _s[_i]); }
            else if (Peek(0) == '@') { _i++; _i = Peek(0) == '(' ? Balanced(_s, _i) : ImplicitExpression(_i); }
        }
        if (!VoidElements.Contains(name)) Markup(insideElement: true);
    }

    private void AttributeValue(string name, char quote)
    {
        var visible = VisibleAttribute.IsMatch(name);
        var start = ++_i;
        // Un parámetro de componente cuyo valor empieza por "@" o "(" es C#; el resto, texto con expresiones
        var text = new StringBuilder();
        while (_i < _s.Length && _s[_i] != quote)
        {
            if (_s[_i] == '@' && Peek(1) != '@')
            {
                var from = ++_i;
                _i = Peek(0) == '(' ? Balanced(_s, _i) : ImplicitExpression(_i);
                if (visible) CheckRendered(from, _i);
                else CheckCode(from, _i);
            }
            else if (_s[_i] == '(') { var from = _i; _i = Balanced(_s, _i); text.Append(_s, from, _i - from); }
            else text.Append(_s[_i++]);
        }
        _i++;
        if (visible && HasWords(text.ToString()) && !IsParameterExpression(name, text.ToString()))
            Report(start, $"{name}=\"{text}\"");
    }

    // Text="_status" o Title="Book.Title": en un parámetro que no es string Razor lo toma como C#
    private static bool IsParameterExpression(string name, string value) =>
        char.IsUpper(name[0]) && Regex.IsMatch(value, @"^(_\w+|\w+(\.\w+)+|true|false|null|\(\).*)$");

    // ---- C# ----

    /// <summary>Expresión cuyo resultado se pinta: cualquier palabra fija dentro es visible.</summary>
    private void CheckRendered(int from, int to)
    {
        foreach (var literal in Literals(_s, from, to))
        {
            if (!HasWords(literal.Text) || KeyShape.IsMatch(literal.Text)) continue;
            if (literal.Enclosing.Count > 0 && (literal.Enclosing[^1] == "[" || NonDisplayCalls.Contains(literal.Enclosing[^1]))) continue;
            if (IsCompared(literal, from, to)) continue;
            Report(literal.Start, literal.Text);
        }
    }

    /// <summary>Código suelto: solo avisos, mensajes guardados para pintar y frases.</summary>
    private void CheckCode(int from, int to)
    {
        foreach (var literal in Literals(_s, from, to))
        {
            if (!HasWords(literal.Text) || KeyShape.IsMatch(literal.Text)) continue;
            if (literal.Enclosing.Count > 0 && (literal.Enclosing[^1] == "[" || NonDisplayCalls.Contains(literal.Enclosing[^1]))) continue;
            if (literal.Enclosing.Any(e => e.StartsWith("Log") || e.StartsWith("Write") || e == "Swallowed" || e.EndsWith("Exception"))) continue;
            if (IsCompared(literal, from, to)) continue;

            // Dentro de una lambda del aviso ya no es texto del aviso
            var toast = Enumerable.Reverse(literal.Enclosing).TakeWhile(e => e != "{").Any(e => Regex.IsMatch(e, "^Show(Error|Success|Info|Warning|WithAction)$"));
            var statement = _s.LastIndexOfAny([';', '{', '}'], Math.Max(literal.Start - 1, 0));
            var assigned = char.IsUpper(literal.Text.FirstOrDefault(char.IsLetter))
                && VisibleTarget.IsMatch(_s[(statement + 1)..literal.Start]);
            if (toast || assigned || Prose.IsMatch(literal.Text)) Report(literal.Start, literal.Text);
        }
    }

    private bool IsCompared(Literal literal, int from, int to) =>
        Regex.IsMatch(_s[from..literal.Start], @"(==|!=|\bis|\bor|\bnot|\bcase)\s*$")
        || Regex.IsMatch(_s[literal.End..to], @"^\s*(==|!=|=>|or\b)");

    /// <summary>Todos los literales del tramo, también los que están dentro de los huecos de otro.</summary>
    internal static IEnumerable<Literal> Literals(string s, int from, int to)
    {
        var enclosing = new List<string>();
        var i = from;
        while (i < to)
        {
            var c = s[i];
            if (IsString(s, i))
            {
                var end = SkipString(s, i, out var text, out var holes);
                yield return new Literal(text, i, end, enclosing.ToArray());
                foreach (var (holeStart, holeEnd) in holes)
                    foreach (var inner in Literals(s, holeStart, holeEnd))
                        yield return inner with { Enclosing = [.. enclosing, .. inner.Enclosing] };
                i = end;
                continue;
            }
            if (c is '(' or '[' or '{')
                enclosing.Add(c == '(' ? Regex.Match(s[Math.Max(from, i - 80)..i], @"\w+(?=(<[\w<>?, ]*>)?\s*$)").Value : c.ToString());
            else if (c is ')' or ']' or '}' && enclosing.Count > 0) enclosing.RemoveAt(enclosing.Count - 1);
            i = SkipToken(s, i);
        }
    }

    private static bool IsComment(string s, int i) => s[i] == '/' && i + 1 < s.Length && s[i + 1] is '/' or '*' && s[i] == '/';

    private static bool IsString(string s, int i)
    {
        while (i < s.Length && s[i] is '$' or '@') i++;
        return i < s.Length && s[i] == '"';
    }

    private static int SkipToken(string s, int i)
    {
        if (IsComment(s, i))
        {
            var end = s[i + 1] == '/' ? s.IndexOf('\n', i) : s.IndexOf("*/", i + 2, StringComparison.Ordinal) + 2;
            return end <= i ? s.Length : end;
        }
        if (IsString(s, i)) return SkipString(s, i, out _, out _);
        if (s[i] == '\'')
        {
            var character = Regex.Match(s.Substring(i, Math.Min(10, s.Length - i)), @"^'(\\[^']+|\\'|[^\\])'");
            if (character.Success) return i + character.Length;
        }
        return i + 1;
    }

    private static int SkipString(string s, int i, out string text, out List<(int, int)> holes)
    {
        var content = new StringBuilder();
        holes = [];
        bool interpolated = false, verbatim = false;
        for (; s[i] != '"'; i++) { interpolated |= s[i] == '$'; verbatim |= s[i] == '@'; }
        var quotes = 0;
        while (i + quotes < s.Length && s[i + quotes] == '"') quotes++;
        if (quotes == 2) { text = ""; return i + 2; }
        var raw = quotes >= 3;
        if (!raw) quotes = 1;
        var closing = new string('"', quotes);
        i += quotes;
        while (i < s.Length)
        {
            if (verbatim && s[i] == '"' && i + 1 < s.Length && s[i + 1] == '"') { content.Append('"'); i += 2; }
            else if (string.CompareOrdinal(s, i, closing, 0, quotes) == 0) { i += quotes; break; }
            else if (!raw && !verbatim && s[i] == '\\') { content.Append(' '); i += 2; }
            else if (interpolated && s[i] == '{' && s[i + 1] == '{') { content.Append('{'); i += 2; }
            else if (interpolated && s[i] == '{')
            {
                var end = Balanced(s, i);
                holes.Add((i + 1, end - 1));
                content.Append(Hole);
                i = end;
            }
            else content.Append(s[i++]);
        }
        text = content.ToString();
        return i;
    }

    /// <summary>Posición siguiente al cierre del paréntesis, corchete o llave que se abre en <paramref name="i"/>.</summary>
    internal static int Balanced(string s, int i)
    {
        var depth = 0;
        while (i < s.Length)
        {
            if (s[i] is '(' or '[' or '{') depth++;
            else if (s[i] is ')' or ']' or '}' && --depth == 0) return i + 1;
            i = SkipToken(s, i);
        }
        return s.Length;
    }

    private int ImplicitExpression(int i)
    {
        if (Word(i) == "await") i += "await ".Length;
        i += Word(i).Length;
        while (i < _s.Length)
        {
            if (_s[i] is '(' or '[') i = Balanced(_s, i);
            else if (_s[i] == '.' && Word(i + 1).Length > 0) i += 1 + Word(i + 1).Length;
            else if (_s[i] is '?' or '!' && i + 1 < _s.Length && _s[i + 1] is '.' or '[' && _s[i] is '?' or '!') i++;
            else break;
        }
        return i;
    }

    private char Peek(int offset) => _i + offset < _s.Length ? _s[_i + offset] : Hole;
    private string Rest(int length) => _s.Substring(_i, Math.Min(length, _s.Length - _i));
    private string Word(int i)
    {
        var end = i;
        while (end < _s.Length && (char.IsLetterOrDigit(_s[end]) || _s[end] == '_')) end++;
        return _s[i..end];
    }
}
