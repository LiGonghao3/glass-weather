using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlassWeather.Core;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;

namespace GlassWeather.Settings;

/// <summary>What every page shares: the config store, the weather cache, saving and error handling.</summary>
internal sealed class SettingsContext(ConfigStore config, bool offscreen, Window window) : IDisposable
{
    private readonly CancellationTokenSource stop = new();

    public ConfigStore Config { get; } = config;
    public bool Offscreen { get; } = offscreen;
    public Window Window { get; } = window;
    public WeatherClient Weather { get; } = new();
    public CancellationToken Token => stop.Token;
    public JsonElement Cfg => Config.Data;
    public JsonElement Cache { get; private set; }
    public Units Units => Units.From(Cfg.Get("units"), Units.Auto(Cfg.Text("language")));

    /// <summary>True while a page fills its controls, so their change events don't save.</summary>
    public bool Rendering { get; set; }

    /// <summary>Called after a save that changes what pages show.</summary>
    public event Action? Saved;

    /// <summary>Shows an error that has no status line of its own.</summary>
    public Action<string>? ShowError { get; set; }

    /// <summary>Shows the window's own confirmation dialog (title, message, action label); set by the window.</summary>
    public Func<string, string, string, Task<bool>>? Confirmer { get; set; }

    /// <summary>The confirmation dialog with a check box under the message; set by the window.</summary>
    public Func<string, string, string, string, Task<(bool Ok, bool Option)>>? OptionConfirmer { get; set; }

    /// <summary>Asks before an action, with an option the user can tick (off by default). Offscreen renders never go ahead.</summary>
    public Task<(bool Ok, bool Option)> ConfirmOption(string title, string message, string action, string option) =>
        Offscreen ? Task.FromResult((false, false)) : OptionConfirmer?.Invoke(title, message, action, option) ?? Task.FromResult((false, false));

    /// <summary>Asks before an action. Offscreen renders have nobody to ask and go ahead; without a dialog, nothing happens.</summary>
    public Task<bool> Confirm(string title, string message, string action) =>
        Offscreen ? Task.FromResult(true) : Confirmer?.Invoke(title, message, action) ?? Task.FromResult(false);

    public async Task Save<T>(T patch, bool render = true)
    {
        await Config.SetAsync(WeatherJson.ToJson(patch), Token);
        if (render) Saved?.Invoke();
    }

    /// <summary>Re-renders the pages without saving (after an import).</summary>
    public void Refresh() => Saved?.Invoke();

    public async Task Safe(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException
            or HttpRequestException or QWeatherException or System.ComponentModel.Win32Exception)
        {
            ShowError?.Invoke(EngineText.Error(e.Message));
        }
    }

    public string? HomeId()
    {
        var list = Cfg.Get("locations").Rows().ToArray();
        var home = Cfg.Text("homeId");
        return list.Any(l => l.Text("id") == home) ? home : list.FirstOrDefault().Text("id");
    }

    public void LoadCache()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Config.Profile, "weather-cache.json")));
            Cache = doc.RootElement.Clone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    /// <summary>A button that runs an async action, disabled while it runs.</summary>
    public Button Button(string text, Func<Task> action, string? style = null)
    {
        var b = new Button { Content = text };
        if (style != null) b.Style = (Style)Window.FindResource(style);
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await Safe(action); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    /// <summary>A small icon button (Segoe Fluent Icons glyph) with a tooltip.</summary>
    public Button IconButton(string glyph, string tip, Func<Task> action)
    {
        var b = Button(glyph, action, "IconButton");
        b.ToolTip = tip;
        return b;
    }

    public static FontFamily IconFont { get; } = new(UiFonts.IconStack);

    /// <summary>A source's name in the current language (`src.{id}`), else the engine's label.</summary>
    public static string SourceName(string? id, string? label) => (id != null ? Tr.Maybe("src." + id) : null) ?? label ?? id ?? "";

    public void Dispose()
    {
        stop.Cancel();
        stop.Dispose();
    }
}

/// <summary>One page of the settings window.</summary>
internal abstract class Page(SettingsContext ctx)
{
    private StackPanel? view;
    protected SettingsContext Ctx { get; } = ctx;
    protected JsonElement Cfg => Ctx.Cfg;
    protected Window Owner => Ctx.Window;

    public bool IsBuilt => view != null;

    public StackPanel View
    {
        get
        {
            if (view != null) return view;
            view = new StackPanel();
            Build(view);
            Render();
            return view;
        }
    }

    protected abstract void Build(StackPanel page);

    /// <summary>Fills the controls from the config (and cache). Called after every save and config change.</summary>
    public virtual void Render() { }

    /// <summary>The widget wrote a new weather cache.</summary>
    public virtual void CacheChanged() { }

    protected Button Btn(string text, Func<Task> action, string? style = null) => Ctx.Button(text, action, style);

    /// <summary>Runs a fill of the controls without triggering their save handlers.</summary>
    protected void Quiet(Action fill)
    {
        var was = Ctx.Rendering;
        Ctx.Rendering = true;
        try { fill(); }
        finally { Ctx.Rendering = was; }
    }
}
