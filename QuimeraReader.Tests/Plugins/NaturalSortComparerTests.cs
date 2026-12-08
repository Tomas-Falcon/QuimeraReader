using QuimeraReader.Plugins.Comics;

namespace QuimeraReader.Tests.Plugins;

public class NaturalSortComparerTests
{
    [Fact]
    public void Numbers_AreComparedByValue()
    {
        var names = new[] { "p10.jpg", "p2.jpg", "p1.jpg", "p01.jpg", "P3.jpg" };

        names.Order(NaturalSortComparer.Instance).Should().Equal("p1.jpg", "p01.jpg", "p2.jpg", "P3.jpg", "p10.jpg");
    }

    [Fact]
    public void Folders_GoBeforeLongerNamesWithTheSamePrefix()
    {
        var names = new[] { "vol 1/02.jpg", "vol 1 extra.jpg", "vol 1/01.jpg", "vol 2/01.jpg" };

        names.Order(NaturalSortComparer.Instance).Should().Equal("vol 1/01.jpg", "vol 1/02.jpg", "vol 1 extra.jpg", "vol 2/01.jpg");
    }

    [Fact]
    public void VeryLongNumbers_DoNotOverflow()
    {
        NaturalSortComparer.Instance.Compare("p99999999999999999999.jpg", "p100000000000000000000.jpg").Should().BeNegative();
    }

    [Fact]
    public void IsConsistent()
    {
        NaturalSortComparer.Instance.Compare("a", "a").Should().Be(0);
        NaturalSortComparer.Instance.Compare("a", "b").Should().BeNegative();
        NaturalSortComparer.Instance.Compare("b", "a").Should().BePositive();
        NaturalSortComparer.Instance.Compare(null, "a").Should().BeNegative();
    }
}
