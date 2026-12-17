namespace Lowbeam.App;

/// <summary>Live picture settings, every value 0 to 100 where 0 is "untouched".</summary>
internal sealed record PictureLook(
    double Shadows,
    double Brightness,
    double Contrast,
    double Colour,
    double Grain,
    double Sharp,
    double Banding = 0,
    double Clarity = 0,
    double Temp = 0,
    double Tint = 0,
    double Hue = 0)
{
    internal static readonly PictureLook Neutral = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    internal bool IsNeutral => this == Neutral;
}
