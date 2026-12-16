using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;

namespace Kasmilos.Tests;

public class BlockGraceUiTests
{
    [Fact]
    public void StatusSnapshotFromMessage_PropagatesBlockGraceFields()
    {
        var message = new ServerMessage
        {
            BlockGraceRemainingSeconds = 299,
            IsBlockGraceActive = true,
            IsCurrentlyBlocked = true
        };

        var snapshot = StatusSnapshot.FromMessage(message);

        Assert.Equal(299, snapshot.BlockGraceRemainingSeconds);
        Assert.True(snapshot.IsBlockGraceActive);
        Assert.True(snapshot.IsCurrentlyBlocked);
    }

    [Theory]
    [InlineData(300, "5:00")]
    [InlineData(299, "4:59")]
    [InlineData(120, "2:00")]
    [InlineData(59.2, "1:00")]
    [InlineData(0, "0:00")]
    [InlineData(-10, "0:00")]
    [InlineData(double.NaN, "0:00")]
    public void MinutesSeconds_FormatsBlockGraceCountdown(double remainingSeconds, string expected)
    {
        Assert.Equal(expected, LocalizedFormatting.MinutesSeconds(remainingSeconds));
    }

    [Fact]
    public void DevPassiveSimulator_BlockGracePreview_CountsDownAndStopsGameAtZero()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Kasmilos.Tests.{Guid.NewGuid():N}.json");
        try
        {
            var simulator = new DevPassiveSimulator(path);
            simulator.PrepareBlockGracePreview();

            var start = simulator.CreateSnapshot();

            Assert.True(start.IsCurrentlyBlocked);
            Assert.True(start.IsBlockGraceActive);
            Assert.Equal(LimiterConstants.BlockGraceSeconds, start.BlockGraceRemainingSeconds);
            Assert.NotNull(start.PrimaryActiveGame);

            simulator.Advance(TimeSpan.FromSeconds(1));
            var ticking = simulator.CreateSnapshot();

            Assert.True(ticking.IsBlockGraceActive);
            Assert.Equal(LimiterConstants.BlockGraceSeconds - 1, ticking.BlockGraceRemainingSeconds);
            Assert.NotNull(ticking.PrimaryActiveGame);

            simulator.Advance(TimeSpan.FromSeconds(LimiterConstants.BlockGraceSeconds - 1));
            var expired = simulator.CreateSnapshot();

            Assert.False(expired.IsBlockGraceActive);
            Assert.Equal(0, expired.BlockGraceRemainingSeconds);
            Assert.Null(expired.PrimaryActiveGame);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DevPassiveSimulator_ClosingGameDuringGrace_ResetsGraceImmediately()
    {
        var path = Path.Combine(Path.GetTempPath(), $"Kasmilos.Tests.{Guid.NewGuid():N}.json");
        try
        {
            var simulator = new DevPassiveSimulator(path);
            simulator.PrepareBlockGracePreview();
            simulator.SetGameRunning(false);

            var closed = simulator.CreateSnapshot();
            Assert.Equal(0, closed.BlockGraceRemainingSeconds);
            Assert.Null(closed.PrimaryActiveGame);

            simulator.SetGameRunning(true);
            var relaunched = simulator.CreateSnapshot();
            Assert.Equal(0, relaunched.BlockGraceRemainingSeconds);
            Assert.False(relaunched.IsBlockGraceActive);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
