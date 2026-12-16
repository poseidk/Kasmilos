using System.Text.Json;
using Kasmilos.Core.Services;
using Kasmilos.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kasmilos.Tests;

public class PolicyEngineBlockGraceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static LimiterState CreateState(
        double playedSeconds = 0,
        double graceRemainingSeconds = 0,
        int dailyLimitMinutes = LimiterConstants.DefaultDailyLimitMinutes)
    {
        var localNow = TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local).DateTime;
        return new LimiterState
        {
            DailyLimitMinutes = dailyLimitMinutes,
            PlayedSecondsToday = playedSeconds,
            GraceRemainingSeconds = graceRemainingSeconds,
            CurrentGameDay = LimiterState.GetGameDay(localNow, LimiterConstants.ResetHourLocal),
            LastVerifiedUtc = Now
        };
    }

    private static PolicyEngine CreateEngine(LimiterState state) =>
        new(state, NullLogger<PolicyEngine>.Instance);

    private static BlockedPeriod AddActiveBlock(LimiterState state, BlockKind kind) =>
        AddBlock(state, Now.AddMinutes(-1), Now.AddHours(2), kind);

    private static BlockedPeriod AddBlock(LimiterState state, DateTimeOffset start, DateTimeOffset end, BlockKind kind)
    {
        var period = new BlockedPeriod(Guid.NewGuid(), start, end, "Test block", kind);
        state.BlockedPeriods.Add(period);
        return period;
    }

    private static TickResult Tick(
        PolicyEngine engine,
        double deltaSeconds,
        bool hasActiveGame,
        DateTimeOffset? nowUtc = null) =>
        engine.Tick(
            TimeSpan.FromSeconds(deltaSeconds),
            hasActiveGame,
            isAfk: false,
            nowUtc ?? Now,
            isNtpVerified: false);

    [Theory]
    [InlineData(BlockKind.CustomDate)]
    [InlineData(BlockKind.Instant)]
    public void BlockStartingWhileGameRunning_Grants300SecondGrace_ThenKills(BlockKind kind)
    {
        var state = CreateState();
        AddActiveBlock(state, kind);
        var engine = CreateEngine(state);

        var start = Tick(engine, 1, hasActiveGame: true);

        Assert.True(start.IsCurrentlyBlocked);
        Assert.True(start.PeriodBlocked);
        Assert.False(start.ShouldKillGames);
        Assert.Equal(LimiterConstants.BlockGraceSeconds, start.BlockGraceRemainingSeconds, 3);
        Assert.Equal(start.BlockGraceRemainingSeconds, start.GraceRemainingSeconds, 3);
        Assert.False(start.BlockGraceExpired);

        var beforeExpiry = Tick(engine, 299, hasActiveGame: true);

        Assert.False(beforeExpiry.ShouldKillGames);
        Assert.Equal(1, beforeExpiry.BlockGraceRemainingSeconds, 3);
        Assert.False(beforeExpiry.BlockGraceExpired);

        var expired = Tick(engine, 1, hasActiveGame: true);

        Assert.True(expired.ShouldKillGames);
        Assert.True(expired.BlockGraceExpired);
        Assert.Equal(0, expired.BlockGraceRemainingSeconds, 3);

        var next = Tick(engine, 1, hasActiveGame: true);

        Assert.True(next.ShouldKillGames);
        Assert.False(next.BlockGraceExpired);
    }

    [Fact]
    public void BlockStartingWithoutActiveGame_GrantsNoGrace()
    {
        var state = CreateState();
        AddActiveBlock(state, BlockKind.CustomDate);
        var engine = CreateEngine(state);

        var start = Tick(engine, 1, hasActiveGame: false);

        Assert.True(start.IsCurrentlyBlocked);
        Assert.False(start.PeriodBlocked);
        Assert.Equal(0, start.BlockGraceRemainingSeconds);
        Assert.False(start.ShouldKillGames);

        var afterGameStarts = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(0, afterGameStarts.BlockGraceRemainingSeconds);
        Assert.True(afterGameStarts.ShouldKillGames);
    }

    [Fact]
    public void GameClosingDuringBlockGrace_ResetsGraceImmediately()
    {
        var state = CreateState();
        AddActiveBlock(state, BlockKind.CustomDate);
        var engine = CreateEngine(state);

        Tick(engine, 1, hasActiveGame: true);
        var midGrace = Tick(engine, 120, hasActiveGame: true);

        Assert.Equal(180, midGrace.BlockGraceRemainingSeconds, 3);
        Assert.False(midGrace.ShouldKillGames);

        var closed = Tick(engine, 1, hasActiveGame: false);

        Assert.Equal(0, closed.BlockGraceRemainingSeconds);
        Assert.Equal(0, engine.State.BlockGraceRemainingSeconds);

        var relaunched = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(0, relaunched.BlockGraceRemainingSeconds);
        Assert.True(relaunched.ShouldKillGames);
    }

    [Fact]
    public void BlockStartingAfterDailyLimitExhausted_GrantsNoGrace()
    {
        var state = CreateState(playedSeconds: 120 * 60, graceRemainingSeconds: 0);
        AddActiveBlock(state, BlockKind.Instant);
        var engine = CreateEngine(state);

        var start = Tick(engine, 1, hasActiveGame: true);

        Assert.True(start.IsCurrentlyBlocked);
        Assert.Equal(0, start.BlockGraceRemainingSeconds);
        Assert.True(start.ShouldKillGames);
        Assert.False(start.BlockGraceExpired);
    }

    [Fact]
    public void BlockStartingDuringDailyGrace_LimitsBlockGraceToDailyGrace()
    {
        var state = CreateState(playedSeconds: 120 * 60, graceRemainingSeconds: 40);
        AddActiveBlock(state, BlockKind.CustomDate);
        var engine = CreateEngine(state);

        var start = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(40, start.BlockGraceRemainingSeconds, 3);
        Assert.False(start.ShouldKillGames);

        var beforeExpiry = Tick(engine, 39, hasActiveGame: true);

        Assert.Equal(1, beforeExpiry.BlockGraceRemainingSeconds, 3);
        Assert.False(beforeExpiry.ShouldKillGames);

        var expired = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(0, expired.BlockGraceRemainingSeconds, 3);
        Assert.True(expired.ShouldKillGames);
        Assert.True(expired.BlockGraceExpired);
    }

    [Fact]
    public void DailyLimitExhaustedDuringBlockGrace_ClampsBlockGrace()
    {
        var state = CreateState(playedSeconds: 60 * 60, graceRemainingSeconds: 0);
        AddActiveBlock(state, BlockKind.CustomDate);
        var engine = CreateEngine(state);

        var start = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(LimiterConstants.BlockGraceSeconds, start.BlockGraceRemainingSeconds, 3);
        Assert.False(start.ShouldKillGames);

        Assert.True(engine.RequestLimitChange(60, Now));

        var clamped = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(0, clamped.BlockGraceRemainingSeconds, 3);
        Assert.True(clamped.ShouldKillGames);
    }

    [Fact]
    public void BlockEnding_ResetsBlockGraceAndAllowsNormalPlay()
    {
        var state = CreateState();
        AddBlock(state, Now.AddMinutes(-1), Now.AddMinutes(10), BlockKind.CustomDate);
        var engine = CreateEngine(state);

        var during = Tick(engine, 1, hasActiveGame: true);

        Assert.Equal(LimiterConstants.BlockGraceSeconds, during.BlockGraceRemainingSeconds, 3);

        var afterEnd = Tick(engine, 1, hasActiveGame: true, Now.AddMinutes(11));

        Assert.False(afterEnd.IsCurrentlyBlocked);
        Assert.Equal(0, afterEnd.BlockGraceRemainingSeconds);
        Assert.Equal(0, engine.State.BlockGraceRemainingSeconds);
        Assert.False(afterEnd.ShouldKillGames);
        Assert.Equal(120 * 60 - 1, afterEnd.RemainingSeconds, 3);

        AddActiveBlock(state, BlockKind.CustomDate);
        var newBlock = Tick(engine, 1, hasActiveGame: true, Now.AddMinutes(11));

        Assert.True(newBlock.PeriodBlocked);
        Assert.Equal(LimiterConstants.BlockGraceSeconds, newBlock.BlockGraceRemainingSeconds, 3);
    }

    [Fact]
    public void OldStatusSnapshotJsonWithoutBlockGraceFields_DefaultsToZero()
    {
        const string json = """
        {
          "Type": "StatusSnapshot",
          "DailyLimitMinutes": 120,
          "RemainingSeconds": 3600,
          "GraceRemainingSeconds": 60,
          "IsCurrentlyBlocked": false
        }
        """;

        var message = JsonSerializer.Deserialize<ServerMessage>(json, PipeJson.Options);

        Assert.NotNull(message);
        Assert.Equal(0, message!.BlockGraceRemainingSeconds);
        Assert.False(message.IsBlockGraceActive);
    }
}
