using QuimeraReader.Shared.Services;
using Xunit;

namespace QuimeraReader.Tests.Common;

public class ReadingContinuityTests
{
    private static readonly DateTime Opened = new(2026, 12, 8, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ReadLaterOnAnotherDevice_IsNewer() =>
        Assert.True(ReadingContinuity.IsRemoteProgressNewer("epubcfi(/6/12!/4/4/62/1:176)", Opened.AddMinutes(3), "epubcfi(/6/12!/4/4/32/1:218)", Opened));

    [Fact]
    public void SamePosition_IsNotNewer() =>
        Assert.False(ReadingContinuity.IsRemoteProgressNewer("epubcfi(/6/12!/4/4/32/1:218)", Opened.AddMinutes(3), "epubcfi(/6/12!/4/4/32/1:218)", Opened));

    [Fact]
    public void OlderOrOwnSave_IsNotNewer()
    {
        // Guardado antes de abrir el libro aquí, o el propio guardado con un reloj un poco adelantado
        Assert.False(ReadingContinuity.IsRemoteProgressNewer("epubcfi(/6/12!/4/4/62/1:176)", Opened.AddMinutes(-10), "epubcfi(/6/12!/4/4/32/1:218)", Opened));
        Assert.False(ReadingContinuity.IsRemoteProgressNewer("epubcfi(/6/12!/4/4/62/1:176)", Opened.AddSeconds(3), "epubcfi(/6/12!/4/4/32/1:218)", Opened));
    }

    [Fact]
    public void NoRemotePosition_IsNotNewer() =>
        Assert.False(ReadingContinuity.IsRemoteProgressNewer(null, Opened.AddMinutes(3), "epubcfi(/6/12!/4/4/32/1:218)", Opened));
}
