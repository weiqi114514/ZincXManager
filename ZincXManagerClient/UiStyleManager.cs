using System;  // EventArgs / StringComparison
using ZincXManagerShared.Logging;  // Logger / LogLevel

namespace ZincXManagerClient;

/// <summary>主界面样式：经典宽侧边栏与简洁窄侧边栏；选择存 config.ini 的 uistyle，变化时通知主窗。</summary>
public static class UiStyleManager
{
    /// <summary>配置键名。</summary>
    public const string Key = "uistyle";

    /// <summary>经典样式（当前宽侧边栏）。</summary>
    public const string Classic = "classic";

    /// <summary>简洁样式（窄侧边栏）。</summary>
    public const string Compact = "compact";

    private static bool _loaded;
    private static string _current = Classic;

    /// <summary>当前样式：classic 或 compact。</summary>
    public static string Current => _current;

    /// <summary>当前是否为简洁样式。</summary>
    public static bool IsCompact => _current == Compact;

    /// <summary>样式实际变化时触发，主窗据此立刻切换侧边栏。</summary>
    public static event EventHandler? Changed;

    /// <summary>首次调用时从 config.ini 读取 uistyle 并归一化；非法值回写 classic 并记警告，重复调用无副作用。</summary>
    public static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        var raw = ClientConfig.Get(Key, Classic).Trim();
        var value = Normalize(raw, out var valid);
        if (!valid)
        {
            Logger.Log(LogLevel.Warning, $"[ZXMC] uistyle 的值「{raw}」无效，已重置为 {Classic}");
            ClientConfig.Set(Key, Classic);
        }

        _current = value;
        _loaded = true;
    }

    /// <summary>设置样式：归一化后先比较，当前值确有变化才写盘、更新并触发 <see cref="Changed"/>。</summary>
    public static void Set(string value)
    {
        // 未读过配置就 Set 时先按启动语义读入旧值，否则无法判断当前值是否真的变化
        EnsureLoaded();

        var raw = (value ?? "").Trim();
        var next = Normalize(raw, out var valid);
        if (!valid)
        {
            Logger.Log(LogLevel.Warning, $"[ZXMC] uistyle 的值「{raw}」无效，已重置为 {Classic}");
            // 非法值按 classic 落盘，保证日志说的「已重置」和文件一致
            ClientConfig.Set(Key, Classic);
            if (string.Equals(_current, Classic, StringComparison.Ordinal))
            {
                return;
            }

            _current = Classic;
            Changed?.Invoke(null, EventArgs.Empty);
            return;
        }

        if (string.Equals(_current, next, StringComparison.Ordinal))
        {
            return;
        }

        ClientConfig.Set(Key, next);
        _current = next;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>把配置值归一成 classic / compact；不认识的值归为 classic 并返回 valid = false。</summary>
    private static string Normalize(string raw, out bool valid)
    {
        if (string.Equals(raw, Compact, StringComparison.OrdinalIgnoreCase))
        {
            valid = true;
            return Compact;
        }

        if (string.Equals(raw, Classic, StringComparison.OrdinalIgnoreCase))
        {
            valid = true;
            return Classic;
        }

        valid = false;
        return Classic;
    }
}
