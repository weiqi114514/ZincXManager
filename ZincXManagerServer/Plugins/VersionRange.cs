using System; // 提供 StringSplitOptions、ArgumentException
using System.Globalization; // 提供 int.TryParse 的 NumberStyles

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 版本范围解析器：zxm 与 requires[].api 共用。
/// 只支持三种写法：精确、<c>&gt;=X</c>、<c>&gt;=X &lt;Y</c>；解析失败一律 IsSupported=false。
/// </summary>
internal sealed class VersionRange
{
    private readonly int _minMajor; // 下限主版本
    private readonly int _minMinor; // 下限次版本
    private readonly int _minPatch; // 下限修订号
    private readonly int _maxMajor; // 上限主版本
    private readonly int _maxMinor; // 上限次版本
    private readonly int _maxPatch; // 上限修订号
    private readonly bool _hasMax;  // 是否带上限（精确写法也有上限）
    private readonly bool _inclusiveMax; // 上限是否含等号（精确写法含）
    private readonly string _text;  // 原始文本，报错时原样展示

    private VersionRange(string text)
    {
        _text = text;
        IsSupported = false;
    }

    private VersionRange(string text, int minMajor, int minMinor, int minPatch,
        int maxMajor, int maxMinor, int maxPatch, bool hasMax, bool inclusiveMax)
    {
        _text = text;
        _minMajor = minMajor;
        _minMinor = minMinor;
        _minPatch = minPatch;
        _maxMajor = maxMajor;
        _maxMinor = maxMinor;
        _maxPatch = maxPatch;
        _hasMax = hasMax;
        _inclusiveMax = inclusiveMax;
        IsSupported = true;
    }

    /// <summary>解析是否成功；false 表示该范围不可用，必须原样显示而不是猜一个默认值。</summary>
    internal bool IsSupported { get; }

    /// <summary>原始文本。</summary>
    internal string Text => _text;

    /// <summary>
    /// 解析范围文本，永不抛异常。
    /// </summary>
    /// <param name="text">范围文本，两边空白会被去掉。</param>
    internal static VersionRange Parse(string? text)
    {
        string raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return new VersionRange(raw);
        }

        string[] tokens = raw.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 1)
        {
            string token = tokens[0];
            if (token.StartsWith(">=", StringComparison.Ordinal))
            {
                if (!TryParseVersion(token.Substring(2), out int major, out int minor, out int patch))
                {
                    return new VersionRange(raw);
                }

                return new VersionRange(raw, major, minor, patch, 0, 0, 0, hasMax: false, inclusiveMax: false);
            }

            if (token.StartsWith("<", StringComparison.Ordinal)
                || token.StartsWith(">", StringComparison.Ordinal)
                || token.IndexOf('^') >= 0
                || token.IndexOf('~') >= 0
                || token.IndexOf('*') >= 0)
            {
                return new VersionRange(raw);
            }

            if (!TryParseVersion(token, out int exactMajor, out int exactMinor, out int exactPatch))
            {
                return new VersionRange(raw);
            }

            return new VersionRange(raw, exactMajor, exactMinor, exactPatch,
                exactMajor, exactMinor, exactPatch, hasMax: true, inclusiveMax: true);
        }

        if (tokens.Length == 2)
        {
            if (!tokens[0].StartsWith(">=", StringComparison.Ordinal)
                || !tokens[1].StartsWith("<", StringComparison.Ordinal))
            {
                return new VersionRange(raw);
            }

            if (!TryParseVersion(tokens[0].Substring(2), out int minMajor, out int minMinor, out int minPatch)
                || !TryParseVersion(tokens[1].Substring(1), out int maxMajor, out int maxMinor, out int maxPatch))
            {
                return new VersionRange(raw);
            }

            return new VersionRange(raw, minMajor, minMinor, minPatch,
                maxMajor, maxMinor, maxPatch, hasMax: true, inclusiveMax: false);
        }

        return new VersionRange(raw);
    }

    /// <summary>
    /// 判断三段版本是否落入本范围；本范围不可用或版本文本非法时返回 false。
    /// </summary>
    internal bool Contains(string? version)
    {
        if (!IsSupported || !TryParseVersion(version, out int major, out int minor, out int patch))
        {
            return false;
        }

        if (Compare(major, minor, patch, _minMajor, _minMinor, _minPatch) < 0)
        {
            return false;
        }

        if (!_hasMax)
        {
            return true;
        }

        int upper = Compare(major, minor, patch, _maxMajor, _maxMinor, _maxPatch);
        return _inclusiveMax ? upper <= 0 : upper < 0;
    }

    /// <summary>
    /// 便捷判定：版本文本是否落在范围文本里。
    /// </summary>
    internal static bool InRange(string? version, string? range)
    {
        return Parse(range).Contains(version);
    }

    /// <summary>原样返回范围文本。</summary>
    public override string ToString()
    {
        return _text;
    }

    private static int Compare(int leftMajor, int leftMinor, int leftPatch,
        int rightMajor, int rightMinor, int rightPatch)
    {
        if (leftMajor != rightMajor)
        {
            return leftMajor.CompareTo(rightMajor);
        }

        if (leftMinor != rightMinor)
        {
            return leftMinor.CompareTo(rightMinor);
        }

        return leftPatch.CompareTo(rightPatch);
    }

    private static bool TryParseVersion(string? text, out int major, out int minor, out int patch)
    {
        major = 0;
        minor = 0;
        patch = 0;

        string raw = (text ?? string.Empty).Trim();
        string[] parts = raw.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch);
    }
}
