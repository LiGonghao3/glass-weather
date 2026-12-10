using GlassWeather.Core.Geo;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class PlaceNameClaimTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("gw-native-claims-").FullName;

    [Fact]
    public void OneProcessAtATimeLooksAPlaceUp()
    {
        using (var first = PlaceNameClaims.TryClaim(profile, "loc/1", "es"))
        {
            Assert.NotNull(first);
            Assert.Null(PlaceNameClaims.TryClaim(profile, "loc/1", "es"));
            using var otherLanguage = PlaceNameClaims.TryClaim(profile, "loc/1", "fr");
            Assert.NotNull(otherLanguage);
        }
        using var again = PlaceNameClaims.TryClaim(profile, "loc/1", "es");
        Assert.NotNull(again);
    }

    [Fact]
    public void AClaimLeftBehindIsTakenOver()
    {
        var left = PlaceNameClaims.TryClaim(profile, "home", "de");
        Assert.NotNull(left);
        var file = Directory.GetFiles(Path.Combine(profile, "name-lookups")).Single();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - PlaceNameClaims.MaxAge - TimeSpan.FromSeconds(5));
        using var taken = PlaceNameClaims.TryClaim(profile, "home", "de");
        Assert.NotNull(taken);
    }

    public void Dispose()
    {
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
    }
}
