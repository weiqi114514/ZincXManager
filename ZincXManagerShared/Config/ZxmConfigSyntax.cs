using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ZincXManagerShared.Config;

/// <summary>配置项的值形态。由行尾 <c>%范围</c> 解析而来；不写范围按整数。</summary>
public enum ZxmValueKind
{
    /// <summary>整数（<c>%1~65535</c>，或不写范围）。</summary>
    Int,

    /// <summary>浮点（<c>%0.1~2.0/f</c>）。</summary>
    Float,

    /// <summary>文本（<c>%string</c> / <c>%string/30c</c>）。</summary>
    Text,

    /// <summary>IP 或域名（策略表指定，范围写 <c>%string/255c</c>）。</summary>
    Host,

    /// <summary>定长十六进制（策略表指定，范围写 <c>%string/64c</c>）。</summary>
    Hex,

    /// <summary>版本号（策略表指定，范围写 <c>%string</c>）。</summary>
    Version,

    /// <summary>逗号分隔的键号（策略表指定）。</summary>
    KeyList,

    /// <summary>模块禁用名单（策略表指定）。</summary>
    ModuleList,

    /// <summary>只读，不可改（策略表指定）。</summary>
    ReadOnly,
}

/// <summary>一份配置文件里的一项。只装文件能表达的东西；只读与允许空值归各端策略表。</summary>
public sealed record ZxmConfigEntry
{
    /// <summary>键名。</summary>
    public required string Key { get; init; }

    /// <summary>中文名（<c>&amp;</c> 之后那段）；没写为空串。</summary>
    public string Cn { get; init; } = "";

    /// <summary>值形态。</summary>
    public ZxmValueKind Kind { get; init; } = ZxmValueKind.Int;

    /// <summary>整数下界。</summary>
    public long Min { get; init; }

    /// <summary>整数上界。</summary>
    public long Max { get; init; }

    /// <summary>浮点下界。</summary>
    public double MinF { get; init; }

    /// <summary>浮点上界。</summary>
    public double MaxF { get; init; }

    /// <summary>文本最大长度；0 表示不限。</summary>
    public int MaxLen { get; init; }

    /// <summary>是不是浮点。</summary>
    public bool Float { get; init; }

    /// <summary>行尾说明文字。</summary>
    public string Note { get; init; } = "";

    /// <summary>分组名；空串表示没有分组。</summary>
    public string Group { get; init; } = "";

    /// <summary>原文件行号（从 1 起）。</summary>
    public int Line { get; init; }

    /// <summary>范围原文（含前导 <c>%</c>）；没写范围为空串。</summary>
    public string RangeText { get; init; } = "";

    /// <summary>值本身（解析出的、已剥掉元数据的那段）。</summary>
    public string Value { get; init; } = "";
}

/// <summary>行尾元数据。</summary>
public sealed record ZxmMeta
{
    /// <summary>键名。</summary>
    public required string Key { get; init; }

    /// <summary>中文名；没写为空串。</summary>
    public string Cn { get; init; } = "";

    /// <summary>范围原文（含前导 <c>%</c>）；没写为空串。</summary>
    public string Range { get; init; } = "";

    /// <summary>说明文字。</summary>
    public string Note { get; init; } = "";

    /// <summary>行号（从 1 起）。</summary>
    public int Line { get; init; }
}

/// <summary>一份配置文件的解析结果。</summary>
public sealed class ZxmConfigDocument
{
    /// <summary>全部配置项，按文件出现顺序。</summary>
    public List<ZxmConfigEntry> Entries { get; } = new();

    /// <summary>整行注释（行首 <c>#</c> / <c>;</c>），原样保留。</summary>
    public List<string> Comments { get; } = new();

    /// <summary>解析过程中的告警。</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>致命错误。</summary>
    public List<string> Errors { get; } = new();
}

/// <summary>
/// 配置文件的语法层：中文名 / 范围 / 说明 三段切分与范围解析。
///
/// 文件只有一种分组写法 <c>[组名]</c>；<c>---组名---</c> 是屏幕渲染，不落盘。
/// 元数据起点只认「行首或空白之后的 <c>&amp;</c>」；范围只认字面 <c>~</c>，<c>-</c> 不当分隔符。
/// </summary>
/// <summary>行尾元数据的处置方式。</summary>
public enum ZxmMetaPolicy
{
    /// <summary>保留文件里原有的元数据，参数只用于「文件里没有元数据」的情况。</summary>
    Keep,

    /// <summary>文件里有就留、缺哪段补哪段（默认）。</summary>
    Fill,

    /// <summary>完全按参数覆盖（用于迁移与修复）。</summary>
    Replace,
}

/// <summary>行尾元数据的解析问题。</summary>
public enum ZxmMetaIssue
{
    /// <summary>没有解析问题。</summary>
    None,

    /// <summary>中文名标记后没有名称。</summary>
    NoName,

    /// <summary>范围无法解析。</summary>
    BadRange,
}

