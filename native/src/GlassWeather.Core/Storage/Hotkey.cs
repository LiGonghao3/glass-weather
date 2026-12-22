namespace GlassWeather.Core.Storage;

/// <summary>
/// The shortcut that shows and hides the widget from anywhere (config <c>hotkey</c>). Ctrl+Alt is AltGr on many European
/// keyboards, so combinations that type a character on one of ours (Q = @, E = €) are not offered, and one choice has no AltGr.
/// </summary>
public sealed record Hotkey(string Id, string Label, uint Modifiers, uint Key)
{
    /// <summary>The config value for no shortcut.</summary>
    public const string None = "none";
    private const uint Alt = 1, Ctrl = 2, Shift = 4;

    public static IReadOnlyList<Hotkey> All { get; } =
    [
        new("ctrl+alt+w", "Ctrl+Alt+W", Ctrl | Alt, 'W'),
        new("ctrl+alt+g", "Ctrl+Alt+G", Ctrl | Alt, 'G'),
        new("ctrl+alt+h", "Ctrl+Alt+H", Ctrl | Alt, 'H'),
        new("alt+shift+w", "Alt+Shift+W", Alt | Shift, 'W'),
    ];

    /// <summary>The shortcut a config value stands for: null for none, the default for a missing or unknown value.</summary>
    public static Hotkey? From(string? id) => id == None ? null : All.FirstOrDefault(h => h.Id == id) ?? All[0];
}
