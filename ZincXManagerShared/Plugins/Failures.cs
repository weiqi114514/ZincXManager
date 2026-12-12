using System; // 提供 Exception、Exception 构造函数

namespace ZincXManager.PluginApi;

/// <summary>依赖获取失败的原因分类；与错误码表一一对应，不许随意增删。</summary>
public enum DependencyFailure
{
    /// <summary>未在 requires 里声明该 id。</summary>
    NotDeclared,

    /// <summary>包不存在或已消失。</summary>
    NotFound,

    /// <summary>包存在但被物理关闭。</summary>
    Disabled,

    /// <summary>前置加载失败（编译、入口或 Enter 抛异常）。</summary>
    LoadFailed,

    /// <summary>v1 图先于加载，运行期不成环；此异常仅防御，永不抛出。</summary>
    Cycle,

    /// <summary>前置声明的契约版本与要求不相交。</summary>
    ApiMismatch,

    /// <summary>调用方没有对应的 [ZxmProxy] 声明，拿不到强类型代理。</summary>
    NoProxy,

    /// <summary>前置运行期已卸载或已退出。</summary>
    Unavailable
}

/// <summary>获取插件服务失败时抛出的异常，携带插件 id 与失败原因。</summary>
public sealed class PluginDependencyException : Exception
{
    /// <summary>取服务时指向的插件 id。</summary>
    public string PluginId { get; }

    /// <summary>失败原因分类。</summary>
    public DependencyFailure Reason { get; }

    /// <summary>构造异常。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="reason">失败原因。</param>
    /// <param name="message">给人读的说明。</param>
    public PluginDependencyException(string pluginId, DependencyFailure reason, string message)
        : base(message)
    {
        PluginId = pluginId ?? string.Empty;
        Reason = reason;
    }

    /// <summary>构造异常，并保留内部原因。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="reason">失败原因。</param>
    /// <param name="message">给人读的说明。</param>
    /// <param name="innerException">内部异常。</param>
    public PluginDependencyException(string pluginId, DependencyFailure reason, string message, Exception innerException)
        : base(message, innerException)
    {
        PluginId = pluginId ?? string.Empty;
        Reason = reason;
    }
}
