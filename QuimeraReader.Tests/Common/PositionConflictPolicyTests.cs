using QuimeraReader.Shared.Services;

namespace QuimeraReader.Tests.Common;

public class PositionConflictPolicyTests
{
    private static readonly DateTime Synced = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

    private static KnownPosition At(string cfi, double percentage, int minutes) => new(cfi, percentage, Synced.AddMinutes(minutes));

    [Fact]
    public void With_nothing_read_here_the_server_position_is_taken() =>
        PositionConflictPolicy.Decide(null, At("b", 80, 60), Synced).Should().Be(PositionChoice.Server);

    [Fact]
    public void If_only_this_device_read_it_wins_even_going_back() =>
        PositionConflictPolicy.Decide(At("a", 10, 30), At("b", 80, 0), Synced).Should().Be(PositionChoice.Local);

    [Fact]
    public void A_book_never_read_on_the_server_takes_the_local_position() =>
        PositionConflictPolicy.Decide(At("a", 10, 30), default, DateTime.MinValue).Should().Be(PositionChoice.Local);

    [Theory]
    [InlineData(30, 34.9, PositionChoice.Server)]
    [InlineData(34.9, 30, PositionChoice.Local)]
    [InlineData(30, 35, PositionChoice.Ask)]
    [InlineData(80, 30, PositionChoice.Ask)]
    public void When_both_read_a_small_gap_takes_the_furthest_and_a_big_one_asks(double here, double there, PositionChoice expected) =>
        PositionConflictPolicy.Decide(At("a", here, 30), At("b", there, 60), Synced).Should().Be(expected);

    [Fact]
    public void Our_own_send_whose_answer_was_lost_is_not_another_device() =>
        PositionConflictPolicy.Decide(At("c", 40, 90), At("b", 10, 60), Synced, Synced.AddMinutes(60)).Should().Be(PositionChoice.Local);

    [Fact]
    public void Without_knowing_the_last_sync_the_latest_reading_wins()
    {
        PositionConflictPolicy.Decide(At("a", 10, 30), At("b", 80, 60), null).Should().Be(PositionChoice.Server);
        PositionConflictPolicy.Decide(At("a", 10, 90), At("b", 80, 60), null).Should().Be(PositionChoice.Local);
    }
}
