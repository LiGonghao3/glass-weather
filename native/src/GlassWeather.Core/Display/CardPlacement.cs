namespace GlassWeather.Core.Display;

/// <summary>Where the opened card goes on its screen. Tops, bottoms and results are physical pixels, card heights are logical.</summary>
public static class CardPlacement
{
    /// <summary>Kept free above and below an opened card.</summary>
    public const float Margin = 8;

    /// <summary>The opened card's height: <paramref name="full"/>, or less where the work area (screen without the taskbar)
    /// is lower. The rest of the panel is reached by scrolling.</summary>
    public static float OpenHeight(int workHeight, float scale, float full, float least) =>
        Math.Clamp(MathF.Floor(workHeight / scale) - 2 * Margin, least, full);

    /// <summary>The card's top once opened: unchanged, or moved up as far as its bottom needs.</summary>
    public static float OpenTop(float top, float height, int workTop, int workBottom, float scale) =>
        top + height * scale <= workBottom - Margin * scale ? top
            : MathF.Max(workTop + Margin * scale, workBottom - (Margin + height) * scale);

    /// <summary>The card's top on the way between its place and its opened place, in step with its height.</summary>
    public static float SlideTop(float rest, float open, float height, float compact, float full) =>
        full <= compact ? rest : rest + (open - rest) * Math.Clamp((height - compact) / (full - compact), 0, 1);
}
