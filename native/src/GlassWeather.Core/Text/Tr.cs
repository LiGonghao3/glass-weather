using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GlassWeather.Core.Text;

/// <summary>
/// Interface text (docs/settings-i18n.md section 5). Strings live in Text/strings/{code}.json (embedded), flat keys,
/// `{name}` placeholders. A missing key falls back to English, then Simplified Chinese, then the key itself.
/// Keys are always string literals at the call site, so StringsTests can find every key the code uses.
/// </summary>
public static class Tr
{
    private const string Source = "zh-Hans", Fallback = "en";
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Tables = new();
    private static Language current = Languages.Get(Source);
    private static CultureInfo culture = CultureInfo.GetCultureInfo(current.Culture);

    public static Language Current => Volatile.Read(ref current);
    public static CultureInfo Culture => Volatile.Read(ref culture);

    /// <summary>Raised after the language changes (on the thread that changed it).</summary>
    public static event Action? Changed;

    /// <summary>Sets the language from a config value (`auto` or a code). Returns true when it changed.</summary>
    public static bool Use(string? setting)
    {
        var next = Languages.Resolve(setting);
        if (next.Code == Current.Code) return false;
        Volatile.Write(ref culture, CultureInfo.GetCultureInfo(next.Culture));
        Volatile.Write(ref current, next);
        Changed?.Invoke();
        return true;
    }

    public static string T(string key) => Lookup(key) ?? key;

    public static string T(string key, params (string Name, object? Value)[] args) => Fill(T(key), args);

    /// <summary>`key.one` / `key.other` by the language's plural rule; `{n}` is filled with the count.</summary>
    public static string Plural(string key, double n, params (string Name, object? Value)[] args)
    {
        var form = PluralForm(Current.Code, n);
        var text = Lookup($"{key}.{form}") ?? Lookup($"{key}.other") ?? key;
        return Fill(text, [("n", n), .. args]);
    }

    /// <summary>Text for a key that is built at run time (weather codes, source ids, error codes); null when absent.</summary>
    public static string? Maybe(string key) => Lookup(key);

    internal static string PluralForm(string code, double n) => code switch
    {
        "en" or "de" or "es" => n == 1 ? "one" : "other",
        "fr" => n >= 0 && n < 2 && Math.Floor(n) == n ? "one" : "other",
        _ => "other",
    };

    /// <summary>A number in the current language's format: 12.5 / 12,5. Integers have no decimals.</summary>
    public static string Num(double value, int decimals = 0) =>
        value.ToString(decimals == 0 ? "0" : "0." + new string('0', decimals), Culture);

    private static string? Lookup(string key)
    {
        var code = Current.Code;
        return Find(code, key) ?? (code == Fallback ? null : Find(Fallback, key)) ?? (code == Source ? null : Find(Source, key));
    }

    private static string? Find(string code, string key) => Table(code).TryGetValue(key, out var s) ? s : null;

    internal static IReadOnlyDictionary<string, string> Table(string code) => Tables.GetOrAdd(code, Load);

    private static IReadOnlyDictionary<string, string> Load(string code)
    {
        using var stream = typeof(Tr).Assembly.GetManifestResourceStream($"strings.{code}.json");
        if (stream == null) return new Dictionary<string, string>();
        using var doc = JsonDocument.Parse(stream);
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.String) table[p.Name] = p.Value.GetString()!;
        return table;
    }

    /// <summary>Fills `{name}` placeholders of a text that was looked up with <see cref="Maybe"/>.</summary>
    public static string Fill(string text, (string Name, object? Value)[] args)
    {
        if (args.Length == 0 || text.IndexOf('{') < 0) return text;
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var end = text[i] == '{' ? text.IndexOf('}', i + 1) : -1;
            if (end > i)
            {
                var name = text.AsSpan(i + 1, end - i - 1);
                var hit = false;
                foreach (var (n, v) in args)
                    if (name.SequenceEqual(n))
                    {
                        sb.Append(v switch
                        {
                            // round values beforehand (or pass a string); this only picks the decimal mark
                            double d => d.ToString("0.##########", Culture),
                            float f => f.ToString("0.######", Culture),
                            IFormattable x => x.ToString(null, Culture),
                            _ => v?.ToString(),
                        });
                        hit = true;
                        break;
                    }
                if (hit) { i = end; continue; }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }
}
