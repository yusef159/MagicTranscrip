using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VoiceTyper.Controls;
using VoiceTyper.Models;
using VoiceTyper.Services;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Screen = System.Windows.Forms.Screen;

namespace VoiceTyper;

public partial class QuestionAnswerWindow : Window
{
    private const int ExtendedWindowStyle = -20;
    private const int TransparentWindow = 0x20;
    private readonly float[] _inputBands = new float[MicrophoneSpectrum.BandCount];
    private readonly double[] _displayBands = new double[MicrophoneSpectrum.BandCount];
    private readonly Stopwatch _waveformClock = new();
    private readonly DispatcherTimer _waveformTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly MicrophoneSpectrum _spectrum;
    private readonly OutsideClickMonitor _outsideClicks = new();
    private Screen? _targetScreen;
    private PopupAppearance _appearance;
    private bool _darkMode;
    private string _answer = "";
    private bool _muted;
    private bool _askingQuestion;
    private bool _transcribing;
    private int _displayVersion;

    public IReadOnlyDictionary<string, SolidColorBrush> PopupTheme { get; } = new Dictionary<string, SolidColorBrush>
    {
        ["Surface"] = new(),
        ["Rim"] = new(),
        ["Ink"] = new(),
        ["Accent"] = new(),
        ["Muted"] = new(),
        ["Button"] = new(),
        ["ButtonHover"] = new()
    };

    public string Answer => _answer;

    public event Action? Dismissed;
    public event Action<bool>? MuteChanged;

