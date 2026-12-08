using System;  // Array.IndexOf
using ZincXManagerShared.Network;  // Protocol.Levels / Protocol.OSLevels / Protocol.IsManagementLevel

namespace ZincXManagerShared.Account;

/// <summary>登录记录里「是不是管理账号 / 属于哪一端」的判定规则。纯函数,不读文件。</summary>
public static class LoginRecordRule
{
    /// <summary>是不是管理账号:存了标记就听标记;老配置没标记时按上次的等级反推。</summary>
    public static bool IsAdmin(string level, string rawFlag)
        => rawFlag.Trim() switch
        {
            "1" => true,
            "0" => false,
            _ => Protocol.IsManagementLevel(level),
        };

    /// <summary>属于哪一端:存了 zxms / zxmos 就听它;老配置没存时只在能确定时反推,判不出来返回空串。</summary>
    public static string Side(string level, string rawSide)
    {
        var side = rawSide.Trim().ToLowerInvariant();
        if (side is "zxms" or "zxmos")
        {
            return side;
        }

        var inZxms = Array.IndexOf(Protocol.Levels, level) > 0;
        var inZxmos = Array.IndexOf(Protocol.OSLevels, level) > 0;

        // LAdmin / HAdmin 只在 ZXMS 表里,Admin 只在 ZXMOS 表里,这两种能确定
        if (inZxms && !inZxmos)
        {
            return "zxms";
        }

        // Player 与 System 两套表都有,单看等级判不出;返回空串,让调用方按客户端原规则(AccountLevels.SideFor)兜底
        return inZxmos && !inZxms ? "zxmos" : "";
    }
}
