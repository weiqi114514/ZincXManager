using System; // 提供 TimeProvider、TimeSpan。

namespace ZincXManager.PluginApi;

/// <summary>按进程限制非法插件 ID 的日志频率。</summary>
internal sealed class InvalidIdLogGate
{
    private static readonly TimeSpan _window = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long? _windowStart;
    private long _suppressed;

    /// <summary>供插件数据、旧版数据和配置入口共用。</summary>
    internal static InvalidIdLogGate Shared { get; } = new(TimeProvider.System);

    /// <summary>绑定提供单调时间戳的时钟。</summary>
    internal InvalidIdLogGate(TimeProvider clock) => _clock = clock;

    /// <summary>放行窗口首条日志，并返回上一窗口的抑制摘要。</summary>
    internal bool TryEnter(out string suffix)
    {
        lock (_gate)
        {
            long now = _clock.GetTimestamp();
            if (_windowStart is { } start && _clock.GetElapsedTime(start, now) < _window)
            {
                _suppressed++;
                suffix = string.Empty;
                return false;
            }

            suffix = _suppressed == 0 ? string.Empty : $" 1 秒内已抑制 {_suppressed} 条非法插件 ID";
            _suppressed = 0;
            _windowStart = now;
            return true;
        }
    }
}
