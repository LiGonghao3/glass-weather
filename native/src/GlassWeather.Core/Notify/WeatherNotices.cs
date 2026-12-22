using System.Text.Json;
using GlassWeather.Core.Storage;

namespace GlassWeather.Core.Notify;

public enum NoticeKind { Alert, RainSoon, RainLater }

/// <summary>Something worth a Windows notification. Item: the warning, the first wet 5 minutes or the first wet hour of the
/// weather result; More: how many further warnings are new with it.</summary>
public sealed record Notice(NoticeKind Kind, JsonElement Item, int More = 0);

/// <summary>What was already said (notices.json in the profile), so a restart says nothing twice.</summary>
public sealed class NoticeState
{
    public sealed record Seen(int Rank, long At);

    public string Place { get; set; } = "";
    public Dictionary<string, Seen> Alerts { get; set; } = [];
    public long RainAt { get; set; }   // last rain notice
    public long WetAt { get; set; }    // last time it was raining or snowing

    private static string PathIn(string profile) => Path.Combine(profile, "notices.json");

    public static NoticeState Load(string profile)
    {
        try { return JsonSerializer.Deserialize<NoticeState>(File.ReadAllBytes(PathIn(profile)), WeatherJson.Options) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public Task SaveAsync(string profile) => AtomicFile.WriteAsync(PathIn(profile), JsonSerializer.Serialize(this, WeatherJson.Options), CancellationToken.None);
}

/// <summary>
/// Which notifications a fresh weather result of the home location is worth (docs/notifications.md).
/// Official warnings: orange and red, once each, again only when the level rises; at night only red, the others in the
/// morning if they are still in force. Rain or snow: from minute data (QWeather key, where it covers the place) when it
/// starts within 30 minutes; without minute data hourly forecasts cannot time a shower, so the promise is only "in the
/// next hours", and only when the sources agree.
/// </summary>
public static class WeatherNotices
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    public const int NightFrom = 22, NightTo = 7;
    public const double MinRainMm = 0.5;
    public const int LaterHours = 4, LaterMinPop = 70;   // tools/backtest9
    private const long Stale = 2 * Hour, AlertForget = 12 * Hour, DryBefore = 2 * Hour, SoonAgain = 3 * Hour, LaterAgain = 12 * Hour;

    /// <param name="localHour">The hour on the user's own clock, for the night.</param>
    public static IReadOnlyList<Notice> Next(JsonElement result, string placeId, NoticeState state, long now, int localHour)
    {
        if (!(result.Epoch("updatedAt") > now - Stale)) return [];
        if (state.Place != placeId) (state.Place, state.Alerts, state.RainAt, state.WetAt) = (placeId, [], 0, 0);
        var night = localHour is >= NightFrom or < NightTo;
        var notices = new List<Notice>();
        if (Alert(result, state, now, night) is { } alert) notices.Add(alert);
        if (Rain(result, state, now, night) is { } rain) notices.Add(rain);
        return notices;
    }

    private static int Rank(JsonElement alert) => alert.Text("level") switch { "red" => 2, "orange" => 1, _ => 0 };

    private static Notice? Alert(JsonElement result, NoticeState state, long now, bool night)
    {
        var fresh = new List<JsonElement>();
        foreach (var alert in result.Get("alerts").Rows().OrderByDescending(Rank))
        {
            var rank = Rank(alert);
            if (rank == 0 || (alert.Epoch("expires") ?? (alert.Epoch("sent") ?? 0) + 24 * Hour) <= now) continue;
            // not the id: a service sends the same warning again under a new one
            var key = $"{alert.Text("source")}|{alert.NonEmpty("type") ?? alert.NonEmpty("event") ?? alert.Text("title")}";
            var known = state.Alerts.GetValueOrDefault(key);
            if (known != null && known.Rank >= rank) { state.Alerts[key] = known with { At = now }; continue; }
            if (night && rank < 2) continue;   // not marked as said: due in the morning
            state.Alerts[key] = new(rank, now);
            fresh.Add(alert);
        }
        foreach (var key in state.Alerts.Where(a => now - a.Value.At > AlertForget).Select(a => a.Key).ToArray()) state.Alerts.Remove(key);
        return fresh.Count == 0 ? null : new(NoticeKind.Alert, fresh[0], fresh.Count - 1);
    }

    private static bool Wet(JsonElement item) =>
        item.Text("cat") is { } cat && WeatherCodes.Categories.TryGetValue(cat, out var info) && info.Precipitation;

    private static Notice? Rain(JsonElement result, NoticeState state, long now, bool night)
    {
        var minutes = result.Get("minutely").Get("items").Rows().Where(m => m.Epoch("t") > now - 5 * Minute).ToArray();
        var first = Array.FindIndex(minutes, m => m.Num("precip") > 0);
        var current = result.Get("current");
        // "now" already says rain when the minutes have it within 10 minutes (Fusion/Nowcast): that is still to come
        var coming = current.Text("catFrom") == "nowcast" && first >= 0 && minutes[first].Epoch("t") > now;
        if (Wet(current) && !coming) { state.WetAt = now; return null; }
        if (night || now - state.WetAt < DryBefore) return null;

        if (minutes.Length >= 6)
        {
            if (first < 0 || now - state.RainAt < SoonAgain) return null;
            var start = minutes[first].Epoch("t")!.Value;
            var half = minutes.Skip(first).TakeWhile(m => m.Epoch("t") < start + 30 * Minute).Select(m => m.Num("precip") ?? 0).ToArray();
            if (start - now > 30 * Minute || half.Sum() < MinRainMm - 1e-9 || half.Count(mm => mm > 0) < 2) return null;
            state.RainAt = now;
            return new(NoticeKind.RainSoon, minutes[first]);
        }

        if (now - state.RainAt < LaterAgain) return null;
        // the fused hours carry no amount, only what falls and how likely
        var hour = result.Get("hourly").Rows().FirstOrDefault(h => h.Epoch("t") > now && h.Epoch("t") <= now + LaterHours * Hour &&
            Wet(h) && h.Num("pop") >= LaterMinPop);
        if (!hour.HasValue()) return null;
        state.RainAt = now;
        return new(NoticeKind.RainLater, hour);
    }
}
