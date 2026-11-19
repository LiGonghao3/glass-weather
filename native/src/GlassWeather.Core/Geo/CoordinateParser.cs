using System.Globalization;
using System.Text.RegularExpressions;
using GlassWeather.Core.Providers;

namespace GlassWeather.Core.Geo;

public enum CoordinateAxis { Latitude, Longitude }

public static partial class CoordinateParser
{
    [GeneratedRegex("[！-～]")] private static partial Regex FullWidth();
    [GeneratedRegex("[NSEW]")] private static partial Regex Hemisphere();
    [GeneratedRegex(@"-?\d+(?:\.\d+)?")] private static partial Regex Number();

    private static string Normalize(string? input)
    {
        var text = FullWidth().Replace(input ?? "", m => ((char)(m.Value[0] - 0xfee0)).ToString());
        return text.Replace('′', '\'').Replace('’', '\'').Replace('‘', '\'').Replace('`', '\'').Replace('´', '\'')
            .Replace('″', '"').Replace('“', '"').Replace('”', '"').Replace("''", "\"")
            .Replace('度', '°').Replace('分', '\'').Replace('秒', '"')
            .Replace("北纬", " N ").Replace("南纬", " S ").Replace("东经", " E ").Replace("西经", " W ")
            .Replace('，', ',').Replace('、', ',').Replace(';', ',').Replace('；', ',').Replace('|', ',')
            .Trim().ToUpperInvariant();
    }

    public static (double? Value, CoordinateAxis? Axis, string? Error) Angle(string? input, CoordinateAxis? axis = null)
    {
        var text = Normalize(input);
        if (text.Length == 0) return (null, null, "为空");
        var h = Hemisphere().Matches(text);
        if (h.Count > 1) return (null, null, "包含多个方向字母");
        var direction = h.Count == 1 ? h[0].Value[0] : ' ';
        if (axis == CoordinateAxis.Latitude && direction is 'E' or 'W') return (null, null, "纬度只能是 N/S（北纬/南纬）");
        if (axis == CoordinateAxis.Longitude && direction is 'N' or 'S') return (null, null, "经度只能是 E/W（东经/西经）");
        var nums = Number().Matches(Hemisphere().Replace(text, " ")).Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture)).ToArray();
        if (nums.Length == 0) return (null, null, "没有找到数字");
        var deg = nums[0];
        var min = nums.Length > 1 ? nums[1] : 0;
        var sec = nums.Length > 2 ? nums[2] : 0;
        if (nums.Length > 3 || min is < 0 or >= 60 || sec is < 0 or >= 60 || (nums.Length > 1 && Math.Truncate(deg) != deg))
            return (null, null, "分或秒超出范围（应小于 60）");
        var value = Math.Abs(deg) + min / 60 + sec / 3600;
        var actualAxis = direction switch
        {
            'N' or 'S' => CoordinateAxis.Latitude,
            'E' or 'W' => CoordinateAxis.Longitude,
            _ => axis
        };
        var max = axis == CoordinateAxis.Latitude || actualAxis == CoordinateAxis.Latitude ? 90 : 180;
        if (value > max) return (null, null, $"超出范围（±{max}）");
        if (direction is 'S' or 'W' || double.IsNegative(deg)) value = -value;
        return (value, actualAxis, null);
    }

    public static (Coordinates? Location, string? Error) Pair(string? input)
    {
        var text = Normalize(input);
        if (text.Length == 0) return (null, "为空");
        string[] parts;
        if (text.Contains(','))
            parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        else
        {
            var directions = Hemisphere().Matches(text);
            if (directions.Count == 2)
            {
                var i = directions[0].Index == 0 ? directions[1].Index : directions[0].Index + 1;
                parts = [text[..i], text[i..]];
            }
            else
            {
                var values = Number().Matches(text).Select(m => m.Value).ToArray();
                if (values.Length is not (2 or 4 or 6)) return (null, "无法拆分成纬度和经度，请用逗号分隔");
                var k = values.Length / 2;
                parts = [string.Join(" ", values[..k]), string.Join(" ", values[k..])];
            }
        }
        if (parts.Length != 2) return (null, "应该是两个数值：纬度, 经度");
        var a = Angle(parts[0]);
        var b = Angle(parts[1]);
        if (a.Error != null) return (null, "第一个值" + a.Error);
        if (b.Error != null) return (null, "第二个值" + b.Error);
        if (a.Axis == CoordinateAxis.Longitude || b.Axis == CoordinateAxis.Latitude) (a, b) = (b, a);
        if (Math.Abs(a.Value!.Value) > 90) return (null, "纬度超出 ±90，是不是经纬度写反了？");
        if (Math.Abs(b.Value!.Value) > 180) return (null, "经度超出 ±180");
        return (new(a.Value.Value, b.Value.Value), null);
    }

    public static string ToDms(double value, CoordinateAxis axis)
    {
        var sign = axis == CoordinateAxis.Latitude ? (value >= 0 ? 'N' : 'S') : (value >= 0 ? 'E' : 'W');
        var a = Math.Abs(value);
        var d = (int)Math.Floor(a);
        var m = (int)Math.Floor((a - d) * 60);
        var s = ((a - d) * 60 - m) * 60;
        if (s >= 59.95) { s = 0; m++; }
        if (m >= 60) { m = 0; d++; }
        return FormattableString.Invariant($"{d}°{m}′{s:F1}″{sign}");
    }
}
