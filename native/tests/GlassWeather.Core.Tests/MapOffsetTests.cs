using GlassWeather.Core.Geo;
using Xunit;

namespace GlassWeather.Core.Tests;

// Typed coordinates in mainland China are moved back from the maps' GCJ-02 offset (Geo/MapOffset.cs)
public sealed class MapOffsetTests
{
    // public landmarks: mainland cities on every side of the border, and places just outside it
    [Theory]
    [InlineData(39.9087, 116.3975, true)]    // 北京天安门
    [InlineData(31.2397, 121.4998, true)]    // 上海陆家嘴
    [InlineData(22.5333, 114.0550, true)]    // 深圳福田
    [InlineData(22.5570, 114.2360, true)]    // 深圳盐田
    [InlineData(22.2710, 113.5767, true)]    // 珠海香洲
    [InlineData(22.1300, 113.5300, true)]    // 珠海横琴
    [InlineData(43.8256, 87.6168, true)]     // 乌鲁木齐
    [InlineData(29.6500, 91.1000, true)]     // 拉萨
    [InlineData(20.0444, 110.1989, true)]    // 海口
    [InlineData(53.4800, 122.3700, true)]    // 漠河
    [InlineData(40.1240, 124.3940, true)]    // 丹东
    [InlineData(22.2810, 114.1580, false)]   // 香港中环
    [InlineData(22.4450, 114.0350, false)]   // 香港元朗
    [InlineData(22.5010, 114.1270, false)]   // 香港上水
    [InlineData(22.1987, 113.5439, false)]   // 澳门半岛
    [InlineData(22.1500, 113.5620, false)]   // 澳门氹仔
    [InlineData(25.0330, 121.5654, false)]   // 台北
    [InlineData(37.5665, 126.9780, false)]   // 首尔
    [InlineData(39.0392, 125.7625, false)]   // 平壤
    [InlineData(43.1155, 131.8855, false)]   // 符拉迪沃斯托克
    [InlineData(47.9185, 106.9177, false)]   // 乌兰巴托
    [InlineData(43.2389, 76.8897, false)]    // 阿拉木图
    [InlineData(42.8746, 74.5698, false)]    // 比什凯克
    [InlineData(31.5204, 74.3587, false)]    // 拉合尔
    [InlineData(27.7172, 85.3240, false)]    // 加德满都
    [InlineData(21.0278, 105.8342, false)]   // 河内
    [InlineData(35.6812, 139.7671, false)]   // 东京
    [InlineData(51.5074, -0.1278, false)]    // 伦敦
    [InlineData(-33.8688, 151.2093, false)]  // 悉尼
    public void AppliesInMainlandChinaOnly(double lat, double lon, bool applies)
    {
        Assert.Equal(applies, MapOffset.Applies(lat, lon));
        if (!applies) Assert.Equal((lat, lon), (MapOffset.ToReal(lat, lon).Lat, MapOffset.ToReal(lat, lon).Lon));
    }

    [Theory]
    [InlineData(39.9087, 116.3975)]
    [InlineData(22.2710, 113.5767)]
    [InlineData(43.8256, 87.6168)]
    [InlineData(29.6500, 91.1000)]
    public void FindsTheRealPositionOfAMapCoordinate(double lat, double lon)
    {
        var (dLat, dLon) = MapOffset.Offset(lat, lon);
        var metres = Math.Sqrt(Math.Pow(dLat * 111_320, 2) + Math.Pow(dLon * 111_320 * Math.Cos(lat * Math.PI / 180), 2));
        Assert.InRange(metres, 200, 800);
        var real = MapOffset.ToReal(lat + dLat, lon + dLon);
        Assert.Equal(lat, real.Lat, 8);
        Assert.Equal(lon, real.Lon, 8);
    }

    // git turns the line ends of the grid file into CRLF on a Windows checkout
    [Theory]
    [InlineData("\n3-5,7-9\n\n1-1\n")]
    [InlineData("\r\n3-5,7-9\r\n\r\n1-1\r\n")]
    public void ReadsTheGridWithAnyLineEnds(string text)
    {
        var rows = MapOffset.ParseRows(text);
        Assert.Equal([0, 2, 0, 1], rows.Select(r => r.Length).ToArray());
        Assert.Equal([(3, 5), (7, 9)], rows[1]);
        Assert.Equal([(1, 1)], rows[3]);
    }

    // a published reference pair: Tiananmen as GPS and as GCJ-02
    [Fact]
    public void MatchesThePublishedFormula()
    {
        var (dLat, dLon) = MapOffset.Offset(39.915, 116.404);
        Assert.Equal(39.91640428150164, 39.915 + dLat, 8);
        Assert.Equal(116.41024449916938, 116.404 + dLon, 8);
    }
}
