using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Text;
using SharpGen.Runtime.Win32;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using static GlassWeather.Widget.CardContent;
using static GlassWeather.Widget.Palette;
using RectangleF = System.Drawing.RectangleF;

namespace GlassWeather.Widget;

internal sealed class CardPainter(ID2D1DeviceContext context, ID2D1Factory1 factory) : IDisposable
{
    private const float Width = CardState.CARD_W, CompactHeight = CardState.CARD_H_COMPACT;
    private const float PanelX = 14, PanelWidth = 312, InnerX = 27, InnerWidth = 286, HeadingY = 11, BodyY = 34;
    public const float BlockRadius = 16;
    private const float HourHeight = 77, DetailHeight = 70;
    private static readonly Lazy<Dictionary<string, string>> Icons = new(() =>
    {
        using var stream = typeof(CardPainter).Assembly.GetManifestResourceStream("GlassWeather.Widget.Assets.Icons.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });
    private readonly ID2D1DeviceContext5 svg = context.QueryInterface<ID2D1DeviceContext5>();
    private readonly IDWriteFactory write = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
    private WidgetFonts? fonts;
    private readonly ID2D1SolidColorBrush brush = context.CreateSolidColorBrush(White);
    private readonly Dictionary<(TextSize Size, FontWeight Weight, bool Wrap, string Lang), IDWriteTextFormat> formats = new();
    private WidgetFonts Fonts => fonts ??= new WidgetFonts(write);
    private readonly Dictionary<string, ID2D1SvgDocument> documents = new();
    private PageTexture? current, previous;
    private ID2D1RoundedRectangleGeometry? clip;
    private float clipHeight;
    private float hoverArrow;
    private float arrowRotate;
    private float panelOpacity;
    private float dotBackground;
    private float scrollX;
    private int scrollCity = -1;
    private readonly Dictionary<int, float> dotScale = new();
    private bool animated;
    private DrawTextOptions textOptions = DrawTextOptions.None;
    public List<string>? Overflows { get; set; }

    private sealed record Texture(ID2D1Bitmap1 Bitmap, float Width, float Height, float Scale) : IDisposable
    {
        public void Dispose() => Bitmap.Dispose();
    }

    private sealed record PageTexture(CardPage Page, float Scale, Texture Compact, Texture? Panel, Texture? Hours, Texture? Warnings,
        PanelGeometry Geometry) : IDisposable
    {
        public void Dispose() { Compact.Dispose(); Panel?.Dispose(); Hours?.Dispose(); Warnings?.Dispose(); }
    }

    public PanelGeometry Prepare(CardView view, float scale, ID2D1Bitmap1 target)
    {
        if (current?.Page != view.Page || current.Scale != scale)
        {
            // A city transition can reuse the previous city's already rasterized textures.
            if (current?.Page == view.Previous && current?.Scale == scale)
            {
                previous?.Dispose();
                previous = current;
            }
            else
            {
                current?.Dispose();
                if (previous?.Page != view.Previous || previous?.Scale != scale)
                {
                    previous?.Dispose();
                    previous = null;
                }
            }
            current = Build(view.Page, scale, target);
        }
        if (view.Previous == null && previous != null)
        {
            previous.Dispose();
            previous = null;
        }
        return current.Geometry;
    }

    private PageTexture Build(CardPage page, float scale, ID2D1Bitmap1 target)
    {
        var compact = Raster(Width, CompactHeight, scale, target, () => DrawCompact(page));
        if (!page.Current.HasValue()) return new(page, scale, compact, null, null, null, new(page, 0, default, 0, 0));

        var minutes = page.Result.Get("minutely").Get("items").Rows().Take(120).ToArray();
        var hours = page.Result.Get("hourly").Rows().Take(25).ToArray();
        var days = page.Result.Get("daily").Rows().Take(7).ToArray();
        var warnings = Warnings(page);
        float y = 0, warningY = 0, minuteY = 0, hourY = 0, dayY = 0;
        if (warnings.Length > 0) { warningY = y + 10; y = warningY + WarningsHeight(warnings.Length); }
        if (minutes.Length > 0) { minuteY = y + 10; y = minuteY + 94; }
        if (hours.Length > 0) { hourY = y + 10; y = hourY + BodyY + HourHeight + 11; }
        if (days.Length > 0) { dayY = y + 10; y = dayY + BodyY + 30 * days.Length + 11; }
        var detailY = y + 10;
        var footerY = detailY + DetailHeight * 2 + 8 + 10;
        var lines = FooterLines(page);
        // attribution lines are one unwrapped line each, so their bounds are the clickable link
        float LineHeight((string Text, Color4 Color, string? Url) line) =>
            MathF.Max(14, Measure(line.Text, CardType.Caption, 240, wrap: line.Url == null).Height);
        var footerHeight = Math.Max(28, lines.Sum(LineHeight));
        var links = new List<CardLink>();
        var ly = footerY;
        foreach (var line in lines)
        {
            if (line.Url != null) links.Add(new(new(14, ly, Measure(line.Text, CardType.Caption, 240).Width, LineHeight(line)), line.Url));
            ly += LineHeight(line);
        }
        var height = footerY + footerHeight + 12;
        var panel = Raster(Width, height, scale, target, () =>
        {
            if (minutes.Length > 0) DrawMinutes(minutes, minuteY);
            if (hours.Length > 0) Block(hourY, BodyY + HourHeight + 11, Tr.T("card.hourly.title"), Tr.T("card.hourly.hint"));
            if (days.Length > 0) DrawDays(page, days, dayY);
            DrawDetails(page, days.FirstOrDefault(), detailY);
            var fy = footerY;
            foreach (var line in lines)
                fy += MathF.Max(14, Text(line.Text, 14, fy, 240, 0, CardType.Caption, FontWeight.Normal, line.Color, wrap: line.Url == null).Height);
        });
        // 44 px a column; wider when the 12-hour clock needs it ("下午12时")
        var step = hours.Length > 0 ? Math.Max(44, MathF.Ceiling(hours.Max(h => Measure(LocalHour(h.Epoch("t"), page.Offset), CardType.Caption, 4096).Width)) + 4) : 0;
        var hourWidth = Math.Max(0, hours.Length * step - 2);
        var hourTex = hours.Length > 0
            ? Raster(hourWidth, HourHeight, scale, target, () => DrawHours(page, hours, step)) : null;
        // a texture of its own: pressed, the block is drawn live (DrawPage)
        var warningHeight = warnings.Length > 0 ? WarningsHeight(warnings.Length) : 0;
        var warningTex = warnings.Length > 0
            ? Raster(Width, warningY + warningHeight, scale, target, () => DrawWarnings(page, warnings, warningY)) : null;
        return new(page, scale, compact, panel, hourTex, warningTex,
            new(page, height, hours.Length > 0 ? new(InnerX, hourY + BodyY, InnerWidth, HourHeight) : default,
                hourWidth, footerY + (footerHeight - 28) / 2, links,
                warnings.Length > 0 ? new(PanelX, warningY, PanelWidth, warningHeight) : default, WarningLinks(warnings, warningY)));
    }

    private Texture Raster(float w, float h, float scale, ID2D1Bitmap1 target, Action draw)
    {
        var bitmap = context.CreateBitmap(new SizeI((int)MathF.Ceiling(w * scale), (int)MathF.Ceiling(h * scale)), 0, 0,
            new BitmapProperties1(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                96, 96, BitmapOptions.Target));
        context.Target = bitmap;
        context.BeginDraw();
        try
        {
            context.Transform = Matrix3x2.CreateScale(scale);
            context.Clear(Transparent);
            draw();
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            var result = context.EndDraw();
            context.Target = target;
            result.CheckError();
        }
        return new(bitmap, w, h, scale);
    }

    private void DrawCompact(CardPage page)
    {
        if (page.Location == null)
        {
            Text(Tr.T("card.noLocation"), 18, 64, 304, 21, CardType.Title, FontWeight.SemiBold, White, TextAlignment.Center);
            Text(Tr.T("card.openSettings"), 18, 91, 304, 19, CardType.Callout, FontWeight.Normal, Fg2, TextAlignment.Center);
            return;
        }

        var r = page.Result;
        var c = page.Current;
        var tag = SourceTag(r);
        float left = 18;
        var right = page.Count > 1 ? DotsLeft(page.Count) - 10 : Width - 20;
        if (page.Location.IsHome)
        {
            Svg("pin", left, 17, 14, opacity: .9f);
            left += 19;
        }
        // Header, in order of importance: the place name, the worst warning in force, then the source note. The note takes
        // what room is left and is dropped when that is too little.
        var worst = Warnings(page) is [var w, ..] ? w : default;
        // "暴雨橙色预警" -> "暴雨橙色": the colour already says it is a warning, and the header is narrow
        var warning = worst.ValueKind == JsonValueKind.Undefined ? null
            : System.Text.RegularExpressions.Regex.Replace(AlertTitle(worst), "(?<=色)(预警|預警|警告)(信号|信號)?$", "");
        var warningWidth = warning == null ? 0 : Measure(warning, CardType.Small, 300, FontWeight.Medium).Width + 12;
        var name = Text(page.Location.Location.DisplayName(), left, 14, MathF.Max(60, right - left - (warning == null ? 0 : MathF.Min(warningWidth, 60) + 5)),
            20, CardType.Title, FontWeight.SemiBold, White, checkOverflow: false);
        var after = left + name.Width;
        if (warning != null && right - after - 5 >= 40)
        {
            var pillWidth = MathF.Min(right - after - 5, warningWidth);
            RoundRect(after + 5, 15.5f, pillWidth, 17, 8, WarningColor(worst.Text("level"), .85f));
            Text(warning, after + 11, 15.5f, pillWidth - 12, 17, CardType.Small, FontWeight.Medium, White, checkOverflow: false);
            after += 5 + pillWidth;
        }
        if (tag != null && right - after - 5 >= 40)
        {
            var tagWidth = MathF.Min(right - after - 5, MathF.Min(116, Measure(tag, CardType.Small, 300, FontWeight.Medium).Width) + 12);
            RoundRect(after + 5, 15.5f, tagWidth, 17, 8, TagFill);
            Text(tag, after + 11, 15.5f, tagWidth - 12, 17, CardType.Small, FontWeight.Medium, White, checkOverflow: false);
        }
        if (!c.HasValue())
        {
            var loading = page.Location.Loading;
            Text(loading ? Tr.T("card.loading") : Tr.T("card.noData"), 18, 65, 304, 21, CardType.Title, FontWeight.SemiBold, White, TextAlignment.Center);
            Text(EngineText.Error(r.Text("lastError")), 18, 91, 304, 19, CardType.Callout, FontWeight.Normal, Fg2, TextAlignment.Center, checkOverflow: false);
            return;
        }

        // .temp { font-size: 58px; line-height: 62px; font-weight: 300; letter-spacing: -2px; font-variant-numeric: tabular-nums }
        var temperature = Text(Temp(c.Num("temp")), 16, 32, 192, 62, CardType.Display, FontWeight.Light, White, tracking: CardType.DisplayTracking, tabular: true);
        // .temp sup { margin-left: 1px }: right after the digits (whose width already includes the -2px letter-spacing)
        Text("°", 16 + temperature.Width + 1, 45, 36, 43, CardType.DisplayUnit, FontWeight.Light, White);
        Svg(Icon(c), 248, 34, 74);
        var cond = Text(Condition(c), 18, 94, 190, 19, CardType.Body, FontWeight.SemiBold, White);
        var day = r.Get("daily").At(0);
        if (day.HasValue())
            Text($"{Temp(day.Num("max"))}° / {Temp(day.Num("min"))}°", 24 + cond.Width, 94,
                Math.Max(1, 216 - cond.Width), 19, CardType.Body, FontWeight.Normal, Fg2);
        var (text, wet) = Nowcast(page);
        var now = Text(text, 18, 114, 304, 17, CardType.Callout, wet ? FontWeight.SemiBold : FontWeight.Normal, wet ? Blue : Fg2);
        if (c.Num("spread") is { } spread && now.Width < 302)
            Text(Tr.Plural("card.sources.spread", c.Num("n") ?? 0, ("spread", Tr.Num(CardContent.Units.TempDelta(spread), 1))),
                18 + now.Width, 114, 304 - now.Width, 17, CardType.Callout, FontWeight.Normal, Fg2);

        var air = r.Get("air");
        var unit = (Width - 24) / 4.4f;
        Metric(12, unit, Tr.T("card.metric.feelsLike"), Temp(c.Num("feels")) + "°", false);
        Metric(12 + unit, unit, Tr.T("card.metric.humidity"), Value(c.Num("humidity")) + "%");
        var windX = 12 + unit * 2;
        var windWidth = unit * 1.25f;
        var (windValue, windUnit) = Wind(c.Num("wind"));
        var wind = Metric(windX, windWidth, WindName(c), windValue);
        Text(" " + windUnit, windX + 6 + wind, 149, Math.Max(1, windWidth - 12 - wind), 16, CardType.Small, FontWeight.Normal, White);
        // "146 轻度" when it fits at the smaller size; otherwise the number alone, the dot's colour still gives the level
        var aqiWidth = unit * 1.15f;
        var aqiNumber = air.Text("display") ?? Value(air.Num("aqi"));
        var aqiWithLevel = aqiNumber + " " + AqiShort(air);
        var aqiValue = !air.HasValue() ? "--"
            : Measure(aqiWithLevel, CardType.Caption, 300, FontWeight.SemiBold).Width <= aqiWidth - 23 ? aqiWithLevel : aqiNumber;
        Metric(windX + windWidth, aqiWidth, Tr.T("card.metric.airQuality"), aqiValue, dot: air.HasValue() ? Aqi(air.Num("aqi")) : null);
    }

    private float Metric(float x, float width, string label, string value, bool divider = true, Color4? dot = null)
    {
        if (divider) Line(x, 134, x, 164, Hairline);
        Text(label, x + 6, 135, width - 12, 12, CardType.Small, FontWeight.Normal, Fg3);
        if (dot is { } color) Circle(x + 9.5f, 155, 3.5f, color);
        var offset = dot.HasValue ? 11 : 0;
        var avail = width - 12 - offset;
        var size = avail > 0 && Measure(value, CardType.Callout, 300, FontWeight.SemiBold).Width > avail ? CardType.Caption : CardType.Callout;
        return Text(value, x + 6 + offset, 147, avail, 16, size, FontWeight.SemiBold, White).Width;
    }

    private void Block(float y, float h, string label, string? right = null)
    {
        RoundRect(PanelX, y, PanelWidth, h, BlockRadius, BlockFill, BlockEdge);
        Text(label, InnerX, y + HeadingY, 135, 15, CardType.Caption, FontWeight.SemiBold, Fg2, tracking: CardType.HeadingTracking);
        Text(right, InnerX + 135, y + HeadingY, InnerWidth - 135, 15, CardType.Caption, FontWeight.Normal, Fg3, TextAlignment.Trailing, tracking: CardType.HeadingTracking);
    }

    // at most three warnings, worst first (the engine sorts them); the rest are counted
    private const int WarningRows = 3;
    private const float WarningRowHeight = 40;

    private static float WarningsHeight(int count) =>
        BodyY + WarningRowHeight * Math.Min(count, WarningRows) + (count > WarningRows ? 18 : 0) + 4;

    // The rows as click targets, without gaps: the heading belongs to the first, "2 more" to the last. A warning without a
    // web page is not a target.
    private static CardLink[] WarningLinks(JsonElement[] warnings, float y)
    {
        var rows = Math.Min(warnings.Length, WarningRows);
        float Edge(int i) => i == 0 ? y : i == rows ? y + WarningsHeight(warnings.Length) : y + BodyY + WarningRowHeight * i - 3;
        return Enumerable.Range(0, rows).Select(i =>
            new CardLink(new(PanelX, Edge(i), PanelWidth, Edge(i + 1) - Edge(i)), warnings[i].NonEmpty("web") ?? "")).ToArray();
    }

    // hover: the row a click would open, marked when there are several
    private void DrawWarnings(CardPage page, JsonElement[] warnings, float y, int hover = -1)
    {
        Block(y, WarningsHeight(warnings.Length), Tr.T("card.warnings.title"),
            warnings.Length > 1 ? Tr.Plural("card.warnings.count", warnings.Length) : null);
        for (var i = 0; i < Math.Min(warnings.Length, WarningRows); i++)
        {
            var w = warnings[i];
            var row = y + BodyY + WarningRowHeight * i;
            if (i == hover && warnings.Length > 1) RoundRect(PanelX + 5, row - 1, PanelWidth - 10, 36, 11, BlockFill);
            if (i != 0) Line(InnerX, row - 3, InnerX + InnerWidth, row - 3, BlockFill);
            RoundRect(InnerX, row + 2, 4, 30, 2, WarningColor(w.Text("level")));
            var time = WarningTime(w, page);
            var timeWidth = time.Length == 0 ? 0 : MathF.Min(110, Measure(time, CardType.Small, 200).Width) + 6;
            Text(AlertTitle(w), InnerX + 12, row, InnerWidth - 12 - timeWidth, 18, CardType.Body, FontWeight.SemiBold, White);
            if (time.Length > 0) Text(time, InnerX + InnerWidth - timeWidth, row, timeWidth, 18, CardType.Small, FontWeight.Normal, Fg3, TextAlignment.Trailing);
            Text(WarningSource(w), InnerX + 12, row + 18, InnerWidth - 12, 15, CardType.Caption, FontWeight.Normal, Fg2, checkOverflow: false);
        }
        if (warnings.Length > WarningRows)
            Text(Tr.Plural("card.warnings.more", warnings.Length - WarningRows), InnerX + 12,
                y + BodyY + WarningRowHeight * WarningRows - 2, InnerWidth - 12, 15, CardType.Caption, FontWeight.Normal, Fg3);
    }

    private void DrawMinutes(JsonElement[] minutes, float y)
    {
        Block(y, 94, Tr.T("card.minutely.title"), Tr.T("card.minutely.subtitle"));
        var max = Math.Max(.3, minutes.Max(m => m.Num("precip") ?? 0));
        var width = MathF.Max(.75f, (InnerWidth + 2) / minutes.Length - 2);
        for (var i = 0; i < minutes.Length; i++)
        {
            var p = minutes[i].Num("precip") ?? 0;
            var h = p > 0 ? (float)Math.Clamp(p / max, .08, 1) * 34 : 2.04f;
            var x = InnerX + i * (width + 2);
            var top = y + BodyY + 34 - h;
            if (p > 0) Gradient(x, top, width, h, 2, Blue, BlueDeep, true, .9f);
            else RoundRect(x, top, width, h, 1, Hairline);
        }
        var labels = new[] { Tr.T("card.now"), Tr.T("card.minutely.m30"), Tr.T("card.minutely.h1"), Tr.T("card.minutely.m90"), Tr.T("card.minutely.h2") };
        for (var i = 0; i < labels.Length; i++)
        {
            var x = i == 0 ? InnerX : i == 4 ? InnerX + InnerWidth - 44 : InnerX + InnerWidth * i / 4 - 22;
            Text(labels[i], x, y + 71, 44, 13, CardType.Small, FontWeight.Normal, Fg3,
                i == 0 ? TextAlignment.Leading : i == 4 ? TextAlignment.Trailing : TextAlignment.Center);
        }
    }

    private void DrawHours(CardPage page, JsonElement[] hours, float step)
    {
        var w = step - 2;
        for (var i = 0; i < hours.Length; i++)
        {
            var h = hours[i];
            var x = i * step;
            Text(i == 0 ? Tr.T("card.now") : LocalHour(h.Epoch("t"), page.Offset), x, 0, w, 14, CardType.Caption, FontWeight.Normal, Fg2, TextAlignment.Center);
            Svg(Icon(i == 0 ? page.Current : h), x + (w - 28) / 2, 16, 28);
            Text(Temp((i == 0 ? page.Current : h).Num("temp")) + "°", x, 46, w, 17, CardType.Body, FontWeight.SemiBold, White, TextAlignment.Center);
            if (h.Num("pop") >= ChanceShownFrom)
                Text(Value(h.Num("pop")) + "%", x, 65, w, 12, CardType.Small, FontWeight.Normal, Blue, TextAlignment.Center);
        }
    }

    private void DrawDays(CardPage page, JsonElement[] days, float y)
    {
        Block(y, BodyY + 30 * days.Length + 11, Tr.T("card.daily.title"));
        var low = days.Min(d => d.Num("min") ?? 0);
        var high = days.Max(d => d.Num("max") ?? 0);
        var range = Math.Max(1, high - low);
        // The temperature columns grow to the widest value shown (e.g. "-13°"), taking the room from the bar.
        const float minX = InnerX + 38 + 26 + 34;
        var minWidth = Math.Max(22, days.Max(d => Measure(Temp(d.Num("min")) + "°", CardType.Body, 4096).Width));
        var maxWidth = Math.Max(30, days.Max(d => Measure(Temp(d.Num("max")) + "°", CardType.Body, 4096, FontWeight.SemiBold).Width + 8));
        var trackX = minX + minWidth + 8;
        var trackWidth = InnerX + InnerWidth - maxWidth - trackX;
        for (var i = 0; i < days.Length; i++)
        {
            var day = days[i];
            var row = y + BodyY + 30 * i;
            var min = day.Num("min");
            var max = day.Num("max");
            if (i != 0) Line(InnerX, row, InnerX + InnerWidth, row, BlockFill);
            Text(Weekday(day.Text("date"), i), InnerX, row, 38, 30, CardType.Body, FontWeight.Normal, White);
            Svg(Icon(day, true), InnerX + 38, row + 3, 24);
            if (day.Num("pop") >= ChanceShownFrom)
                Text(Value(day.Num("pop")) + "%", InnerX + 64, row, 34, 30, CardType.Small, FontWeight.Normal, Blue);
            Text(Temp(min) + "°", minX, row, minWidth, 30, CardType.Body, FontWeight.Normal, Fg2, TextAlignment.Trailing);
            Text(Temp(max) + "°", trackX + trackWidth, row, maxWidth, 30, CardType.Body, FontWeight.SemiBold, White, TextAlignment.Trailing);
            var ty = row + 12.5f;
            RoundRect(trackX, ty, trackWidth, 5, 3, Chip);
            var a = (float)(((min ?? 0) - low) / range);
            var b = (float)(((max ?? 0) - low) / range);
            Gradient(trackX + trackWidth * a, ty, trackWidth * Math.Max(.04f, b - a), 5, 3,
                TemperatureColor(min ?? 0), TemperatureColor(max ?? 0));
            if (i == 0 && page.Current.Num("temp") is { } temp)
            {
                var x = trackX + trackWidth * (float)Math.Clamp((temp - low) / range, 0, 1);
                Circle(x, ty + 2.5f, 4.5f, KnobShadow);
                Circle(x, ty + 2.5f, 2.75f, White);
            }
        }
    }

    private void DrawDetails(CardPage page, JsonElement day, float y)
    {
        var c = page.Current;
        var air = page.Result.Get("air");
        var feels = c.Num("feels");
        var temp = c.Num("temp");
        var humidity = c.Num("humidity");
        var uv = c.Num("uv");
        // only the level: the primary pollutant and the standard did not fit the tile
        var aqiDesc = AqiCategory(air) ?? "";
        Detail(0, Tr.T("card.detail.feelsLike"), Temp(feels) + "°", feels == null || temp == null ? "" :
            feels < temp - 1 ? Tr.T("card.detail.colder") : feels > temp + 1 ? Tr.T("card.detail.warmer") : Tr.T("card.detail.similar"));
        Detail(1, Tr.T("card.metric.humidity"), Value(humidity) + "%", humidity >= 80 ? Tr.T("card.detail.humid") :
            (humidity ?? 0) <= 30 ? Tr.T("card.detail.dry") : Tr.T("card.detail.comfortable"));
        var (pressure, pressureUnit) = CardContent.Units.PressureText(c.Num("pressure"));
        Detail(2, Tr.T("card.detail.pressure"), pressure, pressureUnit);
        Detail(3, Tr.T("card.detail.uv"), Value(uv), uv switch
        {
            null => "", <= 2 => Tr.T("uv.low"), <= 5 => Tr.T("uv.moderate"), <= 7 => Tr.T("uv.high"),
            _ => Tr.T("uv.veryHigh")
        });
        Detail(4, Tr.T("card.detail.airQuality"), air.Text("display") ?? Value(air.Num("aqi")), aqiDesc, Aqi(air.Num("aqi")));
        Detail(5, Tr.T("card.detail.sun"), LocalClock(day.Epoch("sunrise"), page.Offset, "--"), LocalClock(day.Epoch("sunset"), page.Offset, ""), White, CardType.Body);

        void Detail(int i, string name, string value, string description, Color4? color = null, TextSize? fontSize = null)
        {
            const float w = (PanelWidth - 16) / 3;
            var x = PanelX + (i % 3) * (w + 8);
            var top = y + (i / 3) * (DetailHeight + 8);
            RoundRect(x, top, w, DetailHeight, 14, BlockFill, BlockEdge);
            Text(name, x + 11, top + 9, w - 22, 13, CardType.Small, FontWeight.Normal, Fg3);
            Text(value, x + 11, top + 24, w - 22, 21, fontSize ?? CardType.Title, FontWeight.SemiBold, color ?? White);
            Text(description, x + 11, top + 46, w - 22, 13, CardType.Small, FontWeight.Normal, Fg2);
        }
    }

    // Attribution some API platforms' terms ask for next to their data, in their own words (not translated), linking to them.
    // Shown only while this page has data from the platform. design/assets-licensing.md section 5.
    private static readonly (string Source, string Text, string Url)[] Attributions =
    [
        ("tio", "Powered by Tomorrow.io", "https://www.tomorrow.io/"),
        ("owm", "Weather data provided by OpenWeather", "https://openweathermap.org/"),
    ];

    private static (string Text, Color4 Color, string? Url)[] FooterLines(CardPage page)
    {
        var r = page.Result;
        var sources = r.Get("sources").Rows().ToArray();
        var separator = Tr.T("card.list.separator");
        var used = sources.Where(s => s.Num("share") > 0).Select(s => $"{SourceShort(s)} {Value(s.Num("share") * 100)}%");
        var lines = new List<(string, Color4, string?)>
        {
            (Tr.T("card.sources.weighted", ("list", string.Join(separator, used))), Fg3, null)
        };
        foreach (var (source, text, url) in Attributions)
            if (sources.Any(s => s.Text("source") == source && s.Text("status") is "ok" or "stale"))
                lines.Add((text, Fg2, url));
        Add("stale", list => Tr.T("card.sources.stale", ("list", list)), s => Tr.Plural("card.source.staleAge",
            WeatherJson.Round(s.Num("ageMin") ?? 0), ("name", SourceShort(s))));
        Add("failed", list => Tr.T("card.sources.failed", ("list", list)));
        Add("rejected", list => Tr.T("card.sources.rejected", ("list", list)));
        var age = Updated(r, page.Now);
        if (r.Flag("failed")) age += Tr.T("card.footer.failed");
        if (r.Flag("testWeights")) age += Tr.T("card.footer.testWeights");
        lines.Add((age, r.Flag("failed") ? Error : Fg3, null));
        return lines.ToArray();

        void Add(string status, Func<string, string> sentence, Func<JsonElement, string>? format = null)
        {
            var entries = sources.Where(s => s.Text("status") == status)
                .Select(format ?? (s => SourceShort(s))).ToArray();
            if (entries.Length > 0) lines.Add((sentence(string.Join(separator, entries)), Error, null));
        }
    }

    public bool Draw(CardView view, CardState state, Matrix3x2 transform, long now, float dt)
    {
        if (current == null) return false;
        animated = false;
        var h = state.CardH;
        hoverArrow = Approach(hoverArrow, view.Hover ? 1 : 0, dt, .2f);
        arrowRotate = Approach(arrowRotate, state.Expanded ? 1 : 0, dt, .3f);
        panelOpacity = Approach(panelOpacity, state.Expanded ? 1 : 0, dt, .25f);
        dotBackground = Approach(dotBackground, view.DotsHover ? 1 : 0, dt, .2f);
        if (view.Page.Selected != scrollCity) { scrollCity = view.Page.Selected; scrollX = 0; }
        var nextScroll = scrollX + (view.Horizontal - scrollX) * (1 - MathF.Exp(-dt * 20));
        scrollX = MathF.Abs(nextScroll - view.Horizontal) <= .2f ? view.Horizontal : nextScroll;
        if (scrollX != view.Horizontal) animated = true;

        context.Transform = transform;
        bool transition = previous != null && view.Previous != null;
        bool useLayer = h > CompactHeight || transition || state.Opacity < 1;
        if (useLayer)
        {
            if (clip == null || Math.Abs(clipHeight - h) > .01f)
            {
                clip?.Dispose();
                clipHeight = h;
                clip = factory.CreateRoundedRectangleGeometry(new RoundedRectangle(new RectangleF(0, 0, Width, h), CardState.RADIUS, CardState.RADIUS));
            }
            var layer = new LayerParameters1
            {
                ContentBounds = new RawRectF(0, 0, Width, h), GeometricMask = clip, MaskTransform = Matrix3x2.Identity,
                MaskAntialiasMode = AntialiasMode.PerPrimitive, Opacity = state.Opacity
            };
            context.PushLayer(ref layer, null!);
        }
        if (previous != null && view.Previous != null)
        {
            var shift = Progress(view.SwitchedAt, 320, now);
            var fade = Progress(view.SwitchedAt, 280, now);
            if (shift < 1)
            {
                animated = true;
                var x = 24 * Ease(shift, .2f, .8f, .2f, 1) * view.Direction;
                var alpha = Ease(fade, .25f, .1f, .25f, 1);
                DrawPage(previous, view with { Vertical = 0, Horizontal = 0, Hover = false, DotsHover = false, ButtonHover = CardAction.None },
                    transform, h, state, -x, 1 - alpha, now, 0);
                DrawPage(current, view, transform, h, state, 24 * view.Direction - x, alpha, now, dt);
            }
            else
            {
                previous.Dispose();
                previous = null;
                DrawPage(current, view, transform, h, state, 0, 1, now, dt);
            }
        }
        else DrawPage(current, view, transform, h, state, 0, 1, now, dt);

        context.Transform = transform;
        DrawToast(view, h, now);
        if (useLayer) context.PopLayer();
        return animated;
    }

    private void DrawPage(PageTexture page, CardView view, Matrix3x2 transform, float height, CardState state, float shift, float opacity, long now, float dt)
    {
        if (opacity <= 0) return;
        context.Transform = Matrix3x2.CreateTranslation(shift, 0) * transform;
        Blit(page.Compact, 0, 0, opacity);
        DrawDots(page.Page, view, opacity, dt);

        if (page.Panel is not { } panel) return;
        if (hoverArrow > 0 && (view.Hover || shift == 0))
        {
            // The source SVG's square viewBox is centered inside the original 18x10 CSS viewport.
            Svg("chevron", 165, 162, 10, opacity * hoverArrow * .5f, arrowRotate * MathF.PI);
        }
        if (height <= CompactHeight || panelOpacity == 0) return;
        var top = CompactHeight - Math.Clamp(view.Vertical, 0, page.Geometry.MaxVertical(state.OpenH));
        var panelAlpha = opacity * panelOpacity;
        context.PushAxisAlignedClip(new Rect(0, CompactHeight, Width, height - CompactHeight), AntialiasMode.Aliased);
        Blit(panel, 0, top, panelAlpha);
        if (page.Warnings is { } warnings)
        {
            if (state.Press == 0 || dt == 0) Blit(warnings, 0, top, panelAlpha);
            else DrawPressed(page, view.ButtonHover == CardAction.Warning ? view.LinkHover : -1, state.PressScale, top, panelAlpha);
        }
        if (page.Hours is { } hours)
        {
            var row = page.Geometry.Hours;
            context.PushAxisAlignedClip(new Rect(row.X, top + row.Y, row.Width, row.Height), AntialiasMode.Aliased);
            Blit(hours, row.X - Math.Clamp(dt == 0 ? 0 : scrollX, 0, page.Geometry.MaxHorizontal), top + row.Y, panelAlpha);
            context.PopAxisAlignedClip();
        }

        var y = top + page.Geometry.FooterY;
        var busy = page.Page.Location?.Loading == true;
        if (busy && y + 28 > CompactHeight && y < height) animated = true;
        Button("refresh", PanelGeometry.RefreshX, y, view.ButtonHover == CardAction.Refresh, panelAlpha,
            busy ? (float)(now % Stopwatch.Frequency) / Stopwatch.Frequency * MathF.Tau : 0);
        Button("gear", PanelGeometry.SettingsX, y, view.ButtonHover == CardAction.Settings, panelAlpha, 0);
        if (view.ButtonHover == CardAction.Link && page.Geometry.Links is { } links && view.LinkHover >= 0 && view.LinkHover < links.Count)
        {
            var b = links[view.LinkHover].Bounds;
            Line(b.X, top + b.Y + 13, b.X + b.Width, top + b.Y + 13, Fade(Fg2, panelAlpha));
        }
        context.PopAxisAlignedClip();
    }

    // The warnings block pushed into the glass: smaller around its middle. The dent and the light are the shader's
    // (Glass.hlsl). Drawn live, not from its texture, so the text stays sharp at a size it was not rasterized for.
    private void DrawPressed(PageTexture page, int hover, float scale, float top, float opacity)
    {
        var world = context.Transform;
        var b = page.Geometry.WarningBlock;
        context.Transform = Matrix3x2.CreateScale(scale, new Vector2(b.X + b.Width / 2, b.Y + b.Height / 2))
            * Matrix3x2.CreateTranslation(0, top) * world;
        if (opacity < 1)
        {
            var parameters = new LayerParameters1
            {
                ContentBounds = new RawRectF(b.X, b.Y, b.X + b.Width, b.Y + b.Height), MaskTransform = Matrix3x2.Identity, Opacity = opacity
            };
            context.PushLayer(ref parameters, null!);
        }
        textOptions = DrawTextOptions.NoSnap;   // a baseline snapped to whole pixels would jump while the size changes
        DrawWarnings(page.Page, CardContent.Warnings(page.Page), b.Y, hover);
        textOptions = DrawTextOptions.None;
        if (opacity < 1) context.PopLayer();
        context.Transform = world;
    }

    private void DrawDots(CardPage page, CardView view, float opacity, float dt)
    {
        if (page.Count <= 1) return;
        var left = DotsLeft(page.Count);
        if (view.DotsHover || dotBackground > 0)
            RoundRect(left, 12, page.Count * 14 + 4, 26, 13, Fade(DotTrack, opacity * dotBackground));
        for (var i = 0; i < page.Count; i++)
        {
            var scale = dt == 0 ? 1 : Approach(dotScale.GetValueOrDefault(i, 1), view.DotHover == i ? 1.35f : 1, dt, .2f);
            if (dt != 0) dotScale[i] = scale;
            var alpha = page.Selected == i ? 1 : view.DotHover == i ? .72f : .5f;
            Circle(left + 9 + i * 14, 25, 3 * scale, Fade(White, alpha * opacity));
        }
    }

    private void Button(string icon, float x, float y, bool hover, float opacity, float angle)
    {
        Circle(x + 14, y + 14, 14, Fade(hover ? ChipHover : Chip, opacity));
        Svg(icon, x + 6.5f, y + 6.5f, 15, opacity, angle);
    }

    private void DrawToast(CardView view, float h, long now)
    {
        if (view.ToastAt == 0) return;
        var elapsed = Stopwatch.GetElapsedTime(view.ToastAt, now).TotalMilliseconds;
        if (elapsed > 1800) return;
        animated = true;
        var alpha = (float)Math.Clamp(Math.Min(elapsed, 1800 - elapsed) / 200, 0, 1);
        var y = h - 36 + (1 - alpha) * 6;
        RoundRect(78, y, 184, 24, 12, Fade(ToastFill, alpha));
        Text(Tr.T("card.toast.locked"), 90, y + 1, 160, 22, CardType.Callout, FontWeight.Normal, Fade(White, alpha), TextAlignment.Center);
    }

    private float Approach(float current, float target, float dt, float duration)
    {
        if (current == target) return target;
        var next = current + Math.Clamp(target - current, -dt / duration, dt / duration);
        if (next != target) animated = true;
        return next;
    }

    private void Blit(Texture t, float x, float y, float opacity) =>
        context.DrawBitmap(t.Bitmap, new Rect(x, y, t.Width, t.Height), opacity, BitmapInterpolationMode.Linear,
            new Rect(0, 0, t.Width * t.Scale, t.Height * t.Scale));

    private IDWriteTextFormat FormatFor(TextSize size, FontWeight weight, bool wrap, Language language)
    {
        if (formats.TryGetValue((size, weight, wrap, language.Code), out var found)) return found;
        var format = Fonts.CreateFormat(size, weight, language, wrap);
        if (!wrap)
        {
            using var ellipsis = write.CreateEllipsisTrimmingSign(format);
            format.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, ellipsis);
        }
        formats.Add((size, weight, wrap, language.Code), format);
        return format;
    }

    private (float Width, float Height) Measure(string text, TextSize size, float width, FontWeight weight = FontWeight.Normal, bool wrap = false)
    {
        var lang = Fonts.ResolveLanguage(text, Tr.Current);
        size = CardType.For(size, text);
        using var layout = write.CreateTextLayout(text, FormatFor(size, weight, wrap, lang), width, 2048);
        var m = layout.Metrics;
        return (m.WidthIncludingTrailingWhitespace, m.Height);
    }

    private (float Width, float Height) Text(string? text, float x, float y, float w, float h, TextSize size, FontWeight weight,
        Color4 color, TextAlignment align = TextAlignment.Leading, bool wrap = false, float tracking = 0, bool tabular = false, bool checkOverflow = true)
    {
        if (string.IsNullOrEmpty(text) || w <= 0) return (0, wrap ? 14 : h);
        var lang = Fonts.ResolveLanguage(text, Tr.Current);
        size = CardType.For(size, text);
        // h is the CSS line-height: the line is centred in it, but glyphs taller than it are NOT clipped (CSS overflow is
        // visible). A 58 px digit has a ~77 px line, so clipping to h used to cut the bottom of the temperature.
        using var layout = write.CreateTextLayout(text, FormatFor(size, weight, wrap, lang), w, 2048);
        layout.TextAlignment = align;
        if (tabular)
        {
            using var typography = write.CreateTypography();
            typography.AddFontFeature(new FontFeature { NameTag = FontFeatureTag.TabularFigures, Parameter = 1 });
            layout.SetTypography(typography, new TextRange(0, (uint)text.Length));
        }
        if (tracking != 0)
        {
            using var styled = layout.QueryInterface<IDWriteTextLayout1>();
            styled.SetCharacterSpacing(0, tracking, 0, new TextRange(0, (uint)text.Length));
        }
        var metrics = layout.Metrics;
        if (Overflows != null && checkOverflow && !wrap)
        {
            var fullWidth = Measure(text, size, 4096, weight, wrap: false).Width;
            if (fullWidth > w + 0.5f)
                Overflows.Add($"[{Tr.Current.Code}] {text} ({fullWidth:F1} > {w:F1})");
        }
        var lineY = y + (h > 0 ? (h - metrics.Height) / 2 : 0);
        brush.Color = Fade(Shadow, color.A);
        context.DrawTextLayout(new Vector2(x, lineY + 1), layout, brush, textOptions);
        brush.Color = color;
        context.DrawTextLayout(new Vector2(x, lineY), layout, brush, textOptions);
        return (Math.Min(w, metrics.WidthIncludingTrailingWhitespace), metrics.Height);
    }

    private void Svg(string id, float x, float y, float size, float opacity = 1, float rotation = 0)
    {
        var markup = Icons.Value.GetValueOrDefault(id);
        if (markup == null) id = "unknown";
        if (!documents.TryGetValue(id, out var doc))
        {
            var bytes = Encoding.UTF8.GetBytes(markup ?? Icons.Value[id]);
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = new ComStreamProxy(memory);
            var viewport = id is "gear" or "refresh" or "pin" or "chevron" ? 24 : 64;
            doc = svg.CreateSvgDocument(stream, new Size(viewport, viewport));
            documents.Add(id, doc);
        }
        var world = context.Transform;
        var scale = size / doc.ViewportSize.Width;
        var local = Matrix3x2.CreateScale(scale);
        if (rotation != 0) local *= Matrix3x2.CreateRotation(rotation, new Vector2(size / 2));
        context.Transform = local * Matrix3x2.CreateTranslation(x, y) * world;
        if (opacity < 1)
        {
            var parameters = new LayerParameters1
            {
                ContentBounds = new RawRectF(0, 0, doc.ViewportSize.Width, doc.ViewportSize.Height),
                MaskTransform = Matrix3x2.Identity, Opacity = opacity
            };
            context.PushLayer(ref parameters, null!);
        }
        svg.DrawSvgDocument(doc);
        if (opacity < 1) context.PopLayer();
        context.Transform = world;
    }

    private void RoundRect(float x, float y, float w, float h, float radius, Color4 color, Color4? border = null)
    {
        if (w <= 0 || h <= 0) return;
        var rect = new RoundedRectangle(new RectangleF(x, y, w, h), radius, radius);
        brush.Color = color;
        context.FillRoundedRectangle(rect, brush);
        if (border == null) return;
        brush.Color = border.Value;
        rect = new RoundedRectangle(new RectangleF(x + .5f, y + .5f, w - 1, h - 1), radius - .5f, radius - .5f);
        context.DrawRoundedRectangle(rect, brush, 1);
    }

    private void Gradient(float x, float y, float w, float h, float radius, Color4 a, Color4 b, bool vertical = false, float opacity = 1)
    {
        using var stops = context.CreateGradientStopCollection([new GradientStop(0, a), new GradientStop(1, b)], Gamma.StandardRgb, ExtendMode.Clamp);
        using var gradient = context.CreateLinearGradientBrush(new LinearGradientBrushProperties(
            new Vector2(x, y), new Vector2(x + (vertical ? 0 : w), y + (vertical ? h : 0))), stops);
        gradient.Opacity = opacity;
        context.FillRoundedRectangle(new RoundedRectangle(new RectangleF(x, y, w, h), radius, radius), gradient);
    }

    private void Circle(float x, float y, float radius, Color4 color)
    {
        brush.Color = color;
        context.FillEllipse(new Ellipse(new Vector2(x, y), radius, radius), brush);
    }

    private void Line(float x, float y, float x2, float y2, Color4 color)
    {
        brush.Color = color;
        context.DrawLine(new Vector2(x + .5f, y), new Vector2(x2 + .5f, y2), brush, 1);
    }

    public void Dispose()
    {
        current?.Dispose();
        previous?.Dispose();
        clip?.Dispose();
        foreach (var doc in documents.Values) doc.Dispose();
        foreach (var format in formats.Values) format.Dispose();
        fonts?.Dispose();
        brush.Dispose();
        write.Dispose();
        svg.Dispose();
    }
}
