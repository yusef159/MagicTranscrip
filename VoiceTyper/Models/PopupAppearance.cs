namespace VoiceTyper.Models;

public enum PopupPosition
{
    BottomCenter,
    BottomLeft,
    BottomRight,
    TopCenter,
    TopLeft,
    TopRight
}

public sealed record PopupAppearance
{
    public const int MinimumSize = 65;
    public const int MaximumSize = 160;
    public const int MinimumOpacity = 55;

    public int SizePercent { get; init; } = 100;
    public int OpacityPercent { get; init; } = 100;
    public PopupPosition Position { get; init; }
    public string? BackgroundColor { get; init; }
    public string? WaveformColor { get; init; }

    public PopupAppearance Normalize() => this with
    {
        SizePercent = Math.Clamp(SizePercent, MinimumSize, MaximumSize),
        OpacityPercent = Math.Clamp(OpacityPercent, MinimumOpacity, 100),
        Position = Enum.IsDefined(Position) ? Position : PopupPosition.BottomCenter,
        BackgroundColor = NormalizeColor(BackgroundColor),
        WaveformColor = NormalizeColor(WaveformColor)
    };

    private static string? NormalizeColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit)
            ? value.ToUpperInvariant()
            : null;
}
