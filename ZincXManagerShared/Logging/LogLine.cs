namespace ZincXManagerShared.Logging;

/// <summary>将日志正文规范为单行。</summary>
internal static class LogLine
{
    /// <summary>将换行替换为「 ⏎ 」；null 按空串处理。</summary>
    internal static string Single(string? text) => (text ?? string.Empty).ReplaceLineEndings(" ⏎ ");
}