public static class ZxmConfigSyntax
{
    /// <summary>范围正则。只用 <c>~</c> 做区间分隔，<c>-</c> 只当负号。</summary>
    private static readonly Regex RangeRegex = new(
        @"^(?:%)" +
        @"(?<body>" +
        @"(?<string>string(?:/(?<len>\d{1,6})c)?)" +
        @"|(?<hex>hex)" +
        @"|" +
        @"(?<min>-?\d{1,9}(?:\.\d+)?)~(?<max>-?\d{1,9}(?:\.\d+)?)(?<float>/f)?" +
        @")$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>值里不能出现的「空白 + &amp;」与「空白 + %」组合。</summary>
    private const string ForbiddenAmp = " &";
    private const string ForbiddenPercent = " %";

    /// <summary>
    /// 找元数据起点：行首或空白之后的第一个 <c>&amp;</c>；找不到返回 -1。
    /// 读写两端必须共用这个方法，否则写回与解析会漂移。
    /// </summary>
    /// <param name="rest">等号之后那段原文。</param>
    public static int FindMetaStart(string rest)
    {
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] != '&') continue;
            if (i == 0 || char.IsWhiteSpace(rest[i - 1])) return i;
        }

        return -1;
    }

    /// <summary>
    /// 把等号之后那段原文切成 值 / 中文名 / 范围 / 说明 四段。
    /// </summary>
    /// <param name="rest">等号之后那段原文。</param>
    /// <param name="value">切出来的值（两侧空白已去掉，且不含元数据）。</param>
    /// <param name="cn">中文名；没写为空串。</param>
    /// <param name="range">范围原文（含前导 %）；没写为空串。</param>
    /// <param name="note">说明文字；没写为空串。</param>
    /// <param name="warning">解析中的告警；没有为 null。</param>
    /// <returns>切的四段。</returns>
    public static (string Value, string Cn, string Range, string Note) SplitMeta(
        string rest, out string? warning)
        => SplitMeta(rest, out warning, out _);

    /// <summary>切分值与元数据，并返回解析问题的种类。</summary>
    public static (string Value, string Cn, string Range, string Note) SplitMeta(
        string rest, out string? warning, out ZxmMetaIssue issue)
    {
        warning = null;
        issue = ZxmMetaIssue.None;

        var start = FindMetaStart(rest);
        if (start < 0)
        {
            var rangeOnlyAt = FindRangeStart(rest);
            if (rangeOnlyAt >= 0)
            {
                var rangeTail = rest[rangeOnlyAt..];
                var rangeEnd = FirstSpace(rangeTail);
                var rangeText = rangeEnd < 0 ? rangeTail : rangeTail[..rangeEnd];
                if (ParseRange(rangeText) is not null)
                {
                    var rangeNote = rangeEnd < 0 ? "" : rangeTail[rangeEnd..].Trim();
                    return (rest[..rangeOnlyAt].Trim(), "", rangeText, rangeNote);
                }
            }

            return (rest.Trim(), "", "", "");
        }

        var value = rest[..start].Trim();
        var tail = rest[(start + 1)..];

        // 中文名到「空白 + %」为止；没写范围就到行尾
        var rangeAt = FindRangeStart(tail);
        string cn;
        string range;
        string note;

        if (rangeAt < 0)
        {
            cn = tail.Trim();
            range = "";
            note = "";
        }
        else
        {
            cn = tail[..rangeAt].Trim();
            var afterRange = tail[rangeAt..];
            var spaceAt = FirstSpace(afterRange);
            if (spaceAt < 0)
            {
                range = afterRange.Trim();
                note = "";
            }
            else
            {
                range = afterRange[..spaceAt].Trim();
                note = afterRange[spaceAt..].Trim();
            }
        }

        if (cn.Length == 0)
        {
            issue = ZxmMetaIssue.NoName;
            warning = "& 后面没有中文名";
        }
        else if (range.Length > 0 && ParseRange(range) is null)
        {
            issue = ZxmMetaIssue.BadRange;
            warning = $"范围写错了:{range}";
        }

        return (value, cn, range, note);
    }

    /// <summary>找「空白 + %」的位置（返回 % 的下标）；找不到返回 -1。</summary>
    private static int FindRangeStart(string tail)
    {
        for (var i = 1; i < tail.Length; i++)
        {
            if (tail[i] == '%' && char.IsWhiteSpace(tail[i - 1])) return i;
        }

        return -1;
    }

    /// <summary>第一个空白字符的下标；没有返回 -1。</summary>
    private static int FirstSpace(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i])) return i;
        }

        return -1;
    }

    /// <summary>
    /// 解析范围原文（含前导 <c>%</c>）。<c>%1-65535</c> 与占位符 <c>%xxx~xxx</c> 都不匹配。
    /// </summary>
    /// <param name="range">范围原文。</param>
    /// <returns>解析结果；写错返回 null。</returns>
    public static ZxmRange? ParseRange(string range)
    {
        if (string.IsNullOrWhiteSpace(range)) return null;

        var match = RangeRegex.Match(range.Trim());
        if (!match.Success) return null;

        if (match.Groups["string"].Success)
        {
            return match.Groups["len"].Success
                ? ZxmRange.Text(int.Parse(match.Groups["len"].Value))
                : ZxmRange.Text(0);
        }

        if (match.Groups["hex"].Success)
        {
            return ZxmRange.Hex();
        }

        var minText = match.Groups["min"].Value;
        var maxText = match.Groups["max"].Value;
        var isFloat = match.Groups["float"].Success
                      || minText.Contains('.', StringComparison.Ordinal)
                      || maxText.Contains('.', StringComparison.Ordinal);

        if (isFloat)
        {
            return ZxmRange.Floating(
                double.Parse(minText, System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(maxText, System.Globalization.CultureInfo.InvariantCulture));
        }

        return ZxmRange.Integral(
            long.Parse(minText, System.Globalization.CultureInfo.InvariantCulture),
            long.Parse(maxText, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>按文件中的范围校验值；范围缺失或无效时交回调用方兜底。</summary>
    public static string ValidateRange(string range, string value, string label)
    {
        var parsed = ParseRange(range);
        if (parsed is null) return "";

        if (parsed.IsHex)
        {
            foreach (var character in value)
            {
                if (!char.IsAsciiHexDigit(character)) return $"{label}要十六进制";
            }

            return "";
        }

        if (parsed.IsText)
        {
            return parsed.MaxLen > 0 && value.Length > parsed.MaxLen
                ? $"{label}最多 {parsed.MaxLen} 个字符"
                : "";
        }

        if (parsed.IsFloat)
        {
            if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var number))
            {
                return $"{label}要数字";
            }

            return number < parsed.MinF || number > parsed.MaxF
                ? $"{label}要 {parsed.MinF.ToString(System.Globalization.CultureInfo.InvariantCulture)}~{parsed.MaxF.ToString(System.Globalization.CultureInfo.InvariantCulture)} 的数"
                : "";
        }

        var error = $"{label}要 {parsed.Min.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{parsed.Max.ToString(System.Globalization.CultureInfo.InvariantCulture)} 的整数";
        if (!long.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var integer))
        {
            return error;
        }

        return integer < parsed.Min || integer > parsed.Max ? error : "";
    }

    /// <summary>把范围原文渲染成「类型」列的文字。</summary>
    /// <param name="range">范围原文；空串表示不写范围。</param>
    /// <param name="kind">策略表覆盖后的形态。</param>
    public static string RenderType(string range, ZxmValueKind kind)
    {
        var parsed = ParseRange(range);
        if (parsed is null)
        {
            return range.Length > 0 ? range + " ⚠" : "整数";
        }

        if (parsed.IsHex)
        {
            return "十六进制";
        }

        if (parsed.IsText)
        {
            return parsed.MaxLen > 0 ? $"文本 {parsed.MaxLen} 字内" : "文本";
        }

        if (parsed.IsFloat)
        {
            return $"{parsed.MinF.ToString(System.Globalization.CultureInfo.InvariantCulture)}~" +
                   $"{parsed.MaxF.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }

        if (parsed.Min == 0 && parsed.Max == 1) return "开关";

        return $"{parsed.Min}~{parsed.Max}";
    }

    /// <summary>值是否以元数据标记开头，或带有「空格 + &amp;」与「空格 + %」（写盘前拦）。</summary>
    /// <param name="value">要写的值。</param>
    public static bool ContainsForbidden(string value)
        => (value.Length > 0 && value[0] is '&' or '%')
           || value.Contains(ForbiddenAmp, StringComparison.Ordinal)
           || value.Contains(ForbiddenPercent, StringComparison.Ordinal);

    /// <summary>把一行配置项拼成 <c>键=值 &amp;中文名 %范围 说明</c>。</summary>
    /// <param name="key">键名。</param>
    /// <param name="value">值。</param>
    /// <param name="cn">中文名；空则不写。</param>
    /// <param name="range">范围原文（含前导 %）；空则不写。</param>
    /// <param name="note">说明；空则不写。</param>
    public static string BuildLine(string key, string value, string? cn, string? range, string? note)
    {
        var sb = new StringBuilder();
        sb.Append(key).Append('=').Append(value);

        if (!string.IsNullOrEmpty(cn))
        {
            sb.Append(" &").Append(cn);
            if (!string.IsNullOrEmpty(range))
            {
                sb.Append(' ').Append(range);
                if (!string.IsNullOrEmpty(note))
                {
                    sb.Append(' ').Append(note);
                }
            }
            else if (!string.IsNullOrEmpty(note))
            {
                sb.Append(' ').Append(note);
            }
        }

        return sb.ToString();
    }

    /// <summary>抽出值的纯文本部分（把元数据切掉），未改动其它内容。</summary>
    /// <param name="rest">等号之后那段原文。</param>
    public static string ValueOf(string rest)
        => SplitMeta(rest, out _).Value;
}
