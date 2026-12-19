using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DenoVideoPlayer.Helpers;

internal static class Win32
{
    // WindowFromVisual은 Visual의 HwndSource를 통한다.
    public static IntPtr GetHwnd(Window window)
        => new WindowInteropHelper(window).EnsureHandle();

    public static IntPtr GetHwndFromVisual(System.Windows.Media.Visual v)
        => (PresentationSource.FromVisual(v) as HwndSource)?.Handle ?? IntPtr.Zero;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    // 클릭해도 활성화되지 않아 키보드 입력이 계속 플레이어 창으로 간다.
    public static void PreventActivation(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE);
    }

    public static void MoveChildWindow(IntPtr child, int x, int y, int cx, int cy)
    {
        if (child == IntPtr.Zero) return;
        SetWindowPos(child, IntPtr.Zero, x, y, cx, cy, SWP_NOZORDER | SWP_NOACTIVATE);
    }
}
