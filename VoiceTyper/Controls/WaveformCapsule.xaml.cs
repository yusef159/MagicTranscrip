using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using VoiceTyper.Models;
using VoiceTyper.Services;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;
using UserControl = System.Windows.Controls.UserControl;

namespace VoiceTyper.Controls;

public partial class WaveformCapsule : UserControl
{
    private static readonly Color LightInk = Color.FromRgb(26, 26, 27);
    private static readonly Color DarkInk = Color.FromRgb(245, 243, 255);
    private readonly SolidColorBrush _background = new();
    private readonly SolidColorBrush _rim = new();
    private readonly SolidColorBrush _ink = new();
    private readonly (ScaleTransform Scale, SolidColorBrush Fill)[] _bars =
        new (ScaleTransform, SolidColorBrush)[MicrophoneSpectrum.BandCount];

    public SolidColorBrush Accent { get; } = new();
    public Color BackgroundColor => _background.Color;
    public Color WaveformColor => _ink.Color;
    public double DisplayWidth => Surface.Width * LayoutScale.ScaleX;
    public double DisplayHeight => Surface.Height * LayoutScale.ScaleY;

    public WaveformCapsule()
    {
        InitializeComponent();
        Body.Background = _background;
        Body.BorderBrush = _rim;
        for (var i = 0; i < _bars.Length; i++)
        {
            var scale = new ScaleTransform();
            var fill = new SolidColorBrush();
            var bar = new Rectangle
            {
                Width = 3.5,
                Height = Waveform.Height,
                RadiusX = 1.75,
                RadiusY = 1.75,
                Fill = fill,
                RenderTransform = scale,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            Canvas.SetLeft(bar, (Waveform.Width - bar.Width) * i / (_bars.Length - 1));
            Waveform.Children.Add(bar);
            _bars[i] = (scale, fill);
        }
    }

    public void ApplyAppearance(PopupAppearance appearance, bool darkMode, bool animate = false)
    {
        LayoutScale.ScaleX = LayoutScale.ScaleY = appearance.SizePercent / 100.0;
        Opacity = appearance.OpacityPercent / 100.0;

        var background = ReadColor(appearance.BackgroundColor)
            ?? (darkMode ? Color.FromRgb(24, 25, 35) : Color.FromRgb(255, 254, 240));
        var darkBackground = appearance.BackgroundColor is null
            ? darkMode
            : 0.2126 * background.ScR + 0.7152 * background.ScG + 0.0722 * background.ScB < 0.18;
        var waveform = ReadColor(appearance.WaveformColor);
        var ink = waveform ?? (darkBackground ? DarkInk : LightInk);
        var accent = appearance.BackgroundColor is null && waveform is null
            ? darkBackground ? Color.FromRgb(189, 173, 255) : Color.FromRgb(99, 71, 188)
            : ink;
        SetBrushColor(_background, background, animate);
        SetBrushColor(_rim, darkBackground ? Color.FromRgb(221, 222, 236) : LightInk, animate);
        SetBrushColor(_ink, ink, animate);
        SetBrushColor(Accent, accent, animate);
    }

    public void DrawSweep(double time, bool useAccent = true)
    {
        for (var i = 0; i < _bars.Length; i++)
        {
            var crest = (1 + Math.Cos(i * 0.73 - time * 8)) / 2;
            DrawBar(i, crest * crest, useAccent);
        }
    }

    public void DrawBar(int index, double activity, bool useAccent)
    {
        var (scale, fill) = _bars[index];
        var heightLimit = index == 0 || index == _bars.Length - 1 ? 22 : Waveform.Height;
        scale.ScaleY = (3.5 + (heightLimit - 3.5) * activity) / Waveform.Height;
        var tint = useAccent ? 0.28 + 0.72 * activity : 0;
        fill.Color = Color.Add(_ink.Color * (float)(1 - tint), Accent.Color * (float)tint);
    }

    public static (HorizontalAlignment Horizontal, VerticalAlignment Vertical) GetAlignment(PopupPosition position) =>
        position switch
        {
            PopupPosition.BottomLeft => (HorizontalAlignment.Left, VerticalAlignment.Bottom),
            PopupPosition.BottomRight => (HorizontalAlignment.Right, VerticalAlignment.Bottom),
            PopupPosition.TopLeft => (HorizontalAlignment.Left, VerticalAlignment.Top),
            PopupPosition.TopRight => (HorizontalAlignment.Right, VerticalAlignment.Top),
            PopupPosition.TopCenter => (HorizontalAlignment.Center, VerticalAlignment.Top),
            _ => (HorizontalAlignment.Center, VerticalAlignment.Bottom)
        };

    internal static void SetBrushColor(SolidColorBrush brush, Color next, bool animate)
    {
        var previous = brush.Color;
        brush.Color = next;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, animate
            ? new ColorAnimation(previous, next, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop
            }
            : null);
    }

    private static Color? ReadColor(string? hex) =>
        hex is null ? null : (Color)ColorConverter.ConvertFromString(hex);
}
