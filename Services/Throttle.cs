namespace LenoDrive.Services;

/// <summary>
/// Ritmo compartilhado por todas as requisições: quando o OneDrive pede para esperar, todas esperam,
/// e o número de transferências simultâneas cai, voltando a subir enquanto as respostas forem normais.
/// </summary>
public sealed class Throttle
{
    public const int MaxTransfers = 4;
    private const int SuccessesToSpeedUp = 50;

    private readonly Lock _lock = new();
    private DateTime _pausedUntil;
    private int _successes;
    private int _limit = MaxTransfers;

    /// <summary>Uma pausa começou: quanto esperar e o novo limite.</summary>
    public event Action<TimeSpan, int>? Paused;

    public int Limit { get { lock (_lock) return _limit; } }

    public async Task WaitAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan left;
            lock (_lock) left = _pausedUntil - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return;
            await Task.Delay(left, ct);
        }
    }

    public void Slow(TimeSpan wait)
    {
        int limit;
        bool started;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            started = now >= _pausedUntil;
            // Várias respostas da mesma leva contam como um aviso só.
            if (started) _limit = Math.Max(1, _limit / 2);
            if (now + wait > _pausedUntil) _pausedUntil = now + wait;
            _successes = 0;
            limit = _limit;
        }
        if (started) Paused?.Invoke(wait, limit);
    }

    public void Succeeded()
    {
        lock (_lock)
        {
            if (_limit == MaxTransfers || ++_successes < SuccessesToSpeedUp) return;
            _successes = 0;
            _limit++;
        }
    }
}
