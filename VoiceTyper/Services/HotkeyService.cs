using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Collections.Concurrent;
using VoiceTyper.Models;

namespace VoiceTyper.Services;

public enum TranscriptMode
{
    Normal,
    Professional,
    Question
}

public class CustomHotkeyBinding
{
    public string Name { get; init; } = "";
    public string Instruction { get; init; } = "";
    public Key TriggerKey { get; init; } = Key.None;
    public ModifierKeys Modifiers { get; init; } = ModifierKeys.None;
}

public class TransformHotkeyBinding
{
    public string Name { get; init; } = "";
    public string Prompt { get; init; } = "";
    public Key TriggerKey { get; init; } = Key.None;
    public ModifierKeys Modifiers { get; init; } = ModifierKeys.None;
}

public class HotkeyService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int LLKHF_INJECTED = 0x10;

    private IntPtr _hookId = IntPtr.Zero;
    private readonly LowLevelKeyboardProc _hookProc;
    private readonly Action<ModifierKeys> _maskMenu;
    private bool _isRecording;
    private TranscriptMode _activeMode = TranscriptMode.Normal;
    private Key _activeTriggerKey = Key.None;
    private bool _activeTriggerIsInjected;
    private CustomHotkeyBinding? _activeCustomHotkey;
    private readonly HashSet<(Key Key, bool Injected)> _suppressedTriggerKeys = new();
    private List<CustomHotkeyBinding> _customHotkeys = new();
    private List<TransformHotkeyBinding> _transforms = new();
    private readonly BlockingCollection<Action> _callbackQueue = new();
    private readonly Thread _callbackThread;

    public Key TriggerKey { get; set; } = Key.Space;
    public ModifierKeys Modifiers { get; set; } = ModifierKeys.Control | ModifierKeys.Alt;
    public Key ProfessionalTriggerKey { get; set; } = Key.P;
    public ModifierKeys ProfessionalModifiers { get; set; } = ModifierKeys.Control | ModifierKeys.Alt;
    public Key QuestionTriggerKey { get; private set; } = Key.None;
    public ModifierKeys QuestionModifiers { get; private set; }
    public bool Enabled { get; set; } = true;

    public event Action<TranscriptMode>? RecordingStarted;
    public event Action<TranscriptMode>? RecordingStopped;
    public event Action<CustomHotkeyBinding>? CustomRecordingStarted;
    public event Action<CustomHotkeyBinding>? CustomRecordingStopped;
    public event Action<TransformHotkeyBinding>? TransformTriggered;

    public HotkeyService() : this(installHook: true) { }

    internal HotkeyService(bool installHook, Action<ModifierKeys>? maskMenu = null)
    {
        _hookProc = HookCallback;
        _maskMenu = maskMenu ?? (installHook ? KeyboardInputService.MaskMenuActivation : _ => { });
        if (installHook)
            _hookId = SetHook(_hookProc);
        _callbackThread = new Thread(ProcessCallbacks)
        {
            IsBackground = true,
            Name = "VoiceTyper.HotkeyCallbacks",
            Priority = ThreadPriority.AboveNormal
        };
        _callbackThread.Start();
        if (installHook)
            Console.WriteLine($"[HotkeyService] Hook installed: 0x{_hookId:X}");
    }

    public void UpdateHotkeys(string modifiers, string key, string professionalModifiers, string professionalKey)
    {
        Modifiers = ParseModifiers(modifiers);
        TriggerKey = ParseKey(key, TriggerKey);
        ProfessionalModifiers = ParseModifiers(professionalModifiers);
        ProfessionalTriggerKey = ParseKey(professionalKey, ProfessionalTriggerKey);
    }

    public void UpdateCustomHotkeys(IEnumerable<CustomHotkeySetting>? customHotkeys)
    {
        _customHotkeys = (customHotkeys ?? Enumerable.Empty<CustomHotkeySetting>())
            .Where(hotkey => hotkey.Enabled && !string.IsNullOrWhiteSpace(hotkey.HotkeyKey))
            .Select(hotkey => new CustomHotkeyBinding
            {
                Name = hotkey.Name,
                Instruction = hotkey.Instruction,
                Modifiers = ParseModifiers(hotkey.HotkeyModifiers),
                TriggerKey = ParseKey(hotkey.HotkeyKey, Key.None)
            })
            .Where(binding => binding.TriggerKey != Key.None)
            .ToList();
    }

    public void UpdateQuestionHotkey(string modifiers, string key)
    {
        QuestionModifiers = ParseModifiers(modifiers);
        QuestionTriggerKey = ParseKey(key, Key.None);
    }

    public static bool HotkeysConflict(string modifiers, string key, string otherModifiers, string otherKey)
    {
        var parsedKey = ParseKey(key, Key.None);
        if (parsedKey == Key.None || parsedKey != ParseKey(otherKey, Key.None))
            return false;
        var first = ParseModifiers(modifiers);
        var second = ParseModifiers(otherModifiers);
        // Matching allows held extra modifiers; a subset shortcut masks the other.
        return (first & second) == first || (first & second) == second;
    }

    public void UpdateTransforms(IEnumerable<TransformSetting>? transforms)
    {
        _transforms = (transforms ?? Enumerable.Empty<TransformSetting>())
            .Where(transform =>
                transform.Enabled &&
                !string.IsNullOrWhiteSpace(transform.HotkeyKey) &&
                !string.IsNullOrWhiteSpace(transform.Prompt))
            .Select(transform => new TransformHotkeyBinding
            {
                Name = transform.Name,
                Prompt = transform.Prompt,
                Modifiers = ParseModifiers(transform.HotkeyModifiers),
                TriggerKey = ParseKey(transform.HotkeyKey, Key.None)
            })
            .Where(binding => binding.TriggerKey != Key.None)
            .ToList();
    }

    private IntPtr SetHook(LowLevelKeyboardProc proc)
    {
        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule!;
        return SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(module.ModuleName!), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            var keyboardData = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var key = KeyInterop.KeyFromVirtualKey((int)keyboardData.vkCode);
            bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
            bool isInjected = (keyboardData.flags & LLKHF_INJECTED) != 0;
            bool isOwnInput = KeyboardInputService.IsOwnInput(isInjected, keyboardData.dwExtraInfo);

            // Only query modifiers for a new trigger. A low-level hook runs before
            // Windows updates the asynchronous state of the current key event.
            var pressedModifiers = isKeyDown && !isOwnInput && Enabled && !_isRecording &&
                !IsModifierKey(key) && !_suppressedTriggerKeys.Contains((key, isInjected))
                ? GetPressedModifiers() : ModifierKeys.None;
            if (ProcessKeyEvent(key, isKeyDown, isKeyUp, isInjected, pressedModifiers, isOwnInput))
                return (IntPtr)1;
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    // Returns true only for trigger events whose corresponding press/release
    // belongs to us. Modifier presses and releases must both reach Windows.
    internal bool ProcessKeyEvent(Key key, bool isKeyDown, bool isKeyUp,
        bool isInjected, ModifierKeys pressedModifiers, bool isOwnInput = false)
    {
        // Ignore our tagged copy/paste/menu-mask input, not all injected input.
        // External mouse/keyboard remaps must still be able to use the hotkeys.
        if (isOwnInput)
            return false;

        if (isKeyUp)
        {
            var suppressed = _suppressedTriggerKeys.Remove((key, isInjected));
            if (_isRecording && isInjected == _activeTriggerIsInjected &&
                (key == _activeTriggerKey || IsModifierKey(key)))
            {
                _isRecording = false;
                var activeMode = _activeMode;
                _activeMode = TranscriptMode.Normal;
                _activeTriggerKey = Key.None;
                _activeTriggerIsInjected = false;
                var activeCustomHotkey = _activeCustomHotkey;
                _activeCustomHotkey = null;
                if (activeCustomHotkey is not null)
                    EnqueueCallback(() => CustomRecordingStopped?.Invoke(activeCustomHotkey));
                else
                    EnqueueCallback(() => RecordingStopped?.Invoke(activeMode));
            }
            // Drain consumed trigger releases even if hotkeys were disabled mid-press.
            return suppressed;
        }

        // A modifier released first stops recording, but its trigger may still be
        // held. Consume repeats until that trigger's release instead of restarting.
        if (isKeyDown && _suppressedTriggerKeys.Contains((key, isInjected)))
            return true;

        if (!Enabled || !isKeyDown || IsModifierKey(key) || _isRecording)
            return false;

        if (TryResolveTrigger(key, pressedModifiers, out var mode, out var customHotkey))
        {
            _isRecording = true;
            _activeMode = mode;
            _activeTriggerKey = key;
            _activeTriggerIsInjected = isInjected;
            _activeCustomHotkey = customHotkey;
            _suppressedTriggerKeys.Add((key, isInjected));
            _maskMenu(pressedModifiers);
            if (customHotkey is not null)
                EnqueueCallback(() => CustomRecordingStarted?.Invoke(customHotkey));
            else
                EnqueueCallback(() => RecordingStarted?.Invoke(mode));
            return true;
        }

        if (TryResolveTransformTrigger(key, pressedModifiers, out var transform))
        {
            _suppressedTriggerKeys.Add((key, isInjected));
            _maskMenu(pressedModifiers);
            EnqueueCallback(() => TransformTriggered?.Invoke(transform));
            return true;
        }

        return false;
    }

    private bool TryResolveTrigger(Key key, ModifierKeys pressedModifiers, out TranscriptMode mode, out CustomHotkeyBinding? customHotkey)
    {
        if (key == TriggerKey && AreModifiersPressed(Modifiers, pressedModifiers))
        {
            mode = TranscriptMode.Normal;
            customHotkey = null;
            return true;
        }

        if (key == ProfessionalTriggerKey && AreModifiersPressed(ProfessionalModifiers, pressedModifiers))
        {
            mode = TranscriptMode.Professional;
            customHotkey = null;
            return true;
        }

        if (key == QuestionTriggerKey && QuestionTriggerKey != Key.None && AreModifiersPressed(QuestionModifiers, pressedModifiers))
        {
            mode = TranscriptMode.Question;
            customHotkey = null;
            return true;
        }

        foreach (var binding in _customHotkeys)
        {
            if (key == binding.TriggerKey && AreModifiersPressed(binding.Modifiers, pressedModifiers))
            {
                mode = TranscriptMode.Normal;
                customHotkey = binding;
                return true;
            }
        }

        mode = TranscriptMode.Normal;
        customHotkey = null;
        return false;
    }

    private bool TryResolveTransformTrigger(Key key, ModifierKeys pressedModifiers, out TransformHotkeyBinding transform)
    {
        foreach (var binding in _transforms)
        {
            if (key == binding.TriggerKey && AreModifiersPressed(binding.Modifiers, pressedModifiers))
            {
                transform = binding;
                return true;
            }
        }

        transform = null!;
        return false;
    }

    private static bool AreModifiersPressed(ModifierKeys required, ModifierKeys pressed) =>
        (pressed & required) == required;

    private static ModifierKeys GetPressedModifiers()
    {
        var modifiers = ModifierKeys.None;
        if (IsKeyDown(0x11)) modifiers |= ModifierKeys.Control;
        if (IsKeyDown(0x12)) modifiers |= ModifierKeys.Alt;
        if (IsKeyDown(0x10)) modifiers |= ModifierKeys.Shift;
        if (IsKeyDown(0x5B) || IsKeyDown(0x5C)) modifiers |= ModifierKeys.Windows;
        return modifiers;
    }

    private static ModifierKeys ParseModifiers(string modifiers)
    {
        var parsedModifiers = ModifierKeys.None;
        foreach (var mod in modifiers.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = mod.Trim().ToLowerInvariant();
            var parsed = normalized switch
            {
                "ctrl" or "control" => ModifierKeys.Control,
                "alt" => ModifierKeys.Alt,
                "shift" => ModifierKeys.Shift,
                "win" or "windows" => ModifierKeys.Windows,
                _ => ModifierKeys.None
            };

            if (parsed != ModifierKeys.None)
                parsedModifiers |= parsed;
        }

        return parsedModifiers;
    }

    private static Key ParseKey(string key, Key fallback)
    {
        if (Enum.TryParse<Key>(key, true, out var parsedKey))
            return parsedKey;

        return fallback;
    }

    private static bool IsModifierKey(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin;

    private static bool IsKeyDown(int vkCode) =>
        (GetAsyncKeyState(vkCode) & 0x8000) != 0;

    private void EnqueueCallback(Action callback)
    {
        if (!_callbackQueue.IsAddingCompleted)
            _callbackQueue.Add(callback);
    }

    private void ProcessCallbacks()
    {
        foreach (var callback in _callbackQueue.GetConsumingEnumerable())
        {
            try
            {
                callback();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HotkeyService] Callback error: {ex}");
            }
        }
    }

    public void Dispose()
    {
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }

        _callbackQueue.CompleteAdding();
        _callbackThread.Join(TimeSpan.FromMilliseconds(250));
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);
}
