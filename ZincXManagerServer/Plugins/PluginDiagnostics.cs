using System; // 提供 Math、StringComparison、StringSplitOptions
using System.Collections.Generic; // 提供 List、Queue、IReadOnlyList

namespace ZincXManagerServer.Plugins;

/// <summary>一条失败记录：码 + 位置 + 源码行 + 脱字符（01-方案 §11.3 的四件套）。</summary>
/// <remarks>
/// 只有编译期诊断能给出位置与源码行；门禁、依赖、进入、卸载这些失败没有源码位置，
/// 位置与源码行留空，排版时自动少打两行。
/// </remarks>
internal sealed class PluginDiagnostic
{
    /// <summary>插件 id。</summary>
    internal string PluginId { get; init; } = string.Empty;

    /// <summary>E1xx 错误码。</summary>
    internal string Code { get; init; } = string.Empty;

    /// <summary>包内路径:行:列；取不到位置时为空串。</summary>
    internal string Location { get; init; } = string.Empty;

    /// <summary>出错那一行的原文；取不到源码时为空串。</summary>
    internal string SourceLine { get; init; } = string.Empty;

    /// <summary>脱字符缩进的 0 基列号。</summary>
    internal int Column { get; init; }

    /// <summary>码之外的说明，可多行。</summary>
    internal string Message { get; init; } = string.Empty;

    /// <summary>按 <c>plugins errors</c> 的四件套排版，缩进口径与 01-方案 §11.3 一致。</summary>
    /// <param name="lines">结果追加到这里。</param>
    internal void AppendLines(List<string> lines)
    {
        lines.Add($"[{PluginId}] {Code} {PluginErrors.Describe(Code)}");
        if (Location.Length > 0)
        {
            lines.Add("  " + Location);
        }

        if (SourceLine.Length > 0)
        {
            lines.Add("    " + SourceLine);
            lines.Add("    " + new string(' ', Math.Max(0, Column)) + "^");
        }

        foreach (string raw in Message.Split('\n'))
        {
            string line = raw.TrimEnd('\r'); // 兼容 CRLF 文本
            if (line.Length > 0)
            {
                lines.Add("  " + line);
            }
        }
    }
}

/// <summary>编译与加载失败的最近记录，环形缓冲留最近 20 条；只进不出，满了丢最旧的。</summary>
/// <remarks>
/// 预编译并发 4，记录方来自 4 个线程：入队与快照都在同一把锁里，快照返回独立数组。
/// 记录点分散在编译失败、清单/门禁拒收、进入失败、卸载残留四处，<c>plugins errors</c> 只读这里。
/// </remarks>
internal static class PluginDiagnostics
{
    /// <summary>保留条数（02-修改方案 T12：最近 20 条）。</summary>
    internal const int Capacity = 20;

    private static readonly object _gate = new(); // 并发预编译下保护队列
    private static readonly Queue<PluginDiagnostic> _entries = new(); // 队首最旧
    private static long _total; // 累计记录条数，用来提示「只留最近 N 条」

    /// <summary>记一条只有码与说明的失败（拿不到源码位置时用）。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="code">E1xx 错误码。</param>
    /// <param name="detail">中文说明。</param>
    internal static void Record(string pluginId, string code, string detail)
    {
        Record(new PluginDiagnostic
        {
            PluginId = pluginId ?? string.Empty,
            Code = code ?? string.Empty,
            Message = detail ?? string.Empty,
        });
    }

    /// <summary>记一条已带位置的失败（编译期诊断走这里）。</summary>
    /// <param name="entry">已经拼好的条目。</param>
    internal static void Record(PluginDiagnostic entry)
    {
        if (entry is null)
        {
            return;
        }

        lock (_gate)
        {
            _entries.Enqueue(entry);
            _total++;
            while (_entries.Count > Capacity)
            {
                _entries.Dequeue();
            }
        }
    }

    /// <summary>记一批带位置的失败，顺序保持入参顺序。</summary>
    /// <param name="entries">编译期诊断条目。</param>
    internal static void Record(IReadOnlyList<PluginDiagnostic> entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (PluginDiagnostic entry in entries)
            {
                _entries.Enqueue(entry);
                _total++;
                while (_entries.Count > Capacity)
                {
                    _entries.Dequeue();
                }
            }
        }
    }

    /// <summary>取最近记录的快照，队首最旧。</summary>
    /// <returns>独立数组，调用方随便用。</returns>
    internal static IReadOnlyList<PluginDiagnostic> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    /// <summary>累计记录条数，用来判断有没有被环形缓冲丢掉旧记录。</summary>
    internal static long TotalRecorded
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }
}
