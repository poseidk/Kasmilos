namespace Kasmilos.Core.Services;

/// <summary>
/// Отслеживает один основной игровой сеанс. Основной игрой становится первый обнаруженный
/// игровой процесс (по PID): вторая игра, запущенная параллельно, сеанс не переключает.
/// Завершение основного PID (в том числе перезапуск игры с новым PID) начинает новый сеанс,
/// причем следующей основной игрой становится уже запущенная игра, если она есть.
/// </summary>
public sealed class GameSessionTracker
{
    private readonly object _gate = new();

    private int? _primaryPid;
    private string? _primaryGame;
    private long _startedAtTick;

    /// <summary>
    /// Обновляет основной сеанс по текущему списку активных игр (в порядке обнаружения)
    /// и возвращает отображаемую игру и длительность сеанса в секундах.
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
