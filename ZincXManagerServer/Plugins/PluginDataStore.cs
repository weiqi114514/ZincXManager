using System; // 提供 Exception、StringComparison、Char
using System.IO; // 提供 Path、File（Directory 与本类成员的 Directory 同名，用到时写全名）
using ZincXManager.PluginApi; // 提供 IPluginData、PluginStorage。
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel、LogLine。

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 插件存储的路径与 id 规则：配置面与数据面共用一份，避免两处各写一套防护而漂移。
/// </summary>
internal static class PluginPaths
{
    /// <summary>插件配置目录名，相对 ZXMS 进程目录。</summary>
    internal const string ConfigDirectoryName = "Config";

    /// <summary>插件数据根目录 <c>Data/Plugin</c> 的绝对路径。</summary>
    internal static string DataRoot => Path.Combine(AppContext.BaseDirectory, "Data", "Plugin");

    /// <summary>插件配置文件的绝对路径 <c>Config/&lt;id&gt;.ini</c>（格式同站点 config.ini）。</summary>
    /// <param name="id">插件 id。</param>
    internal static string ConfigFile(string id) =>
        Path.Combine(AppContext.BaseDirectory, ConfigDirectoryName, id + ".ini");

    /// <summary>插件数据目录的绝对路径 <c>Data/Plugin/&lt;id&gt;</c>。</summary>
    /// <param name="id">插件 id。</param>
    internal static string DataDirectory(string id) => Path.Combine(DataRoot, id);

    /// <summary>
    /// id 能否当文件名与目录名用。id 一路来自清单与 <c>config &lt;id&gt;</c> 命令行，
    /// 不校验就等于把 <c>..</c> 和路径分隔符放进来，配置与数据都会跳出自己的目录。
    /// </summary>
    /// <param name="id">待校验的插件 id。</param>
    /// <param name="reason">不能用的中文原因；能用时为空串。</param>
    internal static bool IsValidId(string? id, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(id))
        {
            reason = "插件 id 为空";
            return false;
        }

        if (!string.Equals(id, id.Trim(), StringComparison.Ordinal))
        {
            reason = "插件 id 首尾有空白";
            return false;
        }

        if (id is "." or "..")
        {
            reason = "插件 id 不能是 . 或 ..";
            return false;
        }

        // GetInvalidFileNameChars 在 Windows/Linux 上覆盖各自的文件名禁用字符，斜杠与反斜杠另外点名
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains('/') || id.Contains('\\'))
        {
            reason = "插件 id 含文件名禁用字符";
            return false;
        }

        if (PluginStorage.IsReservedDeviceName(id))
        {
            reason = "插件 id 不能使用保留设备名";
            return false;
        }

        return true;
    }
}

/// <summary>
/// 插件数据目录的旧接口，首次取路径时创建子目录。
/// </summary>
/// <remarks>
/// 宿主只保证目录存在，里面的内容与结构一概不管；目录建不出来也不向插件抛异常，
/// 只记一条日志并把路径照原样给出去，让插件自己的 IO 失败去说明问题。
/// </remarks>
internal sealed class PluginDataStore : IPluginData
{
    private readonly string _id; // 插件 id；非法时为空串
    private readonly string _directory; // Data/Plugin/<id>；非法时为空串
    private readonly string _reason; // id 非法原因；合法时为空串
    private readonly object _gate = new(); // 保护下面两个状态位
    private bool _created; // 目录已确认建好，不必每次访问都问文件系统
    private bool _loggedFailure; // 建目录失败只记一条，不按访问次数刷屏

    private PluginDataStore(string id, string directory, string reason)
    {
        _id = id;
        _directory = directory;
        _reason = reason;
    }

    /// <summary>插件 id；id 非法时为空串。</summary>
    internal string Id => _id;

    /// <summary>这个数据面能不能用；id 非法时为 false。</summary>
    internal bool IsUsable => _reason.Length == 0;

    /// <summary>不能用的中文原因；能用时为空串。</summary>
    internal string Reason => _reason;

    /// <summary>数据目录的绝对路径；第一次取它会顺手把目录建出来。</summary>
    public string Directory
    {
        get
        {
            if (!IsUsable)
            {
                return string.Empty;
            }

            if (_created)
            {
                return _directory;
            }

            lock (_gate)
            {
                if (_created)
                {
                    return _directory;
                }

                try
                {
                    System.IO.Directory.CreateDirectory(_directory);
                    _created = true;
                }
                catch (Exception ex)
                {
                    // 建不出来照样把路径给出去：插件自己写文件时报的错更贴近原因，这里只留一条线索
                    if (!_loggedFailure)
                    {
                        _loggedFailure = true;
                        Logger.Log(LogLevel.Error,
                            $"[plugin:{_id}] 创建数据目录失败 {_directory}：{ex.GetType().Name}: {ex.Message}");
                    }
                }

                return _directory;
            }
        }
    }

    /// <summary>取一个插件的数据面；同一个 id 每次都给同一个路径，实例本身不留状态。</summary>
    /// <param name="id">插件 id。</param>
    internal static PluginDataStore For(string? id)
    {
        if (!PluginPaths.IsValidId(id, out var reason))
        {
            if (InvalidIdLogGate.Shared.TryEnter(out string suffix))
                Logger.Log(LogLevel.Warning, $"[plugin] 插件 id 非法({reason})：「{LogLine.Single(id)}」,数据面不可用{suffix}");
            return new PluginDataStore(string.Empty, string.Empty, reason);
        }

        return new PluginDataStore(id!, PluginPaths.DataDirectory(id!), string.Empty);
    }

    /// <summary>
    /// 确保插件数据根目录 <c>Data/Plugin</c> 存在；本次新建才记一行 Info。
    /// </summary>
    /// <remarks>
    /// 创建失败不阻止启动，插件创建文件或目录时可以再试。
    /// </remarks>
    internal static void EnsureRoot()
    {
        try
        {
            var root = PluginPaths.DataRoot;
            if (System.IO.Directory.Exists(root))
            {
                return;
            }

            System.IO.Directory.CreateDirectory(root);
            Logger.Log(LogLevel.Info, $"[plugin] 已创建插件数据目录 {root}");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error,
                $"[plugin] 创建插件数据目录失败 {PluginPaths.DataRoot}：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>服务端启动时创建插件包根和插件数据根。</summary>
    internal static void EnsureRoots()
    {
        PluginRegistry.TryEnsureRoot(Path.Combine(AppContext.BaseDirectory, PluginRegistry.DirectoryName));
        EnsureRoot();
    }
}
