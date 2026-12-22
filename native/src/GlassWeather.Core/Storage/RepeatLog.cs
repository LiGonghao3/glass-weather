namespace GlassWeather.Core.Storage;

/// <summary>Writes a message that may come many times a second at most once per <see cref="Every"/>, with a count of the
/// ones left out, so a screen that stays unavailable cannot push everything else out of the log.</summary>
public sealed class RepeatLog(Action<string> log, TimeProvider? time = null)
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Dictionary<string, (long At, int Skipped)> seen = [];

    public void Write(string message)
    {
        int skipped;
        lock (seen)
        {
            var known = seen.TryGetValue(message, out var last);
            if (known && clock.GetElapsedTime(last.At) < Every)
            {
                seen[message] = last with { Skipped = last.Skipped + 1 };
                return;
            }
            if (!known && seen.Count >= 50) seen.Clear();
            skipped = last.Skipped;
            seen[message] = (clock.GetTimestamp(), 0);
        }
        log(skipped == 0 ? message : $"{message} (+{skipped} since the last entry)");
    }

    /// <summary>How long to wait before try number <paramref name="failures"/> + 1: 0.25 s, doubling to 2 s.</summary>
    public static TimeSpan RetryDelay(int failures) => TimeSpan.FromMilliseconds(Math.Min(2000, 250 * (1 << Math.Clamp(failures - 1, 0, 3))));
}
