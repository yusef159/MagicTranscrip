using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace VoiceTyper.Services;

internal sealed class KeyboardInputService
{
    // Identify only our synthetic events; Logitech/remapping software also
    // injects keys, and must remain eligible to activate configured hotkeys.
    internal static readonly UIntPtr InputMarker = new(0x56545950u);

    internal static bool IsOwnInput(bool injected, UIntPtr extraInfo) =>
        injected && extraInfo == InputMarker;

    private readonly Func<ModifierKeys> _getModifiers;
    private readonly Action<Input[]> _send;

    public KeyboardInputService() : this(GetPressedModifiers, SendNative) { }

    internal KeyboardInputService(Func<ModifierKeys> getModifiers, Action<Input[]> send)
    {
        _getModifiers = getModifiers;
        _send = send;
    }

    public async Task SendControlShortcutAsync(ushort key, TimeSpan? releaseTimeout = null)
    {
        var timeout = releaseTimeout ?? TimeSpan.FromSeconds(5);
        var elapsed = Stopwatch.StartNew();
        // Releasing modifiers ourselves can activate menus, change focus, or
        // disagree with keys the user still holds. Let their real releases arrive.
        while (_getModifiers() != ModifierKeys.None)
        {
            if (elapsed.Elapsed >= timeout)
                throw new InvalidOperationException("Release Ctrl, Alt, Shift and Windows keys before copying or pasting.");
            await Task.Delay(10);
        }

        _send(new[] { KeyInput(0x11), KeyInput(key), KeyInput(key, up: true), KeyInput(0x11, up: true) });
    }

    public static void MaskMenuActivation(ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
            return;

        // The real trigger is hidden from the focused app. An unassigned key
        // marks Alt/Win as used in a chord, without changing any modifier state.
        // Never send Escape: that can dismiss a dialog or alter the user's focus.
        try { SendNative(new[] { KeyInput(0xE8), KeyInput(0xE8, up: true) }); }
        catch (Win32Exception ex) { Console.WriteLine($"[VoiceTyper] Couldn't mask hotkey menu activation: {ex.Message}"); }
    }

    private static ModifierKeys GetPressedModifiers()
    {
        var modifiers = ModifierKeys.None;
        if (IsDown(0x11)) modifiers |= ModifierKeys.Control;
        if (IsDown(0x12)) modifiers |= ModifierKeys.Alt;
        if (IsDown(0x10)) modifiers |= ModifierKeys.Shift;
        if (IsDown(0x5B) || IsDown(0x5C)) modifiers |= ModifierKeys.Windows;
        return modifiers;
    }

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private static Input KeyInput(ushort key, bool up = false) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new KeyboardInput
        {
            VirtualKey = key,
            Flags = up ? 2u : 0u,
            ExtraInfo = InputMarker
        } }
    };

    private static void SendNative(Input[] inputs)
    {
        // Send the complete chord in one batch so physical input cannot interleave.
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows couldn't send the keyboard shortcut.");
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        // INPUT is a native union; the mouse member determines its size/alignment.
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
