namespace GlassWeather.Core.Geo;

// The widget and the settings window both fill in a place's missing names. A claim file in the profile makes sure only
// one of them asks for a given place and language at a time; a claim older than two minutes (a process that died while
// looking up) is taken over.
public static class PlaceNameClaims
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    public static IDisposable? TryClaim(string profile, string id, string lang)
    {
        try
        {
            var dir = Path.Combine(profile, "name-lookups");
            Directory.CreateDirectory(dir);
            var safe = string.Concat((id + "." + lang).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var path = Path.Combine(dir, safe + ".claim");
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxAge) File.Delete(path);
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return new Claim(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed class Claim(string path) : IDisposable
    {
        private int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
