using System.Net.Http;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Threading;
using VoiceTyper.Models;
using VoiceTyper.Services;
using Application = System.Windows.Application;

namespace VoiceTyper;

public partial class App : Application
{
    private const double SettingsWindowDefaultWidth = 1120;
    private const double SettingsWindowDefaultHeight = 760;
    private const double SettingsWindowMinWidth = 980;
    private const double SettingsWindowMinHeight = 700;

    private FeedbackSoundService _feedbackSounds = null!;

    private SettingsService _settingsService = null!;
    private AppSettings _settings = null!;
    private HotkeyService _hotkeyService = null!;
    private AudioRecorderService _audioRecorder = null!;
    private OpenAiTranscriptionService _transcriptionService = null!;
    private TranscriptCleanupService _cleanupService = null!;
    private TextInsertionService _textInsertion = null!;
    private WordUsageService _wordUsageService = null!;
    private QuestionAnswerService _questionAnswerService = null!;
    private readonly SpokenAnswerPlaybackService _answerPlayback = new();
    private readonly object _answerSync = new();
    private CancellationTokenSource? _answerCancellation;
    private volatile bool _exiting;
    private TrayIconService _trayIcon = null!;
    private MainWindow _settingsWindow = null!;
    private QuestionAnswerWindow _voicePopup = null!;
    private volatile bool _processing;
    private volatile bool _recordingActive;
    private TranscriptMode _currentTranscriptMode = TranscriptMode.Normal;
    private string _currentCustomInstruction = "";
    private readonly SemaphoreSlim _realtimeStartLock = new(1, 1);
    private Task _realtimeWarmupTask = Task.CompletedTask;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _feedbackSounds = new FeedbackSoundService(
            Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds"));

        _settingsService = new SettingsService();
        _settings = _settingsService.Load();

        _audioRecorder = new AudioRecorderService { DeviceNumber = _settings.MicrophoneDeviceIndex };
        _audioRecorder.AudioChunkAvailable += OnAudioChunkAvailable;
        _transcriptionService = new OpenAiTranscriptionService { LanguageHint = _settings.LanguageHint };
        _cleanupService = new TranscriptCleanupService();
        _textInsertion = new TextInsertionService();
        _wordUsageService = new WordUsageService();
        _questionAnswerService = new QuestionAnswerService();

        _trayIcon = new TrayIconService();
        _trayIcon.SettingsRequested += ShowSettings;
        _trayIcon.ExitRequested += ExitApp;
        _trayIcon.DictationToggled += OnDictationToggled;

        _settingsWindow = new MainWindow(_settingsService, _wordUsageService, _settings);
        _settingsWindow.SettingsSaved += OnSettingsSaved;
        _voicePopup = new QuestionAnswerWindow(_audioRecorder.Spectrum, _settings.DarkMode, _settings.PopupAppearance);
        _voicePopup.SetMuted(_settings.MuteSpokenAnswers);
        _voicePopup.MuteChanged += OnAnswerMuteChanged;
        _voicePopup.Dismissed += CancelSpokenAnswer;
        _settingsWindow.ThemeChanged += OnThemeChanged;

        _hotkeyService = new HotkeyService();
        _hotkeyService.UpdateHotkeys(
            _settings.HotkeyModifiers,
            _settings.HotkeyKey,
            _settings.ProfessionalHotkeyModifiers,
            _settings.ProfessionalHotkeyKey);
        _hotkeyService.UpdateCustomHotkeys(_settings.CustomHotkeys);
        _hotkeyService.UpdateTransforms(_settings.Transforms);
        ConfigureQuestionHotkey(_settings);
        _settingsWindow.HotkeyCaptureChanged += capturing =>
            _hotkeyService.Enabled = !capturing && _settings.DictationEnabled;
        _hotkeyService.Enabled = _settings.DictationEnabled;
        _hotkeyService.RecordingStarted += OnBuiltInRecordingStarted;
        _hotkeyService.RecordingStopped += OnBuiltInRecordingStopped;
        _hotkeyService.CustomRecordingStarted += OnCustomRecordingStarted;
        _hotkeyService.CustomRecordingStopped += OnCustomRecordingStopped;
        _hotkeyService.TransformTriggered += OnTransformTriggered;

        // Prepare a stopped stream; capture starts only on the recording hotkey.
        try
        {
            _audioRecorder.SetCaptureEnabled(_settings.DictationEnabled);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceTyper] Audio warmup failed: {ex.Message}");
        }

