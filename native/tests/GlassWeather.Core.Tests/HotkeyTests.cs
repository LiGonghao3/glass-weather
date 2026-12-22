using GlassWeather.Core.Storage;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class HotkeyTests
{
    [Fact]
    public void ReadsTheConfigValue()
    {
        Assert.Null(Hotkey.From("none"));
        Assert.Equal("Ctrl+Alt+G", Hotkey.From("ctrl+alt+g")!.Label);
        foreach (var other in new[] { null, "", "ctrl+alt+w", "win+x" }) Assert.Equal("Ctrl+Alt+W", Hotkey.From(other)!.Label);
        Assert.Equal((3u, 0x57u), (Hotkey.All[0].Modifiers, Hotkey.All[0].Key));   // what 0.3.0 and earlier registered
        Assert.Equal(Hotkey.All.Count, Hotkey.All.Select(h => (h.Modifiers, h.Key)).Distinct().Count());
        Assert.DoesNotContain(Hotkey.All, h => h.Modifiers == 3 && h.Key is 'Q' or 'E' or 'M');   // @ € µ with AltGr
    }
}
