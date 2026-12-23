using System.Text.Json;

namespace GlassWeather.Core.Fusion;

/// <summary>
/// today.js: today's row says what is still to come, not what the day was. Its category and precipitation probability come
/// from the hours between now and local midnight; max and min stay those of the whole day (docs/backtest-10.md).
/// </summary>
public static class Today
{
    /// <summary>Takes the sources as the providers give them, before PopCalibration, whose hourly calibration is not made for
    /// a day's maximum. An hour's amount is what fell in the 60 minutes before it, so the hours used are now &lt; t &lt;=
    /// midnight. A source without such hours has no vote on today's weather, unless no source has any.</summary>
    public static IReadOnlyList<JsonElement> Rest(IReadOnlyList<JsonElement> sources, long now, int tzOffset)
    {
        var date = WeatherJson.LocalDate(now, tzOffset);
        const long day = 86_400_000;
        var local = now + tzOffset * 1000L;
        var midnight = now - (local % day + day) % day + day;
        var left = sources.Select(s => !Usable(s) ? [] :
            s.Get("hourly").Rows().Where(h => h.Epoch("t") is { } t && t > now && t <= midnight).ToArray()).ToArray();
        if (left.All(hours => hours.Length == 0)) return sources;
        return sources.Select((s, i) =>
        {
            if (!Usable(s) || !s.Get("daily").Rows().Any(d => d.Text("date") == date)) return s;
            var cat = WeatherCodes.RestOfDayCategory(left[i], tzOffset);
            var pop = left[i].Select(h => h.Get("pop")).Where(p => p.ValueKind == JsonValueKind.Number).Max(p => p.Num());
            return s.With(("daily", s.Get("daily").Rows().Select(d => d.Text("date") == date
                ? d.With(("cat", cat), ("detail", null), ("pop", pop)) : d).ToArray()));
        }).ToArray();
    }

    private static bool Usable(JsonElement s) => s.HasValue() && !s.Flag("error") && !s.Flag("na");
}
