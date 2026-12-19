using System.Collections.Generic;  // IReadOnlyDictionary / Dictionary
using System;  // StringComparer
using ZincXManagerShared.FileIO;  // 共享库
using ZincXManagerShared.Logging;  // 共享库

namespace ZincXManagerClient;

/// <summary>
/// 客户端自己的配置(config.ini),键名与两个服务端统一:
/// czip/czport = 子服务端,ozip/ozport = 官方服务端,mode = 连接方式,
/// role = 权限等级,wallpaper = 背景壁纸路径,mcserver = 选中的 MC 服务器编号。
///
/// 启动时打开一次,全局共用这一份;缺键自动补缺省值。
/// 写盘一律带行尾元数据(&amp;中文名 %范围 说明):文件里已有就原样保留,缺哪段补哪段。
/// </summary>
internal static class ClientConfig
{
    /// <summary>一个配置项的行尾元数据(中文名 / 范围 / 说明)。</summary>
    internal sealed record Spec(string Cn, string Range, string Note);

    /// <summary>
    /// 已知配置项的中文名、范围与说明。键不在这张表里时照旧只写键值,
    /// 不认识的键不许凭猜写出元数据。
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Spec> Specs =
        new Dictionary<string, Spec>(StringComparer.OrdinalIgnoreCase)
        {
            ["mode"] = new("连接方式", "%string/8c", "SAOS / OS / OOS"),
            ["czip"] = new("子服地址", "%string", "子服务端 IP 或域名"),
            ["czport"] = new("子服端口", "%1~65535", ""),
            ["ozip"] = new("官方服地址", "%string", "官方服务端 IP 或域名"),
            ["ozport"] = new("官方服端口", "%1~65535", ""),
            ["czname"] = new("子服名称", "%string/32c", "子服自报的名称"),
            ["ozname"] = new("官方服名称", "%string/32c", "官方端自报的名称"),
            ["mcserver"] = new("选中服务器", "%0~9", "本服列表里的编号,0 = 未选"),
            ["user"] = new("账号名", "%string/32c", "当前登录账号"),
            ["userid"] = new("账号编号", "%string/32c", ""),
            ["level"] = new("权限等级", "%string/16c", ""),
            ["fullid"] = new("完整账号ID", "%string/64c", ""),
            ["role"] = new("权限角色", "%string/16c", ""),
            ["lastuser"] = new("上次账号", "%string/32c", ""),
            ["lastlevel"] = new("上次等级", "%string/16c", ""),
            ["lastadmin"] = new("上次管理账号", "%0~1", "1 = 上次勾了「登录管理账号」"),
            ["lastside"] = new("上次登录端", "%string/8c", "zxms / zxmos"),
            ["remember"] = new("记住账号", "%0~1", "1 = 登录页自动填上次账号"),
            ["savepassword"] = new("记住密码", "%0~1", "1 = 记住上次密码"),
            ["lasthash"] = new("密码密文", "%string", "记住密码时保存"),
            ["lastlogin"] = new("上次登录", "%string", "yyyy-MM-dd HH:mm:ss"),
            ["theme"] = new("配色", "%string/32c", ""),
            ["glass"] = new("玻璃效果", "%0~1", "1 = 亚克力模糊"),
            ["alpha"] = new("不透明度", "%0~100", "半透明样式"),
            ["wallpaper"] = new("壁纸路径", "%string", ""),
            ["uistyle"] = new("主界面样式", "%string/16c", "classic 经典 / compact 简洁"),
            ["msgdays"] = new("消息保留天数", "%0~3650", ""),
            ["msgcats"] = new("消息分类", "%string", "逗号分隔"),
            ["weburl"] = new("网页地址", "%string", ""),
            ["webname"] = new("网页名称", "%string/32c", ""),
            ["startpage"] = new("启动页", "%string/32c", ""),
            ["startsection"] = new("启动分区", "%string/32c", ""),
            ["showsquare"] = new("显示广场", "%0~1", ""),
            ["allowunverified"] = new("允许未验证", "%0~1", ""),
            ["oobe"] = new("已过首次引导", "%0~1", ""),
            ["oobestep"] = new("引导步骤", "%0~99", ""),
            ["skipauth"] = new("跳过登录", "%0~1", "维护 / 截图用"),
            ["cropdemo"] = new("裁剪演示图", "%string", "调试用"),
            ["modules"] = new("模块开关", "%string", "禁用名单"),
            ["configver"] = new("配置版本", "%string/8c", "只读"),
            ["update.mode"] = new("更新方式", "%string/8c", "prompt / off"),
            ["update.relaunch"] = new("更新后重启", "%0~1", ""),
            ["update.mirror"] = new("镜像地址", "%string", "旧格式,分号分隔"),
            ["update.mirrors"] = new("镜像清单", "%string", "url|名称|启用;…"),
            ["updatecheck.version"] = new("更新缓存版本", "%string/32c", ""),
            ["updatecheck.time"] = new("更新缓存时间", "%string", "yyyy-MM-dd HH:mm:ss"),
            ["update.speed.enabled"] = new("测速换源", "%0~1", ""),
            ["update.speed.minkb"] = new("速度下限", "%1~1048576", "KB/s"),
            ["update.speed.firstseconds"] = new("首次判定等待", "%1~3600", "秒"),
            ["update.speed.intervalseconds"] = new("复检间隔", "%1~3600", "秒"),
            ["update.speed.connectseconds"] = new("连接超时", "%1~3600", "秒"),
        };

