using GlassWeather.Core.Geo;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class CoordinateTests
{
    [Theory]
    [InlineData("23.1291, 113.2644", 23.1291, 113.2644)]
    [InlineData("23.1291 113.2644", 23.1291, 113.2644)]
    [InlineData("２３．１２９１，１１３．２６４４", 23.1291, 113.2644)]
    [InlineData("23°7′45″N 113°15′52″E", 23.129166666666666, 113.26444444444445)]
    [InlineData("北纬23度7分45秒 东经113度15分52秒", 23.129166666666666, 113.26444444444445)]
    [InlineData("东经113°15′52″ 北纬23°7′45″", 23.129166666666666, 113.26444444444445)]
    [InlineData("23 7 45 113 15 52", 23.129166666666666, 113.26444444444445)]
    [InlineData("23 7.75 113 15.5", 23.129166666666666, 113.25833333333334)]
    [InlineData("-12.3; -45.6", -12.3, -45.6)]
    [InlineData("S12 W45", -12, -45)]
    [InlineData("45W, 12N", 12, -45)]
    [InlineData("90, 180", 90, 180)]
    public void ValidPairs(string input, double lat, double lon)
    {
        var result = CoordinateParser.Pair(input);
        Assert.Null(result.Error);
        Assert.Equal(lat, result.Location!.Value.Lat, 10);
        Assert.Equal(lon, result.Location!.Value.Lon, 10);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1 2 3")]
    [InlineData("1, 2, 3")]
    [InlineData("91, 113")]
    [InlineData("42, 181")]
    [InlineData("23°60′N, 113E")]
    [InlineData("23.5°7′N, 113E")]
    public void InvalidPairs(string input)
    {
        var result = CoordinateParser.Pair(input);
        Assert.Null(result.Location);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void AxisAndDmsRounding()
    {
        Assert.NotNull(CoordinateParser.Angle("25E", CoordinateAxis.Latitude).Error);
        Assert.NotNull(CoordinateParser.Angle("25N", CoordinateAxis.Longitude).Error);
        Assert.Equal("24°0′0.0″N", CoordinateParser.ToDms(23.9999999, CoordinateAxis.Latitude));
        Assert.Equal("113°15′52.0″W", CoordinateParser.ToDms(-113.26444444444445, CoordinateAxis.Longitude));
    }
}
