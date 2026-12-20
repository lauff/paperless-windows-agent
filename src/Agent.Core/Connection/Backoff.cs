namespace PaperlessAgent.Core.Connection;

/// <summary>Exponential backoff with jitter: 1 s, 2 s, 4 s … capped at 5 min; delay × [0.5, 1.0).</summary>
public sealed class Backoff
{
    private readonly TimeSpan _initial;
    private readonly TimeSpan _max;
    private readonly Random _random;

    public Backoff(TimeSpan? initial = null, TimeSpan? max = null, Random? random = null)
    {
        _initial = initial ?? TimeSpan.FromSeconds(1);
        _max = max ?? TimeSpan.FromMinutes(5);
        _random = random ?? Random.Shared;
    }

    public int Attempt { get; private set; }

    public void Reset() => Attempt = 0;

    public TimeSpan Next(TimeSpan? atLeast = null)
    {
        var exponent = Math.Min(Attempt, 20);
        Attempt++;
        var raw = Math.Min(_max.TotalMilliseconds, _initial.TotalMilliseconds * Math.Pow(2, exponent));
        var jittered = TimeSpan.FromMilliseconds(raw * (0.5 + (_random.NextDouble() * 0.5)));
        return atLeast is { } min && min > jittered ? min : jittered;
    }
}