    private const string KeyMcServer = "mcserver";   // 选中的 MC 服务器编号
    private const int DefaultMcServer = 0;           // 0 = 还没选

    /// <summary>config.ini 的绝对路径(在 exe 目录下);迁移前备份用。</summary>
    internal static string FilePath { get; private set; } = "";

    private static readonly ZFile File = Open();

    private static ZFile Open()
    {
        var file = new ZFile();
        // 用 exe 所在目录,别用当前工作目录 —— 从别处(计划任务、快捷方式、命令行)启动时
        // 相对路径会在那个目录里另建一份空 config,于是又走一次首次引导、免登录记录也读不到。
        var path = System.IO.Path.Combine(System.AppContext.BaseDirectory, "config.ini");
        FilePath = path;

        if (!file.FileOperate(path, "rwNFC"))
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 打开 config.ini 失败,使用缺省配置");
        }

        return file;
    }

    /// <summary>取值;没有这个键(或值为空)就写入缺省值并返回它。</summary>
    public static string Get(string key, string defaultValue)
    {
        var value = File.MapGet(key).Trim();
        if (value.Length > 0)
        {
            return value;
        }

        WriteKey(key, defaultValue);
        Logger.Log(LogLevel.Info, $"[CONFIG]缺少 {key},写入缺省值 {defaultValue}");
        return defaultValue;
    }

    /// <summary>取值;没有就返回空串(不写文件,给"可以没有"的配置用)。</summary>
    public static string GetOrEmpty(string key) => File.MapGet(key).Trim();

    /// <summary>存值(立即落盘,带行尾元数据)。</summary>
    public static void Set(string key, string value) => WriteKey(key, value);

    /// <summary>
    /// 写一个键:认识的键带上中文名 / 范围 / 说明,文件里已有的元数据原样保留;
    /// 不认识的键只写键值。
    /// </summary>
    internal static bool WriteKey(string key, string value)
    {
        if (!Specs.TryGetValue(key, out var spec))
        {
            return File.ZXMWriteFileMap(key, value);
        }

        return File.ZXMWriteFileMap(key, value, spec.Cn, spec.Range, spec.Note);
    }

    /// <summary>
    /// 把文件里已有的已知键补齐行尾元数据(值一个字不动)。键不在文件里的不额外造。
    /// 返回这次补齐了几项。迁移时调用一次,老格式一次性转成新格式。
    /// </summary>
    internal static int BackfillMetadata()
    {
        var filled = 0;
        foreach (var pair in Specs)
        {
            var meta = File.MapGetMeta(pair.Key);
            if (meta is null)
            {
                continue;
            }

            if (meta.Cn.Length > 0 && meta.Range.Length > 0 && meta.Note.Length > 0)
            {
                continue;
            }

            if (WriteKey(pair.Key, File.MapGet(pair.Key).Trim()))
            {
                filled++;
            }
        }

        return filled;
    }

    /// <summary>当前选中的 MC 服务器在本服列表里的编号;0 = 还没选。写坏了按 0 处理并写回缺省值。</summary>
    public static int GetMcServer()
    {
        var raw = Get(KeyMcServer, DefaultMcServer.ToString()).Trim();
        if (int.TryParse(raw, out var value) && value >= 0)
        {
            return value;
        }

        Logger.Log(LogLevel.Warning, $"[CONFIG]{KeyMcServer} 的值「{raw}」不是有效编号,已重置为 {DefaultMcServer}");
        Set(KeyMcServer, DefaultMcServer.ToString());
        return DefaultMcServer;
    }

    /// <summary>记住选中的 MC 服务器编号(立即落盘)。</summary>
    public static void SetMcServer(int value) => Set(KeyMcServer, value.ToString());
}