    internal QuestionAnswerWindow(MicrophoneSpectrum spectrum, bool darkMode, PopupAppearance appearance)
    {
        _spectrum = spectrum;
        _appearance = appearance;
        InitializeComponent();
        SetTheme(darkMode);
        _waveformTimer.Tick += (_, _) => DrawWaveform(_waveformClock.Elapsed.TotalSeconds);

        _outsideClicks.ClickedOutside += () =>
        {
            var version = _displayVersion;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible && version == _displayVersion)
                    Dismiss();
            });
        };
        IsVisibleChanged += (_, _) =>
        {
            _displayVersion++;
            if (IsVisible)
                return;

            _outsideClicks.Dispose();
            StopWaveform();
            SetThinking(false);
        };
    }

    public void SetTheme(bool darkMode)
    {
        _darkMode = darkMode;
        var animate = IsVisible && SystemParameters.ClientAreaAnimation;
        SetColor("Surface", darkMode ? "#181923" : "#FFFEF0", animate);
        SetColor("Rim", darkMode ? "#DDDEEC" : "#1A1A1B", animate);
        SetColor("Ink", darkMode ? "#F5F3FF" : "#1A1A1B", animate);
        SetColor("Accent", darkMode ? "#BDADFF" : "#6347BC", animate);
        SetColor("Muted", darkMode ? "#B8B5CB" : "#5B5465", animate);
        SetColor("Button", darkMode ? "#2E2C40" : "#EFEDDE", animate);
        SetColor("ButtonHover", darkMode ? "#413A5A" : "#E6DFF5", animate);
        WaveformView.ApplyAppearance(_appearance, darkMode, animate);
        if (IsVisible && !_waveformTimer.IsEnabled && Capsule.IsVisible)
            DrawWaveform(0);
    }

    private void SetColor(string key, string hex, bool animate)
    {
        var next = (Color)ColorConverter.ConvertFromString(hex);
        WaveformCapsule.SetBrushColor(PopupTheme[key], next, animate);
    }

    public void SetPopupAppearance(PopupAppearance appearance)
    {
        _appearance = appearance;
        WaveformView.ApplyAppearance(appearance, _darkMode);
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        MuteButton.Content = muted ? "Muted" : "Sound on";
        var action = muted ? "Unmute and read answer aloud" : "Mute spoken answers";
        MuteButton.ToolTip = action;
        AutomationProperties.SetName(MuteButton, action);
        AutomationProperties.SetItemStatus(MuteButton, muted ? "Muted" : "Sound on");
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        SetMuted(!_muted);
        MuteChanged?.Invoke(_muted);
    }

    public void ShowListening(bool askingQuestion)
    {
        _targetScreen = Screen.FromHandle(GetForegroundWindow());
        Hide();
        _askingQuestion = askingQuestion;
        _transcribing = false;
        Array.Clear(_displayBands);
        _answer = "";
        CopyButton.IsEnabled = false;
        CopyButton.Content = "Copy";
        AnswerCard.Visibility = Visibility.Collapsed;
        Capsule.Visibility = Visibility.Visible;
        var (_, vertical) = WaveformCapsule.GetAlignment(_appearance.Position);
        var atTop = vertical == VerticalAlignment.Top;
        Capsule.VerticalAlignment = vertical;
        Capsule.Margin = atTop ? new Thickness(0, 6, 0, 0) : new Thickness(0, 0, 0, 6);
        QuestionHalo.CornerRadius = new CornerRadius(WaveformView.DisplayHeight / 2 + 3);
        AutomationProperties.SetName(this, askingQuestion ? "Listening to your question" : "Recording dictation");

        var handle = PositionPopup(WaveformView.DisplayWidth + 24, WaveformView.DisplayHeight + 24);
        SetClickThrough(handle, true);
        DrawWaveform(0);
        Animate(Capsule, OpacityProperty, 0, 1, 180);
        Animate(CapsuleScale, ScaleTransform.ScaleXProperty, 0.82, 1, 260);
        Animate(CapsuleScale, ScaleTransform.ScaleYProperty, 0.82, 1, 260);
        if (askingQuestion)
        {
            Animate(QuestionHalo, OpacityProperty, 0.65 * WaveformView.Opacity, 0, 460);
            Animate(HaloScale, ScaleTransform.ScaleXProperty, 0.96, 1.10, 460);
            Animate(HaloScale, ScaleTransform.ScaleYProperty, 0.96, 1.16, 460);
        }
        else
        {
            QuestionHalo.BeginAnimation(OpacityProperty, null);
        }
        Show();

        if (askingQuestion)
            _outsideClicks.Start(handle);
        _waveformTimer.Start();
    }

    public void ShowTranscribing()
    {
        if (!Capsule.IsVisible)
            return;

        _transcribing = true;
        _waveformClock.Restart();
        if (!SystemParameters.ClientAreaAnimation)
            _waveformTimer.Stop();
        DrawWaveform(0);
        AutomationProperties.SetName(this, _askingQuestion ? "Transcribing your question" : "Processing dictation");
    }

    private void DrawWaveform(double time)
    {
        if (_transcribing)
        {
            WaveformView.DrawSweep(time);
            return;
        }

        var loudness = _spectrum.CopyLevelsTo(_inputBands);
        for (var i = 0; i < _inputBands.Length; i++)
        {
            var center = Math.Sin(Math.PI * i / (_inputBands.Length - 1));
            var height = loudness * (0.30 + 0.30 * center + 0.40 * _inputBands[i]);
            var change = height - _displayBands[i];
            _displayBands[i] += change * (change > 0 ? 0.85 : 0.35);
            WaveformView.DrawBar(i, _displayBands[i], _askingQuestion);
        }
    }

    private void StopWaveform()
    {
        _waveformTimer.Stop();
        _waveformClock.Reset();
    }

    private IntPtr PositionPopup(double width, double height)
    {
        // Convert the foreground monitor's work area to WPF units without activating the popup.
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var transform = HwndSource.FromHwnd(handle)!.CompositionTarget.TransformFromDevice;
        var area = _targetScreen!.WorkingArea;
        var topLeft = transform.Transform(new Point(area.Left, area.Top));
        var bottomRight = transform.Transform(new Point(area.Right, area.Bottom));
        Width = Math.Min(width, bottomRight.X - topLeft.X);
        Height = Math.Min(height, bottomRight.Y - topLeft.Y);
        var (horizontal, vertical) = WaveformCapsule.GetAlignment(_appearance.Position);
        var freeWidth = bottomRight.X - topLeft.X - Width;
        var freeHeight = bottomRight.Y - topLeft.Y - Height;
        var horizontalOffset = horizontal switch
        {
            HorizontalAlignment.Left => Math.Min(16, freeWidth),
            HorizontalAlignment.Right => Math.Max(0, freeWidth - 16),
            _ => freeWidth / 2
        };
        Left = topLeft.X + horizontalOffset;
        Top = topLeft.Y + (vertical == VerticalAlignment.Top ? Math.Min(16, freeHeight) : Math.Max(0, freeHeight - 16));
        return handle;
    }

    private static void SetClickThrough(IntPtr handle, bool enabled)
    {
        // The compact layered window lets pointer input reach the current application.
        var style = GetWindowLong(handle, ExtendedWindowStyle);
        SetWindowLong(handle, ExtendedWindowStyle,
            enabled ? style | TransparentWindow : style & ~TransparentWindow);
    }

    private void ExpandForAnswer()
    {
        if (AnswerCard.Visibility == Visibility.Visible)
            return;

        var compactWidth = WaveformView.DisplayWidth;
        var compactHeight = WaveformView.DisplayHeight;
        var (horizontal, vertical) = WaveformCapsule.GetAlignment(_appearance.Position);
        var atTop = vertical == VerticalAlignment.Top;
        var anchorX = horizontal == HorizontalAlignment.Left ? 0 : horizontal == HorizontalAlignment.Right ? 1 : 0.5;
        AnswerCard.Margin = atTop ? new Thickness(8, 8, 8, 0) : new Thickness(8, 0, 8, 8);
        AnswerCard.RenderTransformOrigin = new Point(anchorX, atTop ? 0 : 1);
        var handle = PositionPopup(636, 258);
        SetClickThrough(handle, false);
        StopWaveform();
        Capsule.Visibility = Visibility.Collapsed;
        AnswerCard.Visibility = Visibility.Visible;
        AutomationProperties.SetName(this, "VoiceTyper answer");

        Animate(CardScale, ScaleTransform.ScaleXProperty, Math.Min(1, compactWidth / (Width - 16)), 1, 340);
        Animate(CardScale, ScaleTransform.ScaleYProperty, Math.Min(1, compactHeight / (Height - 8)), 1, 340);
        Animate(CardContent, OpacityProperty, 0, 1, 340);
    }

    private void SetThinking(bool thinking)
    {
        ThinkingSweep.Visibility = thinking ? Visibility.Visible : Visibility.Collapsed;
        SweepOffset.BeginAnimation(TranslateTransform.XProperty, thinking && SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(-ThinkingSweep.Width, Width - 66, TimeSpan.FromMilliseconds(1200))
            {
                RepeatBehavior = RepeatBehavior.Forever
            }
            : null);
    }

    private static void Animate(IAnimatable target, DependencyProperty property, double from, double to, int duration)
    {
        ((DependencyObject)target).SetValue(property, to);
        target.BeginAnimation(property, SystemParameters.ClientAreaAnimation
            ? new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(duration))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            }
            : null);
    }

    public void ShowThinking(string question)
    {
        ExpandForAnswer();
        StatusText.Text = "Thinking...";
        AnswerText.Text = question;
        AnswerText.ScrollToHome();
        SetThinking(true);
    }

    public void ShowAnswer(string answer)
    {
        ExpandForAnswer();
        SetThinking(false);
        var changed = _answer != answer;
        _answer = answer;
        StatusText.Text = "Answer";
        AnswerText.Text = answer;
        AnswerText.ScrollToHome();
        CopyButton.IsEnabled = true;
        CopyButton.Content = "Copy";
        if (changed)
        {
            Animate(AnswerText, OpacityProperty, 0, 1, 250);
            Animate(AnswerOffset, TranslateTransform.YProperty, 8, 0, 280);
        }
    }

    public void ShowError(string message)
    {
        if (!IsVisible || !_askingQuestion)
            return;

        ExpandForAnswer();
        SetThinking(false);
        StatusText.Text = string.IsNullOrEmpty(_answer) ? "Couldn't answer" : "Answer · Audio unavailable";
        if (string.IsNullOrEmpty(_answer))
        {
            AnswerText.Text = message;
            AnswerText.ScrollToHome();
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_answer)) return;
        try
        {
            System.Windows.Clipboard.SetText(_answer);
            CopyButton.Content = "Copied!";
        }
        catch (COMException)
        {
            CopyButton.Content = "Retry copy";
        }
    }

    private void Dismiss()
    {
        if (!IsVisible) return;
        Hide();
        Dismissed?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Dismiss();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
            e.Handled = true;
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Reuse this window for subsequent questions, including after Alt+F4.
        e.Cancel = true;
        Dismiss();
        base.OnClosing(e);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr handle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr handle, int index, int value);
}
