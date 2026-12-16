using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AutoTrade;

/// <summary>
/// 兜底用的真实鼠标点击：事件派发完全没反应时，把光标移到按钮中心点一下再放回原处。
/// 只在其它办法都失效时调用，平时不动光标。
/// </summary>
internal static class NativeInput
{
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr window, ref Point point);

    private static IntPtr _gameWindow;

    internal static void Initialize()
    {
        try
        {
            _gameWindow = Process.GetCurrentProcess().MainWindowHandle;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[AutoTrade] 取游戏窗口句柄失败，鼠标兜底将直接使用游戏内坐标");
            _gameWindow = IntPtr.Zero;
        }
    }

    /// <summary>把光标移到游戏内坐标点一下左键，完成后还原光标位置。</summary>
    internal static bool MoveAndClick(float gameX, float gameY)
    {
        if (gameX <= 0f || gameY <= 0f) return false;

        int x = (int)MathF.Round(gameX);
        int y = (int)MathF.Round(gameY);

        // 游戏内坐标是客户区坐标，窗口模式下要补上客户区原点
        if (_gameWindow != IntPtr.Zero)
        {
            Point origin = default;
            if (GetClientRect(_gameWindow, out _) && ClientToScreen(_gameWindow, ref origin))
            {
                x += origin.X;
                y += origin.Y;
            }
        }

        if (!GetCursorPos(out var original)) original = default;

        if (!SetCursorPos(x, y)) return false;

        // 先让游戏刷一帧悬停状态，否则点击会落在旧坐标上
        Thread.Sleep(90);
        mouse_event(MouseEventLeftDown, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(20);
        mouse_event(MouseEventLeftUp, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(40);

        SetCursorPos(original.X, original.Y);
        return true;
    }
}