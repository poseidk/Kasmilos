namespace Kasmilos.Core.Services;

/// <summary>
/// Tracks a single primary game session. The first detected game process (by PID) becomes
/// primary; a second game launched in parallel does not switch the session. When the primary
/// PID exits (including a restart with a new PID), a new session starts and the next primary
/// game is an already running one, if any.
/// </summary>
public sealed class GameSessionTracker
{
    private readonly object _gate = new();

    private int? _primaryPid;
    private string? _primaryGame;
    private long _startedAtTick;

    /// <summary>
    /// Updates the primary session from the current active games (in detection order)
    /// and returns the displayed game and session duration in seconds.
    /// </summary>
    public (string? Game, int Seconds) Update(IReadOnlyList<(int Pid, string Path)> activeGames)
    {
        lock (_gate)
        {
            if (_primaryPid is int pid && ContainsPid(activeGames, pid))
            {
                return (_primaryGame, ElapsedSeconds());
            }

            _primaryPid = null;
            _primaryGame = null;

            if (activeGames.Count == 0)
            {
                return (null, 0);
            }

            var next = activeGames[0];
            var name = Path.GetFileNameWithoutExtension(next.Path);
            if (string.IsNullOrWhiteSpace(name))
            {
                return (null, 0);
            }

            _primaryPid = next.Pid;
            _primaryGame = name;
            _startedAtTick = Environment.TickCount64;
            return (name, 0);
        }
    }

    private int ElapsedSeconds()
    {
        var elapsedMs = Environment.TickCount64 - _startedAtTick;
        return elapsedMs <= 0 ? 0 : (int)Math.Min(int.MaxValue, elapsedMs / 1000);
    }

    private static bool ContainsPid(IReadOnlyList<(int Pid, string Path)> games, int pid)
    {
        for (var i = 0; i < games.Count; i++)
        {
            if (games[i].Pid == pid)
            {
                return true;
            }
        }

        return false;
    }
}
