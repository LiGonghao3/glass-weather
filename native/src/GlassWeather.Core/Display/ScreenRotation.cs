namespace GlassWeather.Core.Display;

/// <summary>
/// Desktop Duplication hands out a rotated screen's image unrotated (in the panel's own orientation), and its changed
/// rectangles too. Quarter turns as in DXGI_MODE_ROTATION, clockwise: 0 none, 1 = 90°, 2 = 180°, 3 = 270°.
/// PS_Crop in Glass.hlsl does the same mapping for single points.
/// </summary>
public static class ScreenRotation
{
    /// <summary>A rectangle of the desktop image (<paramref name="width"/> × <paramref name="height"/>, as the user sees it) in the unrotated image.</summary>
    public static (int Left, int Top, int Right, int Bottom) ToImage(int left, int top, int right, int bottom, int width, int height, int turns) => turns switch
    {
        1 => (top, width - right, bottom, width - left),
        2 => (width - right, height - bottom, width - left, height - top),
        3 => (height - bottom, left, height - top, right),
        _ => (left, top, right, bottom),
    };
}