        if (!OpenAiConfiguration.TryGetApiKey(out _))
        {
            _trayIcon.ShowNotification("VoiceTyper",
                "OpenAI API key is not configured. Dictation will not work.",
                ToolTipIcon.Warning);
        }
        else
        {
            // Warm a realtime session in the background so hotkey start is instant.
            _ = EnsureRealtimeSessionStartedAsync();
        }
    }

    private void OnBuiltInRecordingStarted(TranscriptMode mode)
    {
        OnRecordingStarted(mode);
    }

    private void OnCustomRecordingStarted(CustomHotkeyBinding customHotkey)
    {
        OnRecordingStarted(TranscriptMode.Normal, customHotkey.Instruction);
    }

    private void OnRecordingStarted(TranscriptMode mode, string customInstruction = "")
    {
        Console.WriteLine($"[VoiceTyper] OnRecordingStarted fired ({mode})");
        if (_processing)
        {
            Console.WriteLine("[VoiceTyper] Skipped — still processing previous recording");
            return;
        }

        _currentTranscriptMode = mode;
        _currentCustomInstruction = customInstruction;
        CancelSpokenAnswer();

        try
        {
            _audioRecorder.StartRecording();
            _recordingActive = true;
            Console.WriteLine("[VoiceTyper] Recording started");
            Dispatcher.BeginInvoke(() =>
            {
                if (_exiting || !_settings.DictationEnabled)
                    return;

                _trayIcon.SetRecording(true);
                _trayIcon.SetStatus(mode == TranscriptMode.Question
                    ? "VoiceTyper - Listening to your question..." : "VoiceTyper - Recording...");
                _voicePopup.ShowListening(mode == TranscriptMode.Question);
            });
            _feedbackSounds.PlayRecording();

            // Ensure session exists, but do not block recording start UX.
            _ = EnsureRealtimeSessionStartedAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceTyper] Recording start error: {ex}");
            Dispatcher.Invoke(() =>
            {
                _trayIcon.ShowNotification("VoiceTyper", $"Recording error: {ex.Message}", ToolTipIcon.Error);
                if (mode == TranscriptMode.Question)
                {
                    _voicePopup.ShowListening(askingQuestion: true);
                    _voicePopup.ShowError($"Recording error: {ex.Message}");
                }
                else
                {
                    _voicePopup.Hide();
                }
            });
        }
    }

    private void OnBuiltInRecordingStopped(TranscriptMode mode)
    {
        OnRecordingStopped(mode);
    }

    private void OnCustomRecordingStopped(CustomHotkeyBinding customHotkey)
    {
        OnRecordingStopped(TranscriptMode.Normal);
    }

    private async void OnRecordingStopped(TranscriptMode mode)
    {
        Console.WriteLine($"[VoiceTyper] OnRecordingStopped fired ({mode})");
        if (_processing || !_recordingActive)
        {
            Console.WriteLine("[VoiceTyper] Skipped — still processing");
            return;
        }
        _processing = true;
        _recordingActive = false;
        _currentTranscriptMode = mode;

        try
        {
            var hasAudio = _audioRecorder.StopRecording();
            _feedbackSounds.PlayRecording();
            Console.WriteLine($"[VoiceTyper] Recording stopped. Has audio: {hasAudio}");
            Dispatcher.Invoke(() =>
            {
                _trayIcon.SetRecording(false);
                _trayIcon.SetStatus("VoiceTyper - Transcribing...");
                _voicePopup.ShowTranscribing();
            }, DispatcherPriority.Normal);

            if (!hasAudio)
            {
                Console.WriteLine("[VoiceTyper] Recording was empty, aborting");
                await EnsureRealtimeSessionStartedAsync();
                await _transcriptionService.AbortSessionAsync();
                Dispatcher.Invoke(() =>
                {
                    _trayIcon.ShowNotification("VoiceTyper", "Recording was empty.", ToolTipIcon.Warning);
                    if (mode == TranscriptMode.Question)
                        _voicePopup.ShowError("No audio recorded. Hold the question hotkey and try again.");
                });
                return;
            }

            await EnsureRealtimeSessionStartedAsync();
            Console.WriteLine("[VoiceTyper] Finalizing realtime transcription...");
            var transcript = await _transcriptionService.CompleteSessionAsync();
            Console.WriteLine($"[VoiceTyper] Transcript received: \"{transcript}\"");

            if (string.IsNullOrWhiteSpace(transcript))
            {
                Console.WriteLine("[VoiceTyper] Transcript was empty");
                Dispatcher.Invoke(() =>
                {
                    _trayIcon.ShowNotification("VoiceTyper", "Transcription returned empty text.", ToolTipIcon.Warning);
                    if (mode == TranscriptMode.Question)
                        _voicePopup.ShowError("No question detected. Please try again.");
                });
                return;
            }

            if (mode == TranscriptMode.Question)
            {
                // Questions bypass snippets, rewriting, clipboard insertion, and
                // dictation word counts. The answer has its own cancellable task.
                Dispatcher.Invoke(() =>
                {
                    if (_voicePopup.IsVisible)
                        StartSpokenAnswer(transcript);
                });
                return;
            }

            var snippetApplied = TryResolveSnippetReplacement(transcript, out var snippetText);
            if (snippetApplied)
            {
                transcript = snippetText;
                Console.WriteLine($"[VoiceTyper] Snippet matched. Expanded transcript to: \"{transcript}\"");
            }

            if (_settings.EnableCleanup && !snippetApplied)
            {
                Console.WriteLine("[VoiceTyper] Running cleanup...");
                Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Cleaning up..."));
                transcript = await _cleanupService.CleanupAsync(transcript);
                Console.WriteLine($"[VoiceTyper] Cleaned up: \"{transcript}\"");
            }

            if (_currentTranscriptMode == TranscriptMode.Professional && !snippetApplied)
            {
                Console.WriteLine("[VoiceTyper] Rewriting transcript professionally...");
                Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Rewriting..."));
                transcript = await _cleanupService.RewriteProfessionalAsync(transcript);
                Console.WriteLine($"[VoiceTyper] Professionally rewritten: \"{transcript}\"");
            }

            if (!string.IsNullOrWhiteSpace(_currentCustomInstruction) && !snippetApplied)
            {
                Console.WriteLine("[VoiceTyper] Applying custom hotkey instruction...");
                Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Applying custom instruction..."));
                transcript = await _cleanupService.RewriteWithInstructionAsync(transcript, _currentCustomInstruction);
                Console.WriteLine($"[VoiceTyper] Custom-instruction rewrite complete: \"{transcript}\"");
            }

            var usageSnapshot = _wordUsageService.TrackTranscript(
                transcript,
                _audioRecorder.LastRecordingDurationSeconds);
            Dispatcher.Invoke(() => _settingsWindow.UpdateWordUsage(usageSnapshot));

            if (_settings.AutoPaste)
            {
                Console.WriteLine("[VoiceTyper] Inserting text via clipboard + Ctrl+V...");
                await _textInsertion.InsertTextAsync(transcript);
                Console.WriteLine("[VoiceTyper] Text inserted");
            }
            else
            {
                Console.WriteLine("[VoiceTyper] AutoPaste is off, skipping insertion");
            }

            Console.WriteLine("[VoiceTyper] Done — ready for next recording");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceTyper] ERROR: {ex}");
            Dispatcher.Invoke(() =>
            {
                var message = ex is HttpRequestException
                    ? $"Network error: {ex.Message}"
                    : $"Error: {ex.Message}";
                _trayIcon.ShowNotification("VoiceTyper", message, ToolTipIcon.Error);
                if (mode == TranscriptMode.Question)
                    _voicePopup.ShowError(message);
                _trayIcon.SetRecording(false);
            }, DispatcherPriority.Normal);
        }
        finally
        {
            if (mode != TranscriptMode.Question && !_exiting)
            {
                Dispatcher.Invoke(() =>
                {
                    _voicePopup.Hide();
                    _trayIcon.SetStatus("VoiceTyper - Ready");
                }, DispatcherPriority.Normal);
            }

            if (OpenAiConfiguration.TryGetApiKey(out _))
            {
                // Re-warm next session immediately for near-instant next hotkey press.
                _ = EnsureRealtimeSessionStartedAsync();
            }
            _currentCustomInstruction = "";
            _processing = false;
        }
    }

    private void ConfigureQuestionHotkey(AppSettings settings)
    {
        var others = new List<(string Modifiers, string Key)>
        {
            (settings.HotkeyModifiers, settings.HotkeyKey),
            (settings.ProfessionalHotkeyModifiers, settings.ProfessionalHotkeyKey)
        };
        others.AddRange(settings.CustomHotkeys.Where(h => h.Enabled).Select(h => (h.HotkeyModifiers, h.HotkeyKey)));
        others.AddRange(settings.Transforms.Where(h => h.Enabled).Select(h => (h.HotkeyModifiers, h.HotkeyKey)));
        if (others.Any(h => HotkeyService.HotkeysConflict(
            settings.QuestionHotkeyModifiers, settings.QuestionHotkeyKey, h.Modifiers, h.Key)))
        {
            // Existing installations may already use the new default shortcut.
            // Keep their shortcut working until they choose a question shortcut.
            _hotkeyService.UpdateQuestionHotkey("", "");
            _trayIcon.ShowNotification("VoiceTyper",
                "The question hotkey overlaps an existing shortcut. Choose a different one in Settings.", ToolTipIcon.Warning);
            return;
        }
        _hotkeyService.UpdateQuestionHotkey(settings.QuestionHotkeyModifiers, settings.QuestionHotkeyKey);
    }

    private void CancelSpokenAnswer()
    {
        lock (_answerSync)
        {
            _answerCancellation?.Cancel();
            _answerCancellation = null;
        }
    }

    private void OnAnswerMuteChanged(bool muted)
    {
        _settings.MuteSpokenAnswers = muted;
        // Keep an in-flight text answer running. Only speech is interrupted.
        if (!string.IsNullOrEmpty(_voicePopup.Answer))
        {
            if (muted)
                CancelSpokenAnswer();
            else
                StartSpokenAnswer("", _voicePopup.Answer);
        }
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            _trayIcon.ShowNotification("VoiceTyper", $"Couldn't save sound preference: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    private void StartSpokenAnswer(string question, string? existingAnswer = null)
    {
        CancelSpokenAnswer();
        var cancellation = new CancellationTokenSource();
        lock (_answerSync) _answerCancellation = cancellation;
        _ = RunSpokenAnswerAsync(question, cancellation, existingAnswer);
    }

    private async Task SetAnswerStatusAsync(CancellationTokenSource cancellation, string status, Action? updateWindow = null)
    {
        if (_exiting)
            return;
        await Dispatcher.InvokeAsync(() =>
        {
            lock (_answerSync)
            {
                if (!_exiting && ReferenceEquals(_answerCancellation, cancellation) && !cancellation.IsCancellationRequested)
                {
                    _trayIcon.SetStatus(status);
                    updateWindow?.Invoke();
                }
            }
        });
    }

    private async Task RunSpokenAnswerAsync(string question, CancellationTokenSource cancellation, string? existingAnswer = null)
    {
        var token = cancellation.Token;
        try
        {
            var answer = existingAnswer;
            if (answer is null)
            {
                await SetAnswerStatusAsync(cancellation, "VoiceTyper - Thinking of a short answer...",
                    () => _voicePopup.ShowThinking(question));
                answer = await _questionAnswerService.AnswerAsync(question, token);
            }
            token.ThrowIfCancellationRequested();
            await SetAnswerStatusAsync(cancellation, "VoiceTyper - Preparing spoken answer...",
                () => _voicePopup.ShowAnswer(answer));
            token.ThrowIfCancellationRequested();
            if (_settings.MuteSpokenAnswers)
                return;
            var audio = await _questionAnswerService.CreateSpeechAsync(answer, token);
            token.ThrowIfCancellationRequested();
            await SetAnswerStatusAsync(cancellation, "VoiceTyper - Speaking answer (AI voice)...");
            await _answerPlayback.PlayAsync(audio, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                Dispatcher.Invoke(() =>
                {
                    lock (_answerSync)
                    {
                        if (ReferenceEquals(_answerCancellation, cancellation) && !token.IsCancellationRequested)
                        {
                            _trayIcon.ShowNotification("VoiceTyper", $"Spoken answer error: {ex.Message}", ToolTipIcon.Error);
                            _voicePopup.ShowError(ex.Message);
                        }
                    }
                });
            }
        }
        finally
        {
            lock (_answerSync)
            {
                if (ReferenceEquals(_answerCancellation, cancellation))
                    _answerCancellation = null;
                cancellation.Dispose();
            }
            if (!_exiting)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    lock (_answerSync)
                    {
                        if (!_exiting && _answerCancellation is null && !_recordingActive && !_processing)
                            _trayIcon.SetStatus("VoiceTyper - Ready");
                    }
                });
            }
        }
    }

    private void OnDictationToggled(bool enabled)
    {
        if (!enabled)
        {
            CancelSpokenAnswer();
            _voicePopup.Hide();
        }
        try
        {
            _audioRecorder.SetCaptureEnabled(enabled);
        }
        catch (Exception ex)
        {
            _trayIcon.SetDictationEnabled(_settings.DictationEnabled);
            _trayIcon.ShowNotification("VoiceTyper", $"Microphone error: {ex.Message}", ToolTipIcon.Error);
            return;
        }
        _settings.DictationEnabled = enabled;
        _hotkeyService.Enabled = enabled;
        _settingsService.Save(_settings);
    }

    private void OnSettingsSaved(AppSettings settings)
    {
        _settings = settings;
        _hotkeyService.UpdateHotkeys(
            settings.HotkeyModifiers,
            settings.HotkeyKey,
            settings.ProfessionalHotkeyModifiers,
            settings.ProfessionalHotkeyKey);
        _hotkeyService.UpdateCustomHotkeys(settings.CustomHotkeys);
        _hotkeyService.UpdateTransforms(settings.Transforms);
        ConfigureQuestionHotkey(settings);
        CancelSpokenAnswer();
        _voicePopup.Hide();
        _voicePopup.SetPopupAppearance(settings.PopupAppearance);
        _hotkeyService.Enabled = false;
        try
        {
            if (!settings.DictationEnabled)
                _audioRecorder.SetCaptureEnabled(false);
            _audioRecorder.DeviceNumber = settings.MicrophoneDeviceIndex;
            _audioRecorder.SetCaptureEnabled(settings.DictationEnabled);
            _hotkeyService.Enabled = settings.DictationEnabled;
        }
        catch (Exception ex)
        {
            _trayIcon.ShowNotification("VoiceTyper", $"Microphone error: {ex.Message}", ToolTipIcon.Error);
        }
        _transcriptionService.LanguageHint = settings.LanguageHint;
        _trayIcon.SetDictationEnabled(_hotkeyService.Enabled);
    }

    private void OnThemeChanged(bool darkMode)
    {
        _voicePopup.SetTheme(darkMode);
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            _trayIcon.ShowNotification("VoiceTyper", $"Couldn't save theme preference: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    private async void OnTransformTriggered(TransformHotkeyBinding transform)
    {
        Console.WriteLine($"[VoiceTyper] Transform triggered: {transform.Name}");
        if (_processing)
        {
            Console.WriteLine("[VoiceTyper] Transform skipped - already processing");
            return;
        }

        _processing = true;
        CancelSpokenAnswer();
        Dispatcher.Invoke(() => _voicePopup.Hide());
        try
        {
            _feedbackSounds.PlayTransform();
            Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Reading selection..."));
            var selectedText = await _textInsertion.GetSelectedTextAsync();
            if (string.IsNullOrWhiteSpace(selectedText))
            {
                Dispatcher.Invoke(() =>
                    _trayIcon.ShowNotification("VoiceTyper", "No selected text found for transform.", ToolTipIcon.Warning));
                return;
            }

            Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Applying transform..."));
            var rewritten = await _cleanupService.RewriteWithInstructionAsync(selectedText, transform.Prompt);
            if (string.IsNullOrWhiteSpace(rewritten))
                rewritten = selectedText;

            await _textInsertion.InsertTextAsync(rewritten);
            Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Ready"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceTyper] Transform error: {ex}");
            Dispatcher.Invoke(() =>
            {
                var message = ex is HttpRequestException
                    ? $"Transform network error: {ex.Message}"
                    : $"Transform error: {ex.Message}";
                _trayIcon.ShowNotification("VoiceTyper", message, ToolTipIcon.Error);
                _trayIcon.SetStatus("VoiceTyper - Ready");
            });
        }
        finally
        {
            Dispatcher.Invoke(() => _trayIcon.SetStatus("VoiceTyper - Ready"));
            _processing = false;
        }
    }

    private bool TryResolveSnippetReplacement(string transcript, out string replacement)
    {
        replacement = transcript;
        if (_settings.Snippets == null || _settings.Snippets.Count == 0)
            return false;

        var normalizedTranscript = NormalizeSnippetKey(transcript);
        if (string.IsNullOrWhiteSpace(normalizedTranscript))
            return false;

        foreach (var snippet in _settings.Snippets)
        {
            if (!snippet.Enabled || string.IsNullOrWhiteSpace(snippet.Trigger) || string.IsNullOrWhiteSpace(snippet.Replacement))
                continue;

            var normalizedTrigger = NormalizeSnippetKey(snippet.Trigger);
            if (!string.Equals(normalizedTrigger, normalizedTranscript, StringComparison.OrdinalIgnoreCase))
                continue;

            replacement = snippet.Replacement.Trim();
            return true;
        }

        return false;
    }

    private static string NormalizeSnippetKey(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var trimmed = input.Trim();
        trimmed = trimmed.TrimEnd('.', ',', '!', '?', ';', ':', '"', '\'');

        var normalized = new System.Text.StringBuilder(trimmed.Length);
        var sawWhitespace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                sawWhitespace = true;
                continue;
            }

            if (sawWhitespace && normalized.Length > 0)
                normalized.Append(' ');

            normalized.Append(char.ToLowerInvariant(ch));
            sawWhitespace = false;
        }

        return normalized.ToString();
    }

    private void ShowSettings()
    {
        Dispatcher.Invoke(() =>
        {
            PrepareSettingsWindowForDisplay();
            _settingsWindow.UpdateWordUsage(_wordUsageService.GetSnapshot());
            _settingsWindow.Show();
            _settingsWindow.Activate();
        });
    }

    private void PrepareSettingsWindowForDisplay()
    {
        // Recover from minimized/tiny/off-corner states before showing the settings window.
        _settingsWindow.WindowState = WindowState.Normal;

        var targetWidth = double.IsNaN(_settingsWindow.Width) || _settingsWindow.Width < SettingsWindowMinWidth
            ? SettingsWindowDefaultWidth
            : _settingsWindow.Width;
        var targetHeight = double.IsNaN(_settingsWindow.Height) || _settingsWindow.Height < SettingsWindowMinHeight
            ? SettingsWindowDefaultHeight
            : _settingsWindow.Height;

        // WPF work area values are in DIPs, matching Window sizing/positioning units.
        var workArea = SystemParameters.WorkArea;
        targetWidth = Math.Min(targetWidth, workArea.Width);
        targetHeight = Math.Min(targetHeight, workArea.Height);

        _settingsWindow.Width = targetWidth;
        _settingsWindow.Height = targetHeight;
        _settingsWindow.MinWidth = Math.Min(SettingsWindowMinWidth, workArea.Width);
        _settingsWindow.MinHeight = Math.Min(SettingsWindowMinHeight, workArea.Height);
        _settingsWindow.WindowStartupLocation = WindowStartupLocation.Manual;

        var left = workArea.Left + Math.Max(0, (workArea.Width - targetWidth) / 2);
        var top = workArea.Top + Math.Max(0, (workArea.Height - targetHeight) / 2);

        _settingsWindow.Left = left;
        _settingsWindow.Top = top;
    }

    private void ExitApp()
    {
        _exiting = true;
        CancelSpokenAnswer();
        _voicePopup.Hide();
        _hotkeyService.Dispose();
        _audioRecorder.Dispose();
        _feedbackSounds.Dispose();
        _questionAnswerService.Dispose();
        _trayIcon.Dispose();
        Shutdown();
    }

    private async void OnAudioChunkAvailable(byte[] chunk)
    {
        try
        {
            await _transcriptionService.AppendAudioChunkAsync(chunk);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceTyper] Failed to stream audio chunk: {ex.Message}");
        }
    }

    private async Task EnsureRealtimeSessionStartedAsync()
    {
        await _realtimeStartLock.WaitAsync();
        try
        {
            if (!_transcriptionService.IsSessionActive && _realtimeWarmupTask.IsCompleted)
            {
                _realtimeWarmupTask = _transcriptionService.StartSessionAsync();
            }
        }
        finally
        {
            _realtimeStartLock.Release();
        }

        await _realtimeWarmupTask;
    }
}
