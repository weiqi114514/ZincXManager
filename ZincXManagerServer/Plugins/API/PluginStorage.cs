using System; // 提供 ArgumentException、ReadOnlySpan、StringComparison。
using System.IO; // 提供 Path、IOException
using System.Security; // 提供 SecurityException

namespace ZincXManager.PluginApi;

/// <summary>插件日志与数据共用的文件参数规则。</summary>
internal static class PluginStorage
{
    /// <summary>检查插件 ID 能否用作单个目录名。</summary>
    internal static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id == id.Trim() && id is not ("." or "..") &&
        id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !id.Contains('/') && !id.Contains('\\') &&
        !IsReservedDeviceName(id);

    /// <summary>按首个点前的名称判定 Windows 保留设备名，所有平台统一执行。</summary>
    internal static bool IsReservedDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        ReadOnlySpan<char> stem = (dot < 0 ? name.AsSpan() : name.AsSpan(0, dot)).TrimEnd(' ');
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return stem.Equals("CON", comparison) || stem.Equals("PRN", comparison) ||
            stem.Equals("AUX", comparison) || stem.Equals("NUL", comparison) ||
            stem.Equals("CLOCK$", comparison) ||
            (stem.Length == 4 && (stem[3] is >= '1' and <= '9' or '¹' or '²' or '³') &&
                (stem[..3].Equals("COM", comparison) || stem[..3].Equals("LPT", comparison)));
    }

    /// <summary>插件 ID 无效时抛出参数异常。</summary>
    internal static void ValidateId(string pluginId)
    {
        if (!IsValidId(pluginId))
            throw new ArgumentException("插件 ID 不能用作目录名。", nameof(pluginId));
    }

    /// <summary>判定路径、权限、文件读写和编码异常。</summary>
    internal static bool IsFileException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}
