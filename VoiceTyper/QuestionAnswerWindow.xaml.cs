using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using VoiceTyper.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using Screen = System.Windows.Forms.Screen;

namespace VoiceTyper;

public partial class QuestionAnswerWindow : Window
{
    private string _answer = "";
    private bool _muted;
    private readonly OutsideClickMonitor _outsideClicks = new();
    private int _displayVersion;

    public string Answer => _answer;

    public event Action? Dismissed;
    public event Action<bool>? MuteChanged;

    public QuestionAnswerWindow()
    {
        InitializeComponent();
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
                _outsideClicks.Start(new WindowInteropHelper(this).Handle);
            else
                _outsideClicks.Dispose();
        };
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        MuteButton.Content = muted ? "Muted" : "Sound on";
        var action = muted ? "Unmute and read answer aloud" : "Mute spoken answers";
        MuteButton.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(MuteButton, action);
        System.Windows.Automation.AutomationProperties.SetItemStatus(MuteButton, muted ? "Muted" : "Sound on");
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        SetMuted(!_muted);
        MuteChanged?.Invoke(_muted);
    }

    public void ShowListening()
    {
        var screen = Screen.FromHandle(GetForegroundWindow());
        _answer = "";
        CopyButton.IsEnabled = false;
        CopyButton.Content = "Copy";
        StatusText.Text = "Listening to your question...";
        AnswerText.Text = "Ask a question, then release the hotkey.";
        AnswerText.ScrollToHome();

        // Create the HWND without activating it, then convert screen pixels to WPF units.
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var transform = HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
        var area = screen.WorkingArea;
        var topLeft = transform.Transform(new Point(area.Left, area.Top));
        var bottomRight = transform.Transform(new Point(area.Right, area.Bottom));
        Width = Math.Min(620, bottomRight.X - topLeft.X - 32);
        Height = Math.Min(250, bottomRight.Y - topLeft.Y - 32);
        Left = topLeft.X + (bottomRight.X - topLeft.X - Width) / 2;
        Top = bottomRight.Y - Height - 24;
        Show();
    }

    public void ShowTranscribing() => StatusText.Text = "Transcribing your question...";

    public void ShowThinking(string question)
    {
        StatusText.Text = "Thinking...";
        AnswerText.Text = question;
        AnswerText.ScrollToHome();
    }

    public void ShowAnswer(string answer)
    {
        _answer = answer;
        StatusText.Text = "Answer";
        AnswerText.Text = answer;
        AnswerText.ScrollToHome();
        CopyButton.IsEnabled = true;
        CopyButton.Content = "Copy";
    }

    public void ShowError(string message)
    {
        StatusText.Text = string.IsNullOrEmpty(_answer) ? "Couldn't answer" : "Answer · Audio unavailable";
        if (string.IsNullOrEmpty(_answer))
            AnswerText.Text = message;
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
}
