using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace GlassWeather.Settings;

// Building blocks shared by the pages. Styles and brushes come from SettingsTheme.xaml / SettingsTheme.cs.
internal static class Ui
{
    internal static void ApplyOpticalFont(TextBlock t, TypeSize size)
    {
        if (size == Ramp.Caption) t.SetResourceReference(TextBlock.FontFamilyProperty, "SmallFont");
        else if (size == Ramp.Subtitle || size == Ramp.Title) t.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
    }

    public static TextBlock Wrap(string text, TypeSize size, string? brush = null, Thickness? margin = null, double lineHeight = 1.45)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0),
            LineHeight = Math.Round(size * lineHeight), LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        ApplyOpticalFont(t, size);
        if (brush != null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    /// <summary>Secondary text under a control or a row (one line, by design/copy.md).</summary>
    public static TextBlock Hint(string text, Thickness? margin = null) => Wrap(text, Ramp.Caption, "Fg2", margin ?? new(0, 4, 0, 0));

    public static TextBlock Hint(params Inline[] inlines)
    {
        var t = Hint("");
        t.Inlines.Clear();
        t.Inlines.AddRange(inlines);
        return t;
    }

    public static Run Run(string text) => new(text);

    public static Hyperlink Link(string text, string url)
    {
        var link = new Hyperlink(new Run(text));
        link.Click += (_, _) => { if (url.StartsWith("https://", StringComparison.Ordinal)) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); };
        return link;
    }

    public static TextBlock Small(string text)
    {
        var t = new TextBlock { Text = text, FontSize = Ramp.Caption, TextTrimming = TextTrimming.CharacterEllipsis };
        ApplyOpticalFont(t, Ramp.Caption);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        return t;
    }

    public static TextBox Input(string placeholder) => new() { Tag = placeholder };

    /// <summary>An on/off switch (CheckBox in the "Toggle" style). The knob slides between the ends on the fast-out curve
    /// (design/foundations.md section 3a); it is placed without motion when the switch first appears.</summary>
    public static CheckBox Toggle(FrameworkElement owner)
    {
        var box = new CheckBox { Style = (Style)owner.FindResource("Toggle"), VerticalAlignment = VerticalAlignment.Center };
        var move = new TranslateTransform();
        double Target() => box.IsChecked == true ? ToggleTravel : 0;
        // placed once, at the first layout (the screenshot tool never raises Loaded); a switch moved to a rebuilt row
        // (SourcesPage) keeps its template and transform, so a slide under way goes on
        var placed = false;
        box.SizeChanged += (_, _) =>
        {
            if (placed || box.Template.FindName("Knob", box) is not FrameworkElement knob) return;
            placed = true;
            knob.RenderTransform = move;
            move.X = Target();
        };
        void Slide()
        {
            if (!placed || !SystemParameters.ClientAreaAnimation) { move.BeginAnimation(TranslateTransform.XProperty, null); move.X = Target(); return; }
            // from wherever the knob is now (also mid-slide), so quick double clicks do not jump
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(Target(), Motion.Toggle) { EasingFunction = Motion.FastOutEase });
        }
        box.Checked += (_, _) => Slide();
        box.Unchecked += (_, _) => Slide();
        return box;
    }

    private const double ToggleTravel = 20;   // 40 track − 2 × 4 inset − 12 knob

    public static TextBlock StatusLine()
    {
        var t = new TextBlock { FontSize = Ramp.Caption, Margin = new(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        ApplyOpticalFont(t, Ramp.Caption);
        return t;
    }

    public static void Status(TextBlock t, string text, string brush)
    {
        t.Text = text;
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        t.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public static ComboBox Select(params (string Value, string Text)[] options)
    {
        var box = new ComboBox { MinWidth = 140, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (value, text) in options) box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        box.SelectedIndex = 0;
        return box;
    }

    public static void Select(ComboBox box, string value)
    {
        foreach (ComboBoxItem item in box.Items) if (item.Tag as string == value) { box.SelectedItem = item; return; }
    }

    public static string? Value(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    public static WrapPanel Row(params FrameworkElement[] items)
    {
        var row = new WrapPanel { Margin = new(0, 8, -8, 0) };
        foreach (var item in items)
        {
            item.Margin = new(0, 0, 8, 0);
            item.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(item);
        }
        return row;
    }

    /// <summary>The first element takes the rest of the line, the second stays on its right.</summary>
    public static Grid FillRow(FrameworkElement fill, FrameworkElement right)
    {
        var g = new Grid { Margin = new(0, 8, 0, 0) };
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 160 });
        g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        fill.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        Put(g, fill, 0, new(0, 0, 8, 0));
        Put(g, right, 1, new(0));
        return g;
    }

    public static void Put(Grid g, UIElement e, int column, Thickness margin)
    {
        if (e is FrameworkElement f) f.Margin = margin;
        Grid.SetColumn(e, column);
        g.Children.Add(e);
    }

    /// <summary>A label above a control, with an optional line under it.</summary>
    public static StackPanel Field(string title, FrameworkElement control, params Inline[] sub)
    {
        var p = new StackPanel { Margin = new(0, 10, 0, 0) };
        var label = new TextBlock { Text = title, FontSize = Ramp.Caption };
        ApplyOpticalFont(label, Ramp.Caption);
        label.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        p.Children.Add(label);
        control.Margin = new(0, 4, 0, 0);
        p.Children.Add(control);
        if (sub.Length > 0)
        {
            var t = Wrap("", Ramp.Caption, "Fg2", new(0, 3, 0, 0));
            t.Inlines.Clear();
            t.Inlines.AddRange(sub);
            p.Children.Add(t);
        }
        return p;
    }

    /// <summary>Page heading.</summary>
    public static TextBlock Title(FrameworkElement owner, string text) => new()
    {
        Text = text, FontFamily = (FontFamily)owner.FindResource("DisplayFont"), FontSize = Ramp.Title, FontWeight = FontWeights.SemiBold, Margin = new(2, 0, 2, 16),
    };

    /// <summary>A group: a small heading and a card. Add rows with <see cref="Add"/>.</summary>
    public static StackPanel Group(Panel page, string? title)
    {
        var host = new StackPanel { Margin = new(0, 0, 0, 18) };
        if (title != null)
            host.Children.Add(new TextBlock { Text = title, FontSize = Ramp.Body, FontWeight = FontWeights.SemiBold, Margin = new(2, 0, 2, 7) });
        var rows = new StackPanel();
        var card = new Border { Child = rows, BorderThickness = new(1), CornerRadius = Radii.Card };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        host.Children.Add(card);
        page.Children.Add(host);
        return rows;
    }

    /// <summary>Lets a row fade, then closes the gap; the caller removes it (or rebuilds the list) afterwards.</summary>
    public static Task FadeOut(FrameworkElement row)
    {
        if (row.ActualHeight <= 0 || !SystemParameters.ClientAreaAnimation) return Task.CompletedTask;
        var done = new TaskCompletionSource();
        row.IsHitTestVisible = false;
        row.ClipToBounds = true;
        row.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, Motion.RemoveFade) { EasingFunction = Motion.FastOutEase });
        var close = new DoubleAnimation(row.ActualHeight, 0, Motion.RemoveClose) { BeginTime = Motion.RemoveCloseDelay, EasingFunction = Motion.FastOutEase };
        close.Completed += (_, _) => done.TrySetResult();
        row.BeginAnimation(FrameworkElement.HeightProperty, close);
        return done.Task;
    }

    /// <summary>Adds a row to a group, with a divider above every row but the first.</summary>
    public static T Add<T>(StackPanel group, T content, Thickness? padding = null) where T : UIElement
    {
        var row = new Border { Child = content, Padding = padding ?? new(16, 12, 16, 12), BorderThickness = new(0, group.Children.Count == 0 ? 0 : 1, 0, 0) };
        row.SetResourceReference(Border.BorderBrushProperty, "Line");
        group.Children.Add(row);
        return content;
    }

    /// <summary>Win11-style setting: name (and an optional line) on the left, the control on the right.</summary>
    public static Grid Setting(string title, FrameworkElement? control, TextBlock? description = null, double indent = 0)
    {
        var g = new Grid { Margin = new(indent, 0, 0, 0), MinHeight = 32 };
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (description != null) { description.Margin = new(0, 2, 0, 0); left.Children.Add(description); }
        Put(g, left, 0, new(0, 0, 16, 0));
        if (control != null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            Put(g, control, 1, new(0));
        }
        return g;
    }

    /// <summary>Text tabs over a hairline; the 2 px accent underline is one bar that slides to the selected tab.</summary>
    public static Border Tabs(FrameworkElement owner, IEnumerable<(string Id, string Label)> tabs, string selected, Action<string> onSelect)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var overlay = new Canvas { IsHitTestVisible = false };
        var underline = new Border { Height = TabUnderline, Visibility = Visibility.Hidden };
        underline.SetResourceReference(Border.BackgroundProperty, "Accent");
        overlay.Children.Add(underline);
        var slide = new SlidingIndicator(underline, Orientation.Horizontal);
        void Place(FrameworkElement tab, bool animate, bool relayout = false)
        {
            if (tab.ActualWidth == 0) return;   // not laid out yet; SizeChanged places it
            var at = tab.TranslatePoint(new Point(0, 0), overlay);
            Canvas.SetTop(underline, at.Y + tab.ActualHeight - TabUnderline);
            if (relayout) slide.Retarget(at.X, tab.ActualWidth);
            else slide.MoveTo(at.X, tab.ActualWidth, animate);
        }
        var group = Guid.NewGuid().ToString("N");
        foreach (var (id, label) in tabs)
        {
            var tab = new RadioButton { Content = label, GroupName = group, IsChecked = id == selected, Style = (Style)owner.FindResource("TabButton") };
            var value = id;
            tab.Checked += (_, _) => { Place(tab, animate: true); onSelect(value); };
            // placed once laid out; any tab changing width (the selected one turns SemiBold, the old one back) moves the
            // selected tab's place, and a slide under way follows it
            tab.SizeChanged += (_, _) => { if (row.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true) is { } on) Place(on, false, relayout: true); };
            tab.Loaded += (_, _) => { if (tab.IsChecked == true) Place(tab, animate: false); };
            row.Children.Add(tab);
        }
        var grid = new Grid();
        grid.Children.Add(row);
        grid.Children.Add(overlay);
        var border = new Border { Child = grid, BorderThickness = new(0, 0, 0, 1), Margin = new(0, 0, 0, 2) };
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        return border;
    }

    private const double TabUnderline = 2;

    /// <summary>A collapsed section, as a Windows 11 expander: the whole header row is the button, a chevron on the right
    /// turns over when it opens, and the content slides open (design/foundations.md section 3.5). Add it to a group row
    /// without padding (<c>Add(group, Details(...), new(0))</c>): the header and body carry their own.</summary>
    public static StackPanel Details(FrameworkElement owner, string summary, params UIElement[] content)
    {
        var panel = new StackPanel();
        var body = new StackPanel { Margin = new(16, 0, 16, 14) };
        foreach (var c in content) body.Children.Add(c);
        var clip = new Border { Child = body, ClipToBounds = true, Visibility = Visibility.Collapsed };
        var turn = new RotateTransform();
        var chevron = new TextBlock { Text = "\uE70D", FontFamily = SettingsContext.IconFont, FontSize = Ramp.IconSmall, VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = turn, RenderTransformOrigin = new(.5, .5) };
        var title = new TextBlock { Text = summary, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var row = new Grid();
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Put(row, title, 0, new(0, 0, 12, 0));
        Put(row, chevron, 1, new(0));
        var head = new Button { Style = (Style)owner.FindResource("ExpanderHeader"), Content = row };
        var open = false;
        head.Click += (_, _) =>
        {
            open = !open;
            System.Windows.Automation.AutomationProperties.SetItemStatus(head, open ? "expanded" : "collapsed");
            var animate = SystemParameters.ClientAreaAnimation;
            turn.BeginAnimation(RotateTransform.AngleProperty, animate ? new DoubleAnimation(open ? 180 : 0, Motion.Expand) { EasingFunction = Motion.FastOutEase } : null);
            if (!animate) turn.Angle = open ? 180 : 0;
            clip.BeginAnimation(FrameworkElement.HeightProperty, null);
            if (open)
            {
                if (!animate) { clip.ClearValue(FrameworkElement.HeightProperty); clip.Visibility = Visibility.Visible; return; }
                // lay it out shut first, so the content is measured at the width it will really have
                clip.Height = 0;
                clip.Visibility = Visibility.Visible;
                clip.UpdateLayout();
                body.Measure(new Size(clip.ActualWidth, double.PositiveInfinity));
                var to = body.DesiredSize.Height;   // DesiredSize includes the margin
                var grow = new DoubleAnimation(0, to, Motion.Expand) { EasingFunction = Motion.FastOutEase };
                grow.Completed += (_, _) => { if (open) { clip.BeginAnimation(FrameworkElement.HeightProperty, null); clip.ClearValue(FrameworkElement.HeightProperty); } };
                clip.BeginAnimation(FrameworkElement.HeightProperty, grow);
                body.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Motion.PageFade));
            }
            else
            {
                if (!animate) { clip.Visibility = Visibility.Collapsed; return; }
                var shrink = new DoubleAnimation(clip.ActualHeight, 0, Motion.Collapse) { EasingFunction = Motion.FastOutEase };
                shrink.Completed += (_, _) => { if (!open) clip.Visibility = Visibility.Collapsed; };
                clip.BeginAnimation(FrameworkElement.HeightProperty, shrink);
            }
        };
        panel.Children.Add(head);
        panel.Children.Add(clip);
        return panel;
    }

    public static Border Chip(string text)
    {
        var t = new TextBlock { Text = text, FontSize = Ramp.Caption };
        ApplyOpticalFont(t, Ramp.Caption);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        var b = new Border { Child = t, CornerRadius = Radii.Control, Padding = new(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, "Hover");
        return b;
    }

    public static TextBlock Cell(string text, string? brush = null, TypeSize? size = null, bool bold = false)
    {
        var s = size ?? Ramp.Caption;
        var t = new TextBlock { Text = text, FontSize = s, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        ApplyOpticalFont(t, s);
        if (brush != null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    /// <summary>A compact slider line for dense lists (the weight multipliers): small label, slider, value. Saves 120 ms
    /// after the last move. Rows are 28 px (the 24 px track plus 2 px each way) so stacked thumbs and their shadows
    /// keep clear of each other.</summary>
    public static Grid SliderRow(SettingsContext ctx, string label, double min, double max, double step, double value, Func<double, Task> onChange)
    {
        var g = new Grid { Margin = new(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new() { Width = new(170) });
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(40) });
        var (slider, output) = SliderParts(ctx, min, max, step, value, onChange);
        var name = new TextBlock { Text = label, FontSize = Ramp.Caption, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = label };
        ApplyOpticalFont(name, Ramp.Caption);
        Put(g, name, 0, new(0, 0, 10, 0));
        Put(g, slider, 1, new(0, 0, 10, 0));
        Put(g, output, 2, new(0));
        return g;
    }

    /// <summary>A slider as a setting of its own (one group row): the name at body size on the left, the value and a
    /// fixed-width slider on the right, like the other settings rows.</summary>
    public static Grid SliderSetting(SettingsContext ctx, string label, double min, double max, double step, double value, Func<double, Task> onChange)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new() { Width = new(240) });
        var (slider, output) = SliderParts(ctx, min, max, step, value, onChange);
        var name = new TextBlock { Text = label, FontSize = Ramp.Body, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = label };
        output.MinWidth = 40;
        output.TextAlignment = TextAlignment.Right;
        Put(g, name, 0, new(0, 0, 16, 0));
        Put(g, output, 1, new(0, 0, 12, 0));
        Put(g, slider, 2, new(0));
        return g;
    }

    private static (Slider Slider, TextBlock Output) SliderParts(SettingsContext ctx, double min, double max, double step, double value, Func<double, Task> onChange)
    {
        var output = new TextBlock { Text = Js(value), FontSize = Ramp.Caption, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        ApplyOpticalFont(output, Ramp.Caption);
        output.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, SmallChange = step, LargeChange = step, TickFrequency = step, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        debounce.Tick += async (_, _) => { debounce.Stop(); await ctx.Safe(() => onChange(Math.Round(Math.Round(slider.Value / step) * step, 4))); };
        slider.ValueChanged += (_, e) =>
        {
            output.Text = Js(Math.Round(e.NewValue, 4));
            if (ctx.Rendering) return;
            debounce.Stop(); debounce.Start();
        };
        return (slider, output);
    }

    /// <summary>A number as JavaScript prints it (13.7, -103, 0.14), for slider values.</summary>
    public static string Js(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);
}

/// <summary>The fills a button cross-fades to on hover and press (SettingsTheme.xaml, the Button template). Set per
/// button style: standard, subtle (ghost, icon, star) and accent.</summary>
public static class ButtonLook
{
    public static readonly DependencyProperty HoverFillProperty =
        DependencyProperty.RegisterAttached("HoverFill", typeof(Brush), typeof(ButtonLook), new(Brushes.Transparent));
    public static readonly DependencyProperty PressedFillProperty =
        DependencyProperty.RegisterAttached("PressedFill", typeof(Brush), typeof(ButtonLook), new(Brushes.Transparent));

    public static Brush GetHoverFill(DependencyObject o) => (Brush)o.GetValue(HoverFillProperty);
    public static void SetHoverFill(DependencyObject o, Brush value) => o.SetValue(HoverFillProperty, value);
    public static Brush GetPressedFill(DependencyObject o) => (Brush)o.GetValue(PressedFillProperty);
    public static void SetPressedFill(DependencyObject o, Brush value) => o.SetValue(PressedFillProperty, value);
}
