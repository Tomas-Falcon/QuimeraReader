using QuimeraReader.Application.Common;
using QuimeraReader.Domain.Entities;
using Xunit;

namespace QuimeraReader.Tests.Application;

public class ReadingStatsTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 21, 0, 0, DateTimeKind.Utc);

    private static ReadingSession Session(DateTime endedUtc, int seconds, int words) => new()
    {
        BookId = 1, UserId = 1, StartedAt = endedUtc.AddSeconds(-seconds), EndedAt = endedUtc, ActiveSeconds = seconds, WordsRead = words,
    };

    [Fact]
    public void No_sessions_means_no_speed_and_no_streak()
    {
        var r = ReadingStats.Compute([], Now, 60);
        r.WordsPerMinute.Should().BeNull();
        r.StreakDays.Should().Be(0);
        r.MinutesToday.Should().Be(0);
    }

    [Fact]
    public void Speed_is_words_over_active_minutes()
    {
        var r = ReadingStats.Compute([Session(Now, 600, 2500), Session(Now.AddDays(-1), 600, 2300)], Now, 0);
        r.WordsPerMinute.Should().Be(240);
        r.SampleMinutes.Should().Be(20);
    }

    [Fact]
    public void Too_little_reading_gives_no_speed_yet()
    {
        ReadingStats.Compute([Session(Now, 60, 250)], Now, 0).WordsPerMinute.Should().BeNull();
    }

    [Fact]
    public void Absurd_speeds_are_discarded()
    {
        ReadingStats.Compute([Session(Now, 600, 20000)], Now, 0).WordsPerMinute.Should().BeNull();
    }

    [Fact]
    public void Streak_counts_consecutive_days_and_survives_until_today_is_over()
    {
        var sessions = new[]
        {
            Session(Now.AddDays(-1), 300, 1000),
            Session(Now.AddDays(-2), 300, 1000),
            Session(Now.AddDays(-4), 300, 1000), // hueco el día -3
        };
        ReadingStats.Compute(sessions, Now, 0).StreakDays.Should().Be(2);
    }

    [Fact]
    public void Today_uses_the_users_time_zone()
    {
        // 23:30 UTC del día 7 son las 00:30 del día 8 en Madrid (UTC+1): cuenta como hoy allí, no en UTC
        var late = new DateTime(2026, 12, 7, 23, 30, 0, DateTimeKind.Utc);
        ReadingStats.Compute([Session(late, 600, 2400)], Now, 60).MinutesToday.Should().Be(10);
        ReadingStats.Compute([Session(late, 600, 2400)], Now, 0).MinutesToday.Should().Be(0);
    }
}
