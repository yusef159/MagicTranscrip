using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ContextMenu = System.Windows.Controls.ContextMenu;

namespace VoiceTyper.Services;

// Observe clicks without consuming them or changing the focused application.
internal sealed class OutsideClickMonitor : IDisposable
{
    private readonly MouseHookProc _callback;
    private IntPtr _hook;
    private IntPtr _window;

    public event Action? ClickedOutside;

    public OutsideClickMonitor() => _callback = OnMouse;

    public void Start(IntPtr window)
    {
        Dispose();
        _window = window;
        _hook = SetWindowsHookEx(14, _callback, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            Console.WriteLine($"[VoiceTyper] Outside-click monitor failed: {Marshal.GetLastWin32Error()}");
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        // Left, right, middle and extra mouse buttons, including on other apps.
        if (code >= 0 && message.ToInt32() is 0x0201 or 0x0204 or 0x0207 or 0x020B)
        {
            var point = Marshal.PtrToStructure<MouseHookData>(data).Point;
            var target = WindowFromPoint(point);
            // Context menus are separate owned windows. Their clicks belong to
            // this panel too, so selecting Copy must not dismiss the panel.
            if (target != IntPtr.Zero && GetAncestor(target, 3) != _window &&
                !IsOwnedContextMenu(HwndSource.FromHwnd(GetAncestor(target, 2))?.RootVisual))
                ClickedOutside?.Invoke();
        }
        return CallNextHookEx(_hook, code, message, data);
    }

    private bool IsOwnedContextMenu(DependencyObject? visual)
    {
        if (visual is null) return false;
        if (visual is ContextMenu menu && menu.PlacementTarget is { } target &&
            Window.GetWindow(target) is { } owner && new WindowInteropHelper(owner).Handle == _window)
            return true;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            if (IsOwnedContextMenu(VisualTreeHelper.GetChild(visual, i))) return true;
        return false;
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private delegate IntPtr MouseHookProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public NativePoint Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, MouseHookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
