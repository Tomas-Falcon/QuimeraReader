using QuimeraReader.Domain.Common;

namespace QuimeraReader.Tests.Common;

public class DescriptionTextTests
{
    [Theory]
    [InlineData("11 de&#160;junio", "11 de junio")]
    [InlineData("Tom &amp; Jerry", "Tom & Jerry")]
    [InlineData("doble &amp;#160;escape", "doble escape")]
    [InlineData("caf&eacute;", "café")]
    public void Clean_DecodesHtmlEntities(string raw, string expected)
    {
        DescriptionText.Clean(raw).Should().Be(expected);
    }

    [Fact]
    public void Clean_StripsTagsAndKeepsParagraphs()
    {
        var raw = "<p>Primer <b>párrafo</b>.</p><p>Segundo&nbsp;párrafo.</p>";

        DescriptionText.Clean(raw).Should().Be("Primer párrafo.\nSegundo párrafo.");
    }

    [Fact]
    public void Clean_EncodedTagsStayAsPlainText()
    {
        // Lo que viene escapado se queda como texto: la UI lo escapa al pintarlo, no se inyecta HTML
        DescriptionText.Clean("a &lt;script&gt; b").Should().Be("a <script> b");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Clean_LeavesEmptyValuesAlone(string? raw)
    {
        DescriptionText.Clean(raw).Should().Be(raw);
    }
}
