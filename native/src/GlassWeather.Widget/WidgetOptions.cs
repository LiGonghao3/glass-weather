using System.Globalization;
using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

// "normal" (an ordinary window) was removed on 2026-11-21: no use case; old configs and shortcuts fall back to Desktop.
internal enum Layer { Desktop, Top }

internal sealed record GlassStyle(float Blur, float Refraction, float Dispersion, float Tint, float Dark, bool FadeLocked)
{
    public static GlassStyle Default { get; } = new(4, 1, .14f, .07f, .35f, true);
    public static GlassStyle FromConfig(JsonElement glass) => new(
        (float)(glass.Num("blur") ?? 4), (float)(glass.Num("refraction") ?? 1), (float)(glass.Num("dispersion") ?? .14),
        (float)(glass.Num("tint") ?? .07), (float)(glass.Num("dark") ?? .35), glass.Boolean("fadeLocked") != false);
}

internal sealed record WidgetOptions(string Profile, bool Isolated, bool Preview, string? Shots, bool Snapshot, bool? Show,
    Layer? Layer, bool? Locked, bool? ClickThrough, bool ResetPosition, bool? Expanded, POINT? Position,
    int BackgroundFps, int ExitAfterSeconds)
{
    public IReadOnlyList<string> Unknown { get; init; } = [];
    public string? Menu { get; init; }   // --menu=card|tray (debug): open that context menu
    public string? Backdrop { get; init; }   // --backdrop=<24-bit .bmp> (with --shot): render the glass over this picture
    public int BackdropTurns { get; init; }   // --backdrop-turns=1|2|3: hand it over like a screen rotated by 90°, 180°, 270°
    public string? Film { get; init; }   // --film=<json> (with --shot): render an animation frame by frame (GraphicsHost.RenderFilm)
    // --crash=start|ui|thread|native (debug, only with --profile): end the program that way, to test CrashReport
    public string? Crash { get; init; }
    public string? Language { get; init; }   // --lang=<code> (preview/shot): override interface language
    // sent by the settings window to the running widget: --check-update, --apply-update (update and restart), --quit (uninstall)
    public bool CheckUpdate { get; init; }
    public bool ApplyUpdate { get; init; }
    public bool Quit { get; init; }

    public static WidgetOptions Parse(string[] args)
    {
        string? profile = null, shots = null;
        bool? show = null, locked = null, pass = null, expanded = null;
        bool preview = false, reset = false, snapshot = false;
        Layer? layer = null;
        POINT? position = null;
        int fps = 60, exitAfter = 0, turns = 0;
        var unknown = new List<string>();
        string? menu = null, language = null, backdrop = null, film = null, crash = null;
        bool checkUpdate = false, applyUpdate = false, quit = false;
        foreach (var arg in args)
        {
            var pair = arg.Split('=', 2);
            var option = pair[0];
            var value = pair.Length == 2 ? pair[1] : "";
            switch (option)
            {
                case "--profile": profile = FullPath(option, value); break;
                case "--shot": shots = FullPath(option, value); break;
                case "--snapshot": snapshot = true; break;
                case "--preview": preview = true; break;
                case "--show": show = true; break;
                case "--hide": show = false; break;
                case "--layer":
                    layer = value switch { "desktop" or "normal" => Widget.Layer.Desktop, "top" => Widget.Layer.Top,
                        _ => throw new ArgumentException("--layer expects desktop or top") };
                    break;
                case "--position-locked": locked = Flag(option, value); break;
                case "--click-through": pass = Flag(option, value); break;
                case "--expanded": expanded = value.Length == 0 || Flag(option, value); break;
                case "--reset-position": reset = true; break;
                case "--pos":
                    var xy = value.Split(',');
                    if (xy.Length != 2 || !int.TryParse(xy[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ||
                        !int.TryParse(xy[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
                        throw new ArgumentException("--pos expects x,y");
                    position = new() { X = x, Y = y };
                    break;
                case "--bg-fps":
                    if (!int.TryParse(value, out fps) || fps is < 1 or > 240) throw new ArgumentException("--bg-fps expects 1 to 240");
                    break;
                case "--exit-after":
                    if (!int.TryParse(value, out exitAfter) || exitAfter is < 1 or > 3600) throw new ArgumentException("--exit-after expects 1 to 3600 seconds");
                    break;
                case "--menu": menu = value is "tray" ? "tray" : "card"; break;
                case "--backdrop": backdrop = FullPath(option, value); break;
                case "--backdrop-turns": turns = value is "1" or "2" or "3" ? value[0] - '0' : throw new ArgumentException("--backdrop-turns expects 1, 2 or 3"); break;
                case "--crash": crash = value; break;
                case "--film": film = FullPath(option, value); break;
                case "--lang": language = value.Length > 0 ? value : null; break;
                case "--check-update": checkUpdate = true; break;
                case "--apply-update": applyUpdate = true; break;
                case "--quit": quit = true; break;
                default: unknown.Add(arg); break;   // ignored: e.g. an old Electron shortcut passing the repo path
            }
        }

        if ((preview || shots != null) && profile == null) throw new ArgumentException("--preview and --shot require --profile");
        return new(profile ?? Installation.DefaultProfile,
            profile != null, preview, shots, snapshot, show, layer, locked, pass, reset, expanded, position, fps, exitAfter)
        { Unknown = unknown, Menu = menu, Language = language, Backdrop = backdrop, BackdropTurns = turns, Film = film, Crash = profile != null ? crash : null, CheckUpdate = checkUpdate, ApplyUpdate = applyUpdate, Quit = quit };
    }

    public static Layer ReadLayer(string? layer) => layer switch
    {
        "top" => Widget.Layer.Top, _ => Widget.Layer.Desktop
    };

    private static string FullPath(string option, string value) => !string.IsNullOrWhiteSpace(value)
        ? Path.GetFullPath(value) : throw new ArgumentException(option + " requires a directory");
    private static bool Flag(string name, string value) => value switch
    {
        "on" => true, "off" => false, _ => throw new ArgumentException(name + " expects on or off")
    };
}
