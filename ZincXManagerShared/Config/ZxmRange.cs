namespace ZincXManagerShared.Config;

/// <summary>解析好的范围：整数区间、浮点区间或文本长度上限。</summary>
public sealed class ZxmRange
{
    private ZxmRange()
    {
    }

    /// <summary>是不是文本形态。</summary>
    public bool IsText { get; private init; }

    /// <summary>是不是浮点形态。</summary>
    public bool IsFloat { get; private init; }

    /// <summary>整数下界。</summary>
    public long Min { get; private init; }

    /// <summary>整数上界。</summary>
    public long Max { get; private init; }

    /// <summary>浮点下界。</summary>
    public double MinF { get; private init; }

    /// <summary>浮点上界。</summary>
    public double MaxF { get; private init; }

    /// <summary>文本最大长度；0 表示不限。</summary>
    public int MaxLen { get; private init; }

    /// <summary>是不是十六进制形态。</summary>
    public bool IsHex { get; private init; }

    /// <summary>造一个十六进制形态。</summary>
    internal static ZxmRange Hex()
        => new() { IsHex = true };

    /// <summary>造一个整数区间。</summary>
    /// <param name="min">下界。</param>
    /// <param name="max">上界。</param>
    internal static ZxmRange Integral(long min, long max)
        => new() { Min = min, Max = max, MinF = min, MaxF = max };

    /// <summary>造一个浮点区间。</summary>
    /// <param name="min">下界。</param>
    /// <param name="max">上界。</param>
    internal static ZxmRange Floating(double min, double max)
        => new() { IsFloat = true, Min = (long)min, Max = (long)max, MinF = min, MaxF = max };

    /// <summary>造一个文本长度上限。</summary>
    /// <param name="maxLen">最大长度；0 表示不限。</param>
    internal static ZxmRange Text(int maxLen)
        => new() { IsText = true, MaxLen = maxLen };
}
