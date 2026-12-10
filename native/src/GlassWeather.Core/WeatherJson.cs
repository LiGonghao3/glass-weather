using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWeather.Core;

public static class WeatherJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);

    public static JsonElement ToJson<T>(T value) => JsonSerializer.SerializeToElement(value, Options);

    public static JsonElement Get(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var child) ? child : default;

    public static JsonElement At(this JsonElement value, int index) =>
        value.ValueKind == JsonValueKind.Array && index >= 0 && index < value.GetArrayLength() ? value[index] : default;

    public static IEnumerable<JsonElement> Rows(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? (IEnumerable<JsonElement>)value.EnumerateArray() : [];

    public static bool HasValue(this JsonElement value) =>
        value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    public static string? Text(this JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null
    };

    public static string? Text(this JsonElement value, string key) => value.Get(key).Text();

    public static string? NonEmpty(this JsonElement value, string key) =>
        value.Text(key) is { Length: > 0 } text ? text : null;

    public static double? Num(this JsonElement value, bool allowEmpty = false)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return value.GetBoolean() ? 1 : 0;
        var text = value.Text();
        if (text == null || (text.Length == 0 && !allowEmpty)) return null;
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) ? number : null;
    }

    public static double? Num(this JsonElement value, string key) => value.Get(key).Num();

    public static bool Truthy(this JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => value.GetString()!.Length != 0,
        JsonValueKind.Number => value.GetDouble() != 0,
        _ => true
    };

    public static bool Flag(this JsonElement value, string key) => value.Get(key).Truthy();

    public static bool? Boolean(this JsonElement value, string key) => value.Get(key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    public static long? Epoch(this JsonElement value, string key) => value.Num(key) is { } n ? (long)n : null;

    public static long? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeMilliseconds() : null;

    public static string LocalDate(long time, int offset) =>
        DateTimeOffset.FromUnixTimeMilliseconds(time + offset * 1000L).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static int OffsetSeconds(string? value)
    {
        var match = Regex.Match(value ?? "", @"([+-])(\d{2}):?(\d{2})$");
        return !match.Success ? 0 : (match.Groups[1].Value == "-" ? -1 : 1) *
            (int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 3600 +
             int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) * 60);
    }

    public static double Round(double n) => Math.Floor(n + 0.5);

    public static JsonElement With(this JsonElement value, params (string Key, object? Value)[] fields)
    {
        var result = new Dictionary<string, object?>();
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject()) result[property.Name] = property.Value;
        foreach (var (key, field) in fields) result[key] = field;
        return ToJson(result);
    }

    public static JsonElement Without(this JsonElement value, params string[] keys)
    {
        var result = new Dictionary<string, object?>();
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                if (!keys.Contains(property.Name, StringComparer.Ordinal)) result[property.Name] = property.Value;
        return ToJson(result);
    }
}
