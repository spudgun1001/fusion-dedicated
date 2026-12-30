namespace FusionDedicated.Server.Safety;

/// <summary>How many explosions each player set off in the last minute.</summary>
public sealed class ExplosionLimit
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Dictionary<byte, Queue<DateTime>> _recent = new();
    private readonly object _lock = new();

    /// <summary>Counts this one and says whether it fits under the limit. Zero or less allows every one.</summary>
    public bool Allow(byte player, int perMinute, DateTime now)
    {
        if (perMinute <= 0)
        {
            return true;
        }

        lock (_lock)
        {
            if (!_recent.TryGetValue(player, out var times))
            {
                times = new Queue<DateTime>();
                _recent[player] = times;
            }

            while (times.Count > 0 && now - times.Peek() >= Window)
            {
                times.Dequeue();
            }

            if (times.Count >= perMinute)
            {
                return false;
            }

            times.Enqueue(now);
            return true;
        }
    }

    public void Forget(byte player)
    {
        lock (_lock)
        {
            _recent.Remove(player);
        }
    }
}
