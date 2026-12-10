using System.Text.RegularExpressions;

namespace GlassWeather.Core.Text;

/// <summary>
/// The engine's status messages in the interface language. The engine keeps writing its messages as they are (they are
/// compared with the Node reference engine and stored in caches); this maps the known ones to string keys when shown.
/// Anything unknown (an exception's own text) is shown as it came.
/// </summary>
public static class EngineText
{
    internal static readonly (Regex Pattern, string Key, string? Arg)[] Known =
    [
        (new(@"请求超时"), "err.timeout", null),
        (new(@"暂时无法连接"), "err.unreachable", null),
        (new(@"返回 HTTP (\d+)"), "err.http", "status"),
        (new(@"无法解析|无效的链接"), "err.badData", null),
        (new(@"此地点无数据"), "err.noData", null),
        (new(@"不在.*覆盖范围|^仅覆盖"), "err.notCovered", null),
        (new(@"已在设置中停用"), "err.disabled", null),
        (new(@"此地点不适用"), "err.notApplicable", null),
        (new(@"(\d+) km 内没有发布报文的机场"), "err.noStation", "km"),
        (new(@"附近机场最近 \d+ 小时没有报文"), "err.stationSilent", null),
        (new(@"^未配置 (.+) Key$"), "err.apiKeyMissing", "name"),
        (new(@"未配置和风天气"), "err.qwNotConfigured", null),
        (new(@"和风天气 API Host 无效"), "err.qwBadHost", null),
        (new(@"搜索服务暂时连不上|OpenStreetMap 搜索不可用"), "err.searchUnavailable", null),
        (new(@"数据过大"), "err.tooLarge", null),
        (new(@"不是有效的配置文件"), "err.config.invalid", null),
        (new(@"经纬度无效"), "err.config.badLocation", null),
        (new(@"来自更新版本"), "err.config.newer", null),
        (new(@"^为空$"), "err.coord.empty", null),
        (new(@"包含多个方向字母"), "err.coord.multiDir", null),
        (new(@"纬度只能是 N/S"), "err.coord.latDir", null),
        (new(@"经度只能是 E/W"), "err.coord.lonDir", null),
        (new(@"没有找到数字"), "err.coord.noNumber", null),
        (new(@"分或秒超出范围"), "err.coord.minSec", null),
        (new(@"^超出范围（±(\d+)）$"), "err.coord.range", "max"),
        (new(@"无法拆分成纬度和经度"), "err.coord.split", null),
        (new(@"应该是两个数值"), "err.coord.twoValues", null),
        (new(@"纬度超出 ±90"), "err.coord.latRange", null),
        (new(@"经度超出 ±180"), "err.coord.lonRange", null),
    ];

    public static string Error(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        if (message.StartsWith("第一个值", StringComparison.Ordinal))
            return Tr.T("err.coord.first", ("reason", Error(message["第一个值".Length..])));
        if (message.StartsWith("第二个值", StringComparison.Ordinal))
            return Tr.T("err.coord.second", ("reason", Error(message["第二个值".Length..])));
        if (message.Contains("; ", StringComparison.Ordinal))
        {
            var translated = message.Split("; ", StringSplitOptions.RemoveEmptyEntries)
                .Select(part =>
                {
                    var colon = part.IndexOf(": ", StringComparison.Ordinal);
                    return Error(colon >= 0 ? part[(colon + 2)..] : part);
                })
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (translated.Length > 0) return string.Join(Tr.T("card.list.separator"), translated);
        }
        foreach (var (pattern, key, arg) in Known)
            if (pattern.Match(message) is { Success: true } m)
                return arg == null ? Tr.T(key) : Tr.T(key, (arg, m.Groups[1].Value));
        return message;
    }

    /// <summary>Normalizes primary air pollutant names/codes (including Chinese names from QWeather) to universal chemical symbols.</summary>
    public static string? Pollutant(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "pm2p5" or "pm2.5" or "pm25" or "细颗粒物" or "細顆粒物" => "PM2.5",
            "pm10" or "可吸入颗粒物" or "懸浮微粒" => "PM10",
            "o3" or "o₃" or "臭氧" => "O₃",
            "no2" or "no₂" or "二氧化氮" => "NO₂",
            "so2" or "so₂" or "二氧化硫" => "SO₂",
            "co" or "一氧化碳" => "CO",
            _ => raw.Trim()
        };
    }
}
