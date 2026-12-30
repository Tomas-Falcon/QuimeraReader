using QuimeraReader.Shared.Services;
using Xunit;

namespace QuimeraReader.Tests.Common;

public class AppUpdatePolicyTests
{
    private static AppUpdateManifest Manifest(int code, string channel = "dev", string tag = "dev-latest", string apk = "QuimeraReader-dev-abc1234-Android.apk") =>
        new(code, "dev-abc1234", channel, tag, apk);

    [Fact]
    public void ManifestUrl_DependsOnChannel()
    {
        Assert.EndsWith("/releases/download/dev-latest/android-update.json", AppUpdatePolicy.ManifestUrl("dev"));
        Assert.EndsWith("/releases/latest/download/android-update.json", AppUpdatePolicy.ManifestUrl("stable"));
        Assert.Null(AppUpdatePolicy.ManifestUrl(null));
        Assert.Null(AppUpdatePolicy.ManifestUrl("nightly"));
    }

    [Theory]
    [InlineData(120, "dev", 1, true)]     // build local o anterior a numerar: cualquier build del CI es más nueva
    [InlineData(120, "dev", 119, true)]
    [InlineData(120, "dev", 120, false)]  // la misma
    [InlineData(118, "dev", 120, false)]  // más vieja
    [InlineData(130, "stable", 120, false)] // otro canal
    public void IsNewer_ComparesVersionCodeWithinChannel(int manifestCode, string manifestChannel, int installed, bool expected) =>
        Assert.Equal(expected, AppUpdatePolicy.IsNewer(Manifest(manifestCode, manifestChannel), "dev", installed));

    [Theory]
    [InlineData("../evil.apk")]
    [InlineData("dir/QuimeraReader.apk")]
    [InlineData("")]
    public void IsNewer_RejectsUnsafeApkNames(string apk) =>
        Assert.False(AppUpdatePolicy.IsNewer(Manifest(200, apk: apk), "dev", 1));

    [Fact]
    public void ApkUrl_PointsToReleaseAsset() =>
        Assert.Equal("https://github.com/Tomas-Falcon/QuimeraReader/releases/download/dev-latest/QuimeraReader-dev-abc1234-Android.apk",
            AppUpdatePolicy.ApkUrl(Manifest(5)));

    [Theory]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", true)]
    [InlineData("0000", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public async Task Package_MustMatchThePublishedHash(string? sha256, bool expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "abc");
            Assert.Equal(expected, await AppUpdatePolicy.MatchesAsync(path, sha256));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ShouldAutoCheck_RespectsInterval()
    {
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(AppUpdatePolicy.ShouldAutoCheck(null, now));
        Assert.False(AppUpdatePolicy.ShouldAutoCheck(now.AddHours(-1), now));
        Assert.True(AppUpdatePolicy.ShouldAutoCheck(now.AddHours(-7), now));
        Assert.True(AppUpdatePolicy.ShouldAutoCheck(now.AddDays(1), now)); // reloj cambiado hacia atrás
    }

    [Fact]
    public void Each_platform_reads_its_own_manifest()
    {
        Assert.EndsWith("/releases/latest/download/windows-update.json", AppUpdatePolicy.ManifestUrl("stable", AppUpdatePolicy.WindowsManifestFileName));
        Assert.EndsWith("/releases/download/dev-latest/linux-update.json", AppUpdatePolicy.ManifestUrl("dev", AppUpdatePolicy.LinuxManifestFileName));
    }

    [Fact]
    public void The_notice_repeats_after_a_day_and_for_newer_versions()
    {
        var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        var mark = AppUpdatePolicy.NotifiedMark(100, now);
        Assert.True(AppUpdatePolicy.WasNotified(mark, 100, now.AddHours(7)));
        Assert.False(AppUpdatePolicy.WasNotified(mark, 100, now.AddHours(25)));
        Assert.False(AppUpdatePolicy.WasNotified(mark, 101, now.AddHours(1)));
        Assert.False(AppUpdatePolicy.WasNotified("100", 100, now)); // lo que guardaban las versiones anteriores
        Assert.False(AppUpdatePolicy.WasNotified(null, 100, now));
    }
}
