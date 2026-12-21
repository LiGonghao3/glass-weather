using GlassWeather.Core.Storage;
using System.Runtime.Versioning;
using Xunit;

namespace GlassWeather.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class InstallationTests
{
    [Fact]
    public void FindsTheVelopackRootOnlyFromCurrentNextToUpdateExe()
    {
        var root = Directory.CreateTempSubdirectory("gw-install-").FullName;
        try
        {
            var current = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
            Assert.Null(Installation.FindRoot(current + Path.DirectorySeparatorChar));
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            Assert.Equal(root, Installation.FindRoot(current + Path.DirectorySeparatorChar));
            Assert.Null(Installation.FindRoot(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(@"D:\Apps\GlassWeather-0.2.1\GlassWeather.Widget.exe", true)]    // the old unzipped folder: moved over
    [InlineData(@"C:\Users\a\AppData\Local\GlassWeather\current\GlassWeather.Widget.exe", false)]
    [InlineData(@"C:\Users\a\AppData\Local\GlassWeather\current\..\current\glassweather.widget.EXE", false)]
    [InlineData(@"C:\Users\a\AppData\Local\GlassWeatherOld\GlassWeather.Widget.exe", true)]   // a sibling, not inside
    [InlineData(@"C:\Program Files\Other\Other.exe", false)]                                 // not ours: left alone
    public void AdoptsOnlyOtherCopiesOfTheWidget(string path, bool foreign) =>
        Assert.Equal(foreign, Installation.Foreign(path, @"C:\Users\a\AppData\Local\GlassWeather"));

    [Fact]
    public void ChannelIsTheAppIdForTheStandardProfileAndPerProfileOtherwise()
    {
        Assert.Equal(Installation.AppId, Installation.ChannelName(Installation.StandardProfile + Path.DirectorySeparatorChar));
        var a = Installation.ChannelName(@"C:\Temp\gw-a");
        Assert.StartsWith(Installation.AppId + ".", a);
        Assert.Equal(a, Installation.ChannelName(@"c:\temp\GW-A\"));
        Assert.NotEqual(a, Installation.ChannelName(@"C:\Temp\gw-b"));
    }
}
