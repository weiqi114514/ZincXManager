using System;  // OperatingSystem / Environment
using System.Runtime.InteropServices;  // GetDoubleClickTime

namespace ZincXManagerClient.Navigation;

/// <summary>ESC 一次按下的动作。</summary>
internal enum EscapeAction
{
    /// <summary>返回上一级。</summary>
    Back,

    /// <summary>回主界面。</summary>
    Home,
}

/// <summary>ESC 连击判定：第一下立刻返回不延迟；距第一下不超过窗口再按下视为双击，直接回主界面。双击用掉后清零，第三下重新算第一下。</summary>
internal sealed class EscapeGesture
{
    private const int DefaultWindowMs = 500;  // 非 Windows 或缺 API 时的双击窗口
    private const long NoPress = long.MinValue / 2;  // 还没按过的哨兵，避免和 TickCount 回绕混淆
    private readonly int _windowMs;
    private long _lastMs = NoPress;

    /// <summary>创建判定器；窗口非正数时取默认值。</summary>
    public EscapeGesture(int windowMs) => _windowMs = windowMs > 0 ? windowMs : DefaultWindowMs;

    /// <summary>记一次 ESC 按下，返回该执行的动作。</summary>
    public EscapeAction Press(long nowMs)
    {
        if (_lastMs != NoPress && nowMs >= _lastMs && nowMs - _lastMs <= _windowMs)
        {
            _lastMs = NoPress;
            return EscapeAction.Home;
        }

        _lastMs = nowMs;
        return EscapeAction.Back;
    }

    /// <summary>清掉连击计时。</summary>
    public void Reset() => _lastMs = NoPress;

    /// <summary>系统双击间隔毫秒；取不到时退回 500。</summary>
    public static int SystemDoubleClickMs()
    {
        if (!OperatingSystem.IsWindows())
        {
            return DefaultWindowMs;
        }

        try
        {
            var ms = GetDoubleClickTime();
            return ms > 0 ? (int)ms : DefaultWindowMs;
        }
        catch (DllNotFoundException)
        {
            return DefaultWindowMs;
        }
    }

    [DllImport("user32.dll")]  // 读取系统双击间隔
    private static extern uint GetDoubleClickTime();
}
